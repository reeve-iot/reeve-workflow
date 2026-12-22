using System.Collections;
using System.Collections.Immutable;
using System.Text.Json;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine;

internal sealed partial class MachineTransition
{
    private RunImageRegionFrame? OutermostDueRegion() =>
        Image.Frames.OfType<RunImageRegionFrame>().FirstOrDefault(frame => frame.Deadline is { } deadline && now >= deadline);

    private RunImageRegionFrame RegionFrameOf(MachineNodePath container) =>
        Image.Frames.OfType<RunImageRegionFrame>().FirstOrDefault(frame => frame.Node.ToMachine() == container)
            ?? throw new RunImageException(MachineRules.ImageFrameMismatch, $"The run image holds no region of '{container}'. Apply inputs only to images the machine wrote.");

    private void RegionDeadline(MachineNodePath container)
    {
        var frame = RegionFrameOf(container);
        if (frame.Deadline is not { } deadline || now < deadline || !ReferenceEquals(OutermostDueRegion(), frame))
            throw new MachineStepException(MachineRules.RegionDeadlineNotDue, $"The deadline of the region of '{container}' has not come at {now:O}, or an outer region's has come first. Apply the outermost due one.");
        FailRegion(frame, null);
    }

    private void RegionRestart(MachineNodePath container)
    {
        if (program.Instructions[Image.Ip] is not MachineRegionEnter enter || enter.Node != container
            || Image.Frames[^1] is not RunImageRegionFrame { NotBefore: { } notBefore } || now < notBefore || Image.Pending is not RunImageNotPending)
            throw new MachineStepException(MachineRules.RegionNotDue, $"The region of '{container}' is not waiting for its retry backoff to end.");
        Settle();
    }

    private void PopThrough(RunImageRegionFrame frame)
    {
        DropFrames(Image.Frames.ToList().IndexOf(frame));
    }

    private void PopAbove(RunImageFrame frame)
    {
        DropFrames(Image.Frames.ToList().IndexOf(frame) + 1);
    }

    private void ReplaceFrame(RunImageFrame old, RunImageFrame replacement) =>
        Image = Image with { Frames = [.. Image.Frames.Select(frame => ReferenceEquals(frame, old) ? replacement : frame)] };

    private void ClearBodyScope(MachineNodePath container)
    {
        Image = Image with
        {
            LiveValues = [.. Image.LiveValues.Where(value => !value.Node.ToMachine().IsInBodyOf(container))],
            Skipped = [.. Image.Skipped.Where(skipped => !skipped.ToMachine().IsInBodyOf(container))],
            LeafStates = [.. Image.LeafStates.Where(state => !state.Node.ToMachine().IsInBodyOf(container))],
        };
    }

    private readonly Dictionary<MachineNodePath, IReadOnlyDictionary<string, object?>> inputsCache = [];

    private readonly Dictionary<(MachineNodePath, Type), object> planCache = [];

    private IReadOnlyDictionary<string, object?> ReadInputs(MachineNodePath container)
    {
        if (!inputsCache.TryGetValue(container, out var inputs))
        {
            InputsDecoded++;
            inputsCache[container] = inputs = RunImageValues.ReadNode(Image, program, container.InputsOf());
        }

        return inputs;
    }

    internal int InputsDecoded { get; private set; }

    private static T Rule<T>(Func<T> rule)
    {
        try
        {
            return rule();
        }
        catch (Exception ex) when (MachineErrors.IsRuleFailure(ex))
        {
            throw new MachineRuleFailure(ex);
        }
    }

    private static void Rule(Action rule) => Rule(() =>
    {
        rule();
        return 0;
    });

    private T Planned<T>(MachineNodePath container, Func<T> make) where T : notnull
    {
        if (!planCache.TryGetValue((container, typeof(T)), out var plan))
            planCache[(container, typeof(T))] = plan = make();
        return (T)plan;
    }

    private sealed record IterateState(IterateOverPlan Plan, IList Items);

    private ForLoopPlan ForPlanOf(MachineBody body) => Planned(body.Container, () =>
        Rule(() => ContainerRules.ForPlan(ReadInputs(body.Container), body.ContainerNode.OutputPorts.Select(port => port.Name), body.ContainerNode.Types)));

    private IterateState IterateOf(MachineBody body) => Planned(body.Container, () =>
    {
        var plan = Rule(() => ContainerRules.IteratePlan(ReadInputs(body.Container), body.ContainerNode.Types));
        return new IterateState(plan, plan.Items as IList ?? plan.Items.Cast<object?>().ToList());
    });

    private long WhileMaxOf(MachineBody body) => Planned(body.Container, () => new Boxed<long>(Rule(() => ContainerRules.WhileMaxIterations(ReadInputs(body.Container))))).Value;

    private sealed record Boxed<T>(T Value);

    private void FailRegion(RunImageRegionFrame frame, MachineLeafError? error)
    {
        var container = frame.Node.ToMachine();
        var evaluation = program.EvaluationOf(container);
        var resilience = MachineResilience.OfContainer(evaluation, policy);
        var deadline = error is null;
        error ??= MachineErrors.Timeout(resilience.Timeout ?? TimeSpan.Zero);
        if (DeadlineReached)
        {
            TimedOut();
            return;
        }

        if (deadline && OwnHandler(frame) is { } own)
        {
            ReplaceFrame(frame, frame with { Deadline = null });
            Capture(own, CaughtOf(MachineErrors.OwnDeadline()), null);
            return;
        }

        PopAbove(frame);
        PopHandlersInside(frame);
        if (error.EscapesPolicy)
        {
            Escape(container.NodeId, evaluation.BlockTypeId, error);
            return;
        }

        if (error.Retryable && frame.RetryAttempt < resilience.EffectiveRetries)
        {
            var notBefore = resilience.RetryNotBefore(now, frame.RetryAttempt);
            Log(evaluation, LogEntryLevel.Warning, WorkflowWalkTexts.Retrying(DisplayName(evaluation), frame.RetryAttempt + 1, resilience.RetryCount, error.Message));
            ClearBodyScope(container);
            ReplaceFrame(frame, frame with { RetryAttempt = frame.RetryAttempt + 1, NotBefore = notBefore, Deadline = null });
            Image = Image with { Pending = new RunImageNotPending(), Ip = program.RegionEnterOf(container) };
            Settle();
            return;
        }

        var inputs = ObservedInputsOrNull(container);
        ApplyPolicy(SubjectOf(evaluation, frame), error, inputs, frame.StartedAt);
    }

    private IReadOnlyDictionary<string, JsonElement>? ObservedInputsOrNull(MachineNodePath container) =>
        Image.LiveValues.Any(value => value.Node.ToMachine() == container.InputsOf())
            ? MachineObserved.Cut(ReadInputs(container), policy.MaxPayloadValueBytes)
            : null;

    public void Settle()
    {
        while (Image.Ending is null)
        {
            if (Image.Ip < 0 || Image.Ip >= program.Instructions.Count)
                throw new RunImageException(RunImageRules.IpOutsideProgram, $"The run image is at instruction {Image.Ip}, and the program has {program.Instructions.Count}. Discard the image and start the run again.");
            var instruction = program.Instructions[Image.Ip];
            if (instruction is MachineLeaf skipped && Image.Skipped.Any(path => path.ToMachine() == skipped.Node))
            {
                Log(skipped, LogEntryLevel.Warning, WorkflowWalkTexts.NodeSkipped);
                Image = Image with { Ip = skipped.ContinueAt ?? Image.Ip + 1 };
                continue;
            }

            if (instruction is MachineLeaf)
            {
                Image = RunImageValues.Trim(Image, program);
                return;
            }

            if (instruction is MachineEnd end)
            {
                Image = RunImageValues.Trim(Image, program);
                Finish(end);
                return;
            }

            try
            {
                if (!Step(instruction))
                {
                    Image = RunImageValues.Trim(Image, program);
                    return;
                }
            }
            catch (MachineRuleFailure failure)
            {
                if (NearestHandler() is { } handler)
                {
                    Capture(handler, CaughtOf(MachineErrors.Of(failure.InnerException!, false)), null);
                    continue;
                }

                var region = Image.Frames.OfType<RunImageRegionFrame>().LastOrDefault()
                    ?? throw new RunImageException(MachineRules.ImageFrameMismatch, $"Instruction {Image.Ip} failed outside every region. Apply inputs only to images the machine wrote.", failure);
                FailRegion(region, MachineErrors.Of(failure.InnerException!, false));
            }
        }
    }

    private bool Step(MachineInstruction instruction)
    {
        switch (instruction)
        {
            case MachineRegionEnter enter:
                return EnterRegion(enter);
            case MachineJump jump:
                Image = Image with { Ip = jump.Target };
                return true;
            case MachineJumpIf jumpIf:
            {
                var inputs = ReadInputs(jumpIf.Node!);
                var branch = jumpIf.Test == MachineJumpTest.IsTrue ? Rule(() => ContainerRules.IfElseBranch(inputs)) : Rule(() => ContainerRules.IfPresentBranch(inputs));
                Image = Image with { Ip = branch is "Then" or "Present" ? jumpIf.Target : Image.Ip + 1 };
                return true;
            }

            case MachineBranchEnter branchEnter:
                EnterBody(branchEnter.Body, new Dictionary<string, object?>());
                Image = Image with { Ip = Image.Ip + 1 };
                return true;
            case MachineBranchExit branchExit:
            {
                var outputs = ResultOf(branchExit.Body);
                WriteContainerOutputs(branchExit.Body.Container, branchExit.Body.ContainerNode, outputs);
                Image = Image with { Ip = Image.Ip + 1 };
                return true;
            }

            case MachineLoopEnter loopEnter:
                LoopEnter(loopEnter);
                return true;
            case MachineLoopNext loopNext:
                LoopNext(loopNext);
                return true;
            case MachineRegionExit exit:
                ExitRegion(exit);
                return true;
            case MachineTryEnter tryEnter:
                EnterTry(tryEnter);
                return true;
            case MachineCall call:
                EnterCall(call);
                return true;
            case MachineReturn ret:
                ReturnFromCall(ret);
                return true;
            case MachineTryExit tryExit:
                ExitTry(tryExit);
                return true;
            default:
                throw new MachineStepException(MachineRules.InstructionNotExecutable,
                    $"The machine does not execute instruction {Image.Ip}, a {instruction.GetType().Name}, yet. Run this workflow with the 1.x executor.");
        }
    }

    private bool EnterRegion(MachineRegionEnter enter)
    {
        var resilience = MachineResilience.OfContainer(program.EvaluationOf(enter.Node), policy);
        DateTimeOffset? deadline = resilience.Timeout is { } timeout ? now + timeout : null;
        if (Image.Frames.Count > 0 && Image.Frames[^1] is RunImageRegionFrame top && top.Node.ToMachine() == enter.Node)
        {
            if (top.NotBefore is { } notBefore && now < notBefore)
                return false;
            ReplaceFrame(top, top with { NotBefore = null, Deadline = deadline });
        }
        else
        {
            Image = Image with { Frames = [.. Image.Frames, new RunImageRegionFrame(RunImageNodePath.Of(enter.Node), now, deadline, 0, null)] };
        }

        Image = Image with { Ip = Image.Ip + 1 };
        return true;
    }

    private void ExitRegion(MachineRegionExit exit)
    {
        var frame = RegionFrameOf(exit.Node);
        var evaluation = program.EvaluationOf(exit.Node);
        var inputs = MachineObserved.Cut(ReadInputs(exit.Node), policy.MaxPayloadValueBytes);
        var outputs = Image.LiveValues.Where(value => value.Node.ToMachine() == exit.Node).ToDictionary(value => value.Output, value => value.Value);
        events.Add(new NodeFinished(
            now, Attempt, Dyn(exit.Node), evaluation.BlockTypeId, WorkflowExecutionStepStatus.Succeeded, frame.StartedAt, now, Milliseconds(frame.StartedAt),
            inputs, outputs, null) { CallStackJson = CallStackJson() });
        ClearBodyScope(exit.Node);
        PopThrough(frame);
        Image = Image with { Ip = Image.Ip + 1 };
    }

    private void EnterBody(MachineBody body, IReadOnlyDictionary<string, object?> loopVariables)
    {
        ClearBodyScope(body.Container);
        if (body.CircularId)
            throw new MachineRuleFailure(new InvalidOperationException(WorkflowWalkTexts.CircularReference(body.Container.NodeId)));
        var map = new Dictionary<string, object?>(ReadInputs(body.Container));
        foreach (var (name, value) in loopVariables)
            map[name] = value;
        var admitted = Rule(() => ValueGate.SubCanvasInputs(body.Container.NodeId, body.Branch, body.Canvas, map));
        if (body.Depth > WorkflowGraphWalk.MaxCallDepth)
            throw new MachineRuleFailure(new InvalidOperationException(WorkflowWalkTexts.MaxDepth(WorkflowGraphWalk.MaxCallDepth)));
        foreach (var input in body.InputNodes)
            Write(input, Rule(() => RunImageValues.Canonicalize(program, input, admitted)).Json);
    }

    private Dictionary<string, object?> ResultOf(MachineBody body)
    {
        if (body.OutputNodes.Count == 0)
            return [];
        var all = RunImageValues.ReadCanvas(Image, program, body.Container, body.Branch);
        var result = new Dictionary<string, object?>();
        foreach (var outputNode in body.OutputNodes)
        {
            var resolved = new Dictionary<string, object?>();
            foreach (var edge in outputNode.Incoming)
                Rule(() => WorkflowExecutionHelpers.ApplyMappings(resolved, edge.SourceNodeId, edge.Mappings, all, outputNode));
            foreach (var entry in resolved)
                result[entry.Key] = entry.Value;
        }

        foreach (var port in body.ContainerNode.OutputPorts)
        {
            if (port.Sources.TryGetValue(body.Branch, out var key) && result.TryGetValue(key, out var value))
                result[port.Name] = value;
        }

        return result;
    }

    private void WriteContainerOutputs(MachineNodePath container, CompiledNode node, IReadOnlyDictionary<string, object?> outputs)
    {
        var bound = ReadInputs(container);
        var gated = Rule(() => ValueGate.Outputs(node, WorkflowNodeRun.WithPassthrough(node, bound, outputs)));
        Rule(() => WorkflowOutputSize.EnsureWithin(node.NodeId, gated, policy.MaxNodeOutputBytes));
        Write(container, Rule(() => RunImageValues.Canonicalize(program, container, gated)).Json);
    }

    private bool LoopTopStops()
    {
        if (DeadlineReached)
        {
            TimedOut();
            return true;
        }

        if (OutermostDueRegion() is { } due)
        {
            FailRegion(due, null);
            return true;
        }

        return false;
    }

    private RunImageLoopFrame LoopFrameOf(MachineNodePath container) =>
        Image.Frames.OfType<RunImageLoopFrame>().FirstOrDefault(frame => frame.Node.ToMachine() == container)
            ?? throw new RunImageException(MachineRules.ImageFrameMismatch, $"The run image holds no loop of '{container}'. Apply inputs only to images the machine wrote.");

    private static JsonElement NullElement()
    {
        using var document = JsonDocument.Parse("null");
        return document.RootElement.Clone();
    }

    private JsonElement ItemJson(MachineBody body, string name, object? value)
    {
        if (value is null)
            return NullElement();
        var types = PersistedValueCodec.CallTypes(body.ContainerNode, body.Branch, body.Canvas);
        using var document = JsonDocument.Parse(PersistedValueCodec.WriteAnswer(new Dictionary<string, object?> { [name] = value }, types));
        return document.RootElement.GetProperty(name).Clone();
    }

    private static object? ItemValue(MachineBody body, string name, JsonElement json)
    {
        if (json.ValueKind == JsonValueKind.Null)
            return null;
        var types = PersistedValueCodec.CallTypes(body.ContainerNode, body.Branch, body.Canvas);
        var read = PersistedValueCodec.ReadAnswer($"{{{Quoted(name)}:{json.GetRawText()}}}", types, "frame", body.ContainerNode.NodeId);
        return read.GetValueOrDefault(name);
    }

    private static string Quoted(string name) => "\"" + JsonEncodedText.Encode(name) + "\"";

    private static IReadOnlyDictionary<string, ClosedPortType?> CurrentTypes(MachineBody body) =>
        new Dictionary<string, ClosedPortType?> { ["Current"] = body.Canvas.InputTypes.GetValueOrDefault("Current") };

    private static JsonElement CurrentJson(MachineBody body, double value)
    {
        using var document = JsonDocument.Parse(PersistedValueCodec.WriteAnswer(new Dictionary<string, object?> { ["Current"] = value }, CurrentTypes(body)));
        return document.RootElement.GetProperty("Current").Clone();
    }

    private static double CurrentValue(MachineBody body, JsonElement json) =>
        Convert.ToDouble(
            PersistedValueCodec.ReadAnswer($"{{\"Current\":{json.GetRawText()}}}", CurrentTypes(body), "frame", body.ContainerNode.NodeId)["Current"],
            System.Globalization.CultureInfo.InvariantCulture);

    private static Dictionary<string, IReadOnlyList<JsonElement>> CopyCollected(RunImageLoopFrame frame) =>
        new(frame.Collected, StringComparer.Ordinal);

    private static void Append(Dictionary<string, IReadOnlyList<JsonElement>> collected, string name, JsonElement item) =>
        collected[name] = ((collected.GetValueOrDefault(name) as ImmutableList<JsonElement>) ?? ImmutableList.CreateRange(collected.GetValueOrDefault(name) ?? [])).Add(item);

    private static RunImageException BadFrame(string container, string why) =>
        new(MachineRules.ImageFrameMismatch, $"The loop frame of '{container}' {why}. Apply inputs only to images the machine wrote.");

    private void LoopEnter(MachineLoopEnter enter)
    {
        var container = enter.Node;
        var node = enter.Body.ContainerNode;
        var path = RunImageNodePath.Of(container);
        var empty = new Dictionary<string, IReadOnlyList<JsonElement>>(StringComparer.Ordinal);
        switch (enter.ContainerKind)
        {
            case MachineContainerKind.WhileLoop:
            {
                _ = WhileMaxOf(enter.Body);
                StartLoop(enter, new RunImageLoopFrame(path, 0, null, empty), new Dictionary<string, object?>());
                return;
            }

            case MachineContainerKind.ForLoop:
            {
                var plan = ForPlanOf(enter.Body);
                if (!plan.Holds(plan.From))
                {
                    FinishLoop(enter.Body, node, 0, empty, enter.ContainerKind, plan, null);
                    Image = Image with { Ip = enter.ExitTarget };
                    return;
                }

                StartLoop(enter, new RunImageLoopFrame(path, 0, CurrentJson(enter.Body, plan.From), empty), new Dictionary<string, object?> { ["Index"] = 0, ["Current"] = plan.From });
                return;
            }

            default:
            {
                var state = IterateOf(enter.Body);
                if (state.Items.Count == 0)
                {
                    FinishLoop(enter.Body, node, 0, empty, enter.ContainerKind, null, state.Plan);
                    Image = Image with { Ip = enter.ExitTarget };
                    return;
                }

                StartLoop(enter, new RunImageLoopFrame(path, 0, null, empty), new Dictionary<string, object?> { ["Item"] = state.Items[0], ["Index"] = 0 });
                return;
            }
        }
    }

    private void StartLoop(MachineLoopEnter enter, RunImageLoopFrame frame, IReadOnlyDictionary<string, object?> variables)
    {
        Image = Image with { Frames = [.. Image.Frames, frame] };
        if (LoopTopStops())
            return;
        EnterBody(enter.Body, variables);
        Image = Image with { Ip = Image.Ip + 1 };
    }

    private void LoopNext(MachineLoopNext next)
    {
        var container = next.Node;
        var body = next.Body;
        var node = body.ContainerNode;
        var frame = LoopFrameOf(container);
        var result = ResultOf(body);
        var collected = CopyCollected(frame);
        var index = frame.Index + 1;
        switch (next.ContainerKind)
        {
            case MachineContainerKind.WhileLoop:
            {
                var max = WhileMaxOf(body);
                if (index > max)
                    throw BadFrame(container.ToString(), "is past its limit");
                if (!Rule(() => ContainerRules.WhileContinues(result)))
                {
                    FinishLoop(body, node, index, collected, next.ContainerKind, null, null);
                    PopLoop(frame);
                    return;
                }

                NextIteration(next, frame, index, null, new Dictionary<string, object?>(), collected, () =>
                {
                    if (index >= max)
                        throw new MachineRuleFailure(ContainerRules.WhileExceeded(max));
                });
                return;
            }

            case MachineContainerKind.ForLoop:
            {
                var plan = ForPlanOf(body);
                if (index > plan.MaxIterations)
                    throw BadFrame(container.ToString(), "is past its limit");
                var reached = CurrentValue(body, frame.Current!.Value);
                if (!double.IsFinite(reached) || !plan.Holds(reached) || (plan.Step > 0 ? reached < plan.From : reached > plan.From) || (frame.Index == 0 && reached.CompareTo(plan.From) != 0))
                    throw BadFrame(container.ToString(), "does not hold a value its iterations could have reached");
                foreach (var name in plan.Collected)
                    Append(collected, name, ItemJson(body, name, result.GetValueOrDefault(name)));
                var current = reached + plan.Step;
                if (!plan.Holds(current))
                {
                    FinishLoop(body, node, index, collected, next.ContainerKind, plan, null);
                    PopLoop(frame);
                    return;
                }

                NextIteration(next, frame, index, CurrentJson(body, current), new Dictionary<string, object?> { ["Index"] = index, ["Current"] = current }, collected, () =>
                {
                    if (index >= plan.MaxIterations)
                        throw new MachineRuleFailure(ContainerRules.ForExceeded(plan.MaxIterations));
                });
                return;
            }

            default:
            {
                var state = IterateOf(body);
                if (index > state.Items.Count)
                    throw BadFrame(container.ToString(), "is past the end of its collection");
                if (result.TryGetValue("Result", out var produced))
                    Append(collected, "Results", ItemJson(body, "Result", produced));
                if (index >= state.Items.Count)
                {
                    FinishLoop(body, node, index, collected, next.ContainerKind, null, state.Plan);
                    PopLoop(frame);
                    return;
                }

                NextIteration(next, frame, index, null, new Dictionary<string, object?> { ["Item"] = state.Items[index], ["Index"] = index }, collected, () =>
                {
                    if (index >= state.Plan.MaxItems)
                        throw new MachineRuleFailure(ContainerRules.IterateExceeded(state.Plan.MaxItems));
                });
                return;
            }
        }
    }

    private void PopLoop(RunImageLoopFrame frame)
    {
        Image = Image with { Frames = [.. Image.Frames.Where(candidate => !ReferenceEquals(candidate, frame))], Ip = Image.Ip + 1 };
    }

    private void NextIteration(
        MachineLoopNext next, RunImageLoopFrame frame, int index, JsonElement? current, IReadOnlyDictionary<string, object?> variables,
        Dictionary<string, IReadOnlyList<JsonElement>> collected, Action limit)
    {
        if (LoopTopStops())
            return;
        limit();
        EnterBody(next.Body, variables);
        ReplaceFrame(frame, new RunImageLoopFrame(frame.Node, index, current, collected));
        Image = Image with { Ip = next.BodyTarget };
    }

    private void FinishLoop(
        MachineBody body, CompiledNode node, int iterations, Dictionary<string, IReadOnlyList<JsonElement>> collected,
        MachineContainerKind kind, ForLoopPlan? forPlan, IterateOverPlan? iteratePlan)
    {
        var outputs = new Dictionary<string, object?>(StringComparer.Ordinal);
        switch (kind)
        {
            case MachineContainerKind.WhileLoop:
                outputs["Iterations"] = iterations;
                break;
            case MachineContainerKind.ForLoop:
                outputs["Iterations"] = iterations;
                foreach (var name in forPlan!.Collected)
                {
                    var items = (collected.GetValueOrDefault(name) ?? []).Select(json => ItemValue(body, name, json));
                    outputs[name] = Rule(() => ContainerRules.Collection(node.Types, name, items));
                }

                break;
            default:
                if (iteratePlan!.WritesResults)
                {
                    var items = (collected.GetValueOrDefault("Results") ?? []).Select(json => ItemValue(body, "Result", json));
                    outputs["Results"] = Rule(() => ContainerRules.Collection(node.Types, "Results", items));
                }

                break;
        }

        WriteContainerOutputs(body.Container, node, outputs);
    }
}
