using System.Collections;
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
            ?? throw new MachineStepException(MachineRules.ImageFrameMismatch, $"The run image holds no region of '{container}'.");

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
        var index = Image.Frames.ToList().IndexOf(frame);
        Image = Image with { Frames = [.. Image.Frames.Take(index)] };
    }

    private void PopAbove(RunImageFrame frame)
    {
        var index = Image.Frames.ToList().IndexOf(frame);
        Image = Image with { Frames = [.. Image.Frames.Take(index + 1)] };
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

    private IReadOnlyDictionary<string, object?> ReadInputs(MachineNodePath container) =>
        RunImageValues.ReadNode(Image, program, container.InputsOf());

    private void FailRegion(RunImageRegionFrame frame, MachineLeafError? error)
    {
        var container = frame.Node.ToMachine();
        var evaluation = program.EvaluationOf(container);
        var resilience = MachineResilience.OfContainer(evaluation, policy);
        PopAbove(frame);
        error ??= MachineErrors.Timeout(resilience.Timeout ?? TimeSpan.Zero);
        if (DeadlineReached)
        {
            TimedOut();
            return;
        }

        if (error.EscapesPolicy)
        {
            FailRun(FailureOf(container, evaluation.BlockTypeId, error), error.RunRetryable);
            return;
        }

        if (error.Retryable && frame.RetryAttempt < resilience.EffectiveRetries)
        {
            var notBefore = resilience.RetryNotBefore(now, frame.RetryAttempt);
            Log(evaluation, LogEntryLevel.Warning,
                $"Retrying block '{DisplayName(evaluation)}' (attempt {frame.RetryAttempt + 1}/{resilience.RetryCount}) due to: {error.Message}");
            ClearBodyScope(container);
            ReplaceFrame(frame, frame with { RetryAttempt = frame.RetryAttempt + 1, NotBefore = notBefore, Deadline = null });
            Image = Image with { Pending = new RunImageNotPending(), Ip = program.RegionEnterOf(container) };
            Settle();
            return;
        }

        var inputs = ReadInputsOrNull(container);
        ApplyPolicy(SubjectOf(evaluation, frame), error, inputs, frame.StartedAt);
    }

    private IReadOnlyDictionary<string, object?>? ReadInputsOrNull(MachineNodePath container) =>
        Image.LiveValues.Any(value => value.Node.ToMachine() == container.InputsOf()) ? ReadInputs(container) : null;

    public void Settle()
    {
        while (Image.Ending is null)
        {
            if (Image.Ip < 0 || Image.Ip >= program.Instructions.Count)
                throw new RunImageException(RunImageRules.IpOutsideProgram, $"The run image is at instruction {Image.Ip}, and the program has {program.Instructions.Count}. Discard the image and start the run again.");
            var instruction = program.Instructions[Image.Ip];
            if (instruction is MachineLeaf skipped && Image.Skipped.Any(path => path.ToMachine() == skipped.Node))
            {
                Log(skipped, LogEntryLevel.Warning, "Node skipped due to upstream error policy.");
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
            catch (Exception ex) when (MachineErrors.IsFailureOfTheNode(ex))
            {
                var region = Image.Frames.OfType<RunImageRegionFrame>().LastOrDefault()
                    ?? throw new MachineStepException(MachineRules.ImageFrameMismatch, $"Instruction {Image.Ip} failed outside every region.", ex);
                FailRegion(region, MachineErrors.Of(ex, false));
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
                var branch = jumpIf.Test == MachineJumpTest.IsTrue ? ContainerRules.IfElseBranch(inputs) : ContainerRules.IfPresentBranch(inputs);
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
        var inputs = ReadInputs(exit.Node);
        var outputs = Image.LiveValues.Where(value => value.Node.ToMachine() == exit.Node).ToDictionary(value => value.Output, value => value.Value);
        events.Add(new NodeFinished(
            now, Attempt, exit.Node, evaluation.BlockTypeId, WorkflowExecutionStepStatus.Succeeded, frame.StartedAt, now, Milliseconds(frame.StartedAt),
            inputs, outputs, null));
        ClearBodyScope(exit.Node);
        PopThrough(frame);
        Image = Image with { Ip = Image.Ip + 1 };
    }

    private void EnterBody(MachineBody body, IReadOnlyDictionary<string, object?> loopVariables)
    {
        ClearBodyScope(body.Container);
        if (body.CircularId)
            throw new InvalidOperationException($"Circular reference detected at node '{body.Container.NodeId}'. Sub-canvas execution aborted.");
        var map = new Dictionary<string, object?>(ReadInputs(body.Container));
        foreach (var (name, value) in loopVariables)
            map[name] = value;
        var admitted = ValueGate.SubCanvasInputs(body.Container.NodeId, body.Branch, body.Canvas, map);
        if (body.Depth > WorkflowGraphWalk.MaxCallDepth)
            throw new InvalidOperationException($"Workflow execution exceeded max depth of {WorkflowGraphWalk.MaxCallDepth}. Possible recursion.");
        foreach (var input in body.InputNodes)
            Write(input, RunImageValues.Canonicalize(program, input, admitted).Json);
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
                WorkflowExecutionHelpers.ApplyMappings(resolved, edge.SourceNodeId, edge.Mappings, all, outputNode);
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
        var gated = ValueGate.Outputs(node, WorkflowNodeRun.WithPassthrough(node, bound, outputs));
        WorkflowOutputSize.EnsureWithin(node.NodeId, gated, policy.MaxNodeOutputBytes);
        Write(container, RunImageValues.Canonicalize(program, container, gated).Json);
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
            ?? throw new MachineStepException(MachineRules.ImageFrameMismatch, $"The run image holds no loop of '{container}'.");

    private static string CollectedKey(MachineContainerKind kind, string name) => kind == MachineContainerKind.IterateOver ? "Results" : name;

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

    private static Dictionary<string, List<JsonElement>> CopyCollected(RunImageLoopFrame frame) =>
        frame.Collected.ToDictionary(entry => entry.Key, entry => entry.Value.ToList(), StringComparer.Ordinal);

    private static IReadOnlyDictionary<string, IReadOnlyList<JsonElement>> Frozen(Dictionary<string, List<JsonElement>> collected) =>
        collected.ToDictionary(entry => entry.Key, entry => (IReadOnlyList<JsonElement>)entry.Value, StringComparer.Ordinal);

    private static JsonElement Number(double value)
    {
        using var document = JsonDocument.Parse(value.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
        return document.RootElement.Clone();
    }

    private void LoopEnter(MachineLoopEnter enter)
    {
        var container = enter.Node;
        var node = enter.Body.ContainerNode;
        var bound = ReadInputs(container);
        var path = RunImageNodePath.Of(container);
        switch (enter.ContainerKind)
        {
            case MachineContainerKind.WhileLoop:
            {
                _ = ContainerRules.WhileMaxIterations(bound);
                StartLoop(enter, new RunImageLoopFrame(path, 0, null, Frozen(new Dictionary<string, List<JsonElement>>())), new Dictionary<string, object?>());
                return;
            }

            case MachineContainerKind.ForLoop:
            {
                var plan = ContainerRules.ForPlan(bound, node.OutputPorts.Select(port => port.Name), node.Types);
                if (!plan.Holds(plan.From))
                {
                    FinishLoop(enter.Body, node, 0, plan.Collected.ToDictionary(name => name, _ => new List<JsonElement>(), StringComparer.Ordinal), null, enter.ContainerKind, plan, null);
                    Image = Image with { Ip = enter.ExitTarget };
                    return;
                }

                StartLoop(enter, new RunImageLoopFrame(path, 0, Number(plan.From), Frozen(new Dictionary<string, List<JsonElement>>())), new Dictionary<string, object?> { ["Index"] = 0, ["Current"] = plan.From });
                return;
            }

            default:
            {
                var plan = ContainerRules.IteratePlan(bound, node.Types);
                var items = plan.Items.Cast<object?>().ToList();
                if (items.Count == 0)
                {
                    FinishLoop(enter.Body, node, 0, new Dictionary<string, List<JsonElement>>(), plan.WritesResults, enter.ContainerKind, null, plan);
                    Image = Image with { Ip = enter.ExitTarget };
                    return;
                }

                StartLoop(enter, new RunImageLoopFrame(path, 0, null, Frozen(new Dictionary<string, List<JsonElement>>())), new Dictionary<string, object?> { ["Item"] = items[0], ["Index"] = 0 });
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
        var bound = ReadInputs(container);
        var result = ResultOf(body);
        var collected = CopyCollected(frame);
        var index = frame.Index + 1;
        switch (next.ContainerKind)
        {
            case MachineContainerKind.WhileLoop:
            {
                var max = ContainerRules.WhileMaxIterations(bound);
                if (!ContainerRules.WhileContinues(result))
                {
                    FinishLoop(body, node, index, collected, null, next.ContainerKind, null, null);
                    PopLoop(frame);
                    return;
                }

                NextIteration(next, frame, index, null, new Dictionary<string, object?>(), collected);
                return;
            }

            case MachineContainerKind.ForLoop:
            {
                var plan = ContainerRules.ForPlan(bound, node.OutputPorts.Select(port => port.Name), node.Types);
                foreach (var name in plan.Collected)
                {
                    collected[name] = collected.GetValueOrDefault(name) ?? [];
                    collected[name].Add(ItemJson(body, name, result.GetValueOrDefault(name)));
                }

                var current = frame.Current!.Value.GetDouble() + plan.Step;
                if (!plan.Holds(current))
                {
                    FinishLoop(body, node, index, collected, null, next.ContainerKind, plan, null);
                    PopLoop(frame);
                    return;
                }

                NextIteration(next, frame, index, Number(current), new Dictionary<string, object?> { ["Index"] = index, ["Current"] = current }, collected);
                return;
            }

            default:
            {
                var plan = ContainerRules.IteratePlan(bound, node.Types);
                if (result.TryGetValue("Result", out var produced))
                {
                    collected["Results"] = collected.GetValueOrDefault("Results") ?? [];
                    collected["Results"].Add(ItemJson(body, "Result", produced));
                }

                var items = plan.Items.Cast<object?>().ToList();
                if (index >= items.Count)
                {
                    FinishLoop(body, node, index, collected, plan.WritesResults, next.ContainerKind, null, plan);
                    PopLoop(frame);
                    return;
                }

                NextIteration(next, frame, index, null, new Dictionary<string, object?> { ["Item"] = items[index], ["Index"] = index }, collected);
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
        Dictionary<string, List<JsonElement>> collected)
    {
        if (LoopTopStops())
            return;
        var bound = ReadInputs(next.Node);
        var node = next.Body.ContainerNode;
        switch (next.ContainerKind)
        {
            case MachineContainerKind.WhileLoop:
                var whileMax = ContainerRules.WhileMaxIterations(bound);
                if (index >= whileMax)
                    throw ContainerRules.WhileExceeded(whileMax);
                break;
            case MachineContainerKind.ForLoop:
                var plan = ContainerRules.ForPlan(bound, node.OutputPorts.Select(port => port.Name), node.Types);
                if (index >= plan.MaxIterations)
                    throw ContainerRules.ForExceeded(plan.MaxIterations);
                break;
            default:
                var iterate = ContainerRules.IteratePlan(bound, node.Types);
                if (index >= iterate.MaxItems)
                    throw ContainerRules.IterateExceeded(iterate.MaxItems);
                break;
        }

        EnterBody(next.Body, variables);
        ReplaceFrame(frame, new RunImageLoopFrame(frame.Node, index, current, Frozen(collected)));
        Image = Image with { Ip = next.BodyTarget };
    }

    private void FinishLoop(
        MachineBody body, CompiledNode node, int iterations, Dictionary<string, List<JsonElement>> collected, bool? writesResults,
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
                    outputs[name] = ContainerRules.Collection(node.Types, name, items);
                }

                break;
            default:
                if (iteratePlan!.WritesResults)
                {
                    var items = (collected.GetValueOrDefault("Results") ?? []).Select(json => ItemValue(body, "Result", json));
                    outputs["Results"] = ContainerRules.Collection(node.Types, "Results", items);
                }

                break;
        }

        WriteContainerOutputs(body.Container, node, outputs);
    }
}
