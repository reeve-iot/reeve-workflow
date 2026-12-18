using System.Text.Json;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine;

internal sealed partial class MachineTransition
{
    private const int ErrorMessageLimit = 2000;
    private const int StackTraceLimit = 8000;

    private readonly MachineProgram program;
    private readonly MachineBlockPolicy policy;
    private readonly DateTimeOffset now;
    private readonly List<MachineEvent> events = [];

    public MachineTransition(MachineProgram program, MachineBlockPolicy policy, RunImage image, DateTimeOffset now)
    {
        this.program = program;
        this.policy = policy;
        this.now = now;
        Image = image;
    }

    public RunImage Image { get; private set; }

    public MachineStep Result => new(Image, events);

    private int Attempt => Image.Clock.Attempt;

    private bool DeadlineReached => Image.Clock.Deadline is { } deadline && now >= deadline;

    public static MachineStep Start(MachineProgram program, MachineBlockPolicy policy, MachineRunStart start, DateTimeOffset now)
    {
        for (var index = 0; index < program.Instructions.Count; index++)
        {
            if (program.Instructions[index] is MachineTryEnter or MachineTryExit)
                throw new MachineStepException(MachineRules.InstructionNotExecutable,
                    $"The machine does not execute instruction {index}, a {program.Instructions[index].GetType().Name}, yet. Run this workflow with the 1.x executor.");
        }

        foreach (var leaf in program.Instructions.OfType<MachineLeaf>())
            MachineResilience.Refuse(leaf, policy, now);

        var parameters = RunImageValues.CanonicalizeParameters(program, start.Parameters);
        var (trigger, _) = RunImageValues.CanonicalizeTrigger(start.TriggerId, start.Envelope);
        var retry = start.RunRetryPolicy;
        var timeout = start.ExecutionTimeoutSeconds is > 0 ? start.ExecutionTimeoutSeconds : null;
        var root = program.Versions[0];
        var image = new RunImage
        {
            ExecutionId = start.ExecutionId,
            UserId = start.UserId,
            WorkflowId = root.WorkflowId,
            RootVersionId = root.VersionId,
            PinnedVersions = [.. program.Versions.Select(version => new RunImagePinnedVersion(version.WorkflowId, version.VersionId))],
            ProgramFingerprint = program.Fingerprint,
            Parameters = parameters.Json,
            Trigger = trigger,
            Clock = new RunImageClock(now, timeout is { } seconds ? now + TimeSpan.FromSeconds(seconds) : null, 1, null),
            Ip = 0,
            Frames = [],
            Handlers = [],
            LiveValues = [],
            Skipped = [],
            Pending = new RunImageNotPending(),
            LeafStates = [],
            Noted = [],
            Run = new RunImageRunPolicy(
                timeout, WorkflowRunAttempt.AttemptsAllowed(retry), retry?.InitialDelayMs ?? 0,
                retry?.BackoffStrategy is "exponential" or "Exponential"),
        };
        var transition = new MachineTransition(program, policy, image, now);
        transition.events.Add(new RunStarted(now, 1, start.ExecutionId, root.WorkflowId, root.VersionId, now, image.Clock.Deadline, null));
        transition.Settle();
        return transition.Result;
    }

    public void Apply(MachineInput input)
    {
        if (Image.Ending is not null)
        {
            if (input is Cancel)
                return;
            throw NotExpected(input);
        }

        CheckFrames();
        switch (input)
        {
            case Cancel:
                End(RunImageEndingKind.Cancelled, WorkflowExecutionStatus.Cancelled, WorkflowRunEnding.CancelledMessage, null);
                return;
            case RunDeadlineReached:
                if (Image.Clock.Deadline is not { } deadline || now < deadline)
                    throw new MachineStepException(MachineRules.DeadlineNotDue, $"The run's deadline has not come at {now:O}. Apply it when it does.");
                TimedOut();
                return;
            case RegionDeadlineReached reached:
                RegionDeadline(reached.Node);
                return;
            case RegionRestarted restarted:
                RegionRestart(restarted.Node);
                return;
        }

        var leaf = CurrentLeaf();
        switch (input)
        {
            case LeafStarted started:
                BeginLeaf(leaf, started.Node);
                break;
            case LeafCompleted completed:
                RequireStarted(leaf);
                Complete(leaf, completed.Outputs, completed.ObservedInputs);
                break;
            case LeafFailed failed:
                RequireStarted(leaf);
                Fail(leaf, failed.Error, failed.ObservedInputs);
                break;
            case LeafTimedOut:
                RequireStarted(leaf);
                TimeOut(leaf, ((LeafTimedOut)input).ObservedInputs);
                break;
            case LeafWaits waits:
                RequireStarted(leaf);
                if (Image.Frames.Count > 0)
                    throw new MachineStepException(MachineRules.WaitInRegion, $"The leaf '{leaf.Node}' sits inside a container and asked to wait, which the machine cannot hold yet. Run this workflow with the 1.x executor.");
                Image = Image with { Pending = new RunImageWaiting(waits.Spec, now) };
                events.Add(new NodeWaiting(now, Attempt, leaf.Node, waits.Spec));
                break;
            case Woken woken:
                if (Image.Pending is not RunImageWaiting)
                    throw NotExpected(input);
                events.Add(new NodeWoke(now, Attempt, leaf.Node));
                Complete(leaf, woken.Outputs, null);
                break;
            case WaitTimedOut:
                WaitTimeOut(leaf);
                break;
            default:
                throw NotExpected(input);
        }
    }

    private void CheckFrames() => CheckFrames(program, Image);

    private static void CheckLoopFrame(MachineProgram program, RunImageLoopFrame loop)
    {
        var container = loop.Node.ToMachine();
        var enter = program.LoopOf(container);
        var names = loop.Collected.Keys.Order(StringComparer.Ordinal).ToList();
        if (loop.Index < 0)
            throw FramesRefused($"The loop frame of '{container}' holds a negative index.");
        switch (enter.ContainerKind)
        {
            case MachineContainerKind.WhileLoop when loop.Current is not null || names.Count > 0:
                throw FramesRefused($"The loop frame of '{container}' holds a value a WhileLoop does not keep.");
            case MachineContainerKind.ForLoop:
            {
                var declared = enter.Body.ContainerNode.OutputPorts.Select(port => port.Name).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
                if (loop.Current is not { ValueKind: System.Text.Json.JsonValueKind.Number })
                    throw FramesRefused($"The loop frame of '{container}' holds no running number.");
                if (!(loop.Index == 0 ? names.Count == 0 : names.SequenceEqual(declared)) || loop.Collected.Values.Any(list => list.Count != loop.Index))
                    throw FramesRefused($"The loop frame of '{container}' collects outputs that do not fit its iteration.");
                break;
            }

            case MachineContainerKind.IterateOver:
                if (loop.Current is not null || names.Any(name => name != "Results") || loop.Collected.Values.Any(list => list.Count > loop.Index))
                    throw FramesRefused($"The loop frame of '{container}' collects outputs that do not fit its iteration.");
                break;
        }
    }

    private static RunImageException FramesRefused(string why) =>
        new(MachineRules.ImageFrameMismatch, $"{why} Apply inputs only to images the machine wrote.");

    internal static void CheckFrames(MachineProgram program, RunImage image)
    {
        if (image.Ip < 0 || image.Ip >= program.Instructions.Count)
            throw new RunImageException(RunImageRules.IpOutsideProgram, $"The run image is at instruction {image.Ip}, and the program has {program.Instructions.Count}. Discard the image and start the run again.");
        var expected = program.FramesAt(image.Ip);
        var actual = image.Frames;
        if (expected.Count != actual.Count
            || expected.Where((frame, index) => actual[index].Node.ToMachine() != frame.Path || (actual[index] is RunImageLoopFrame) != frame.Loop).Any())
            throw FramesRefused($"The frames of the run image are not the containers around instruction {image.Ip}.");
        for (var index = 0; index < actual.Count; index++)
        {
            switch (actual[index])
            {
                case RunImageRegionFrame { NotBefore: not null } when index != actual.Count - 1 || program.Instructions[image.Ip] is not MachineRegionEnter:
                    throw FramesRefused("A region frame waits out a retry backoff away from its entry.");
                case RunImageRegionFrame { NotBefore: null } when index == actual.Count - 1 && program.Instructions[image.Ip] is MachineRegionEnter && image.Pending is RunImageNotPending:
                    throw FramesRefused("The region frame at its entry is not in a retry backoff.");
                case RunImageLoopFrame loop:
                    CheckLoopFrame(program, loop);
                    break;
            }
        }
    }

    private MachineLeaf CurrentLeaf()
    {
        return program.Instructions[Image.Ip] switch
        {
            MachineLeaf leaf when Image.Skipped.Any(skipped => skipped.ToMachine() == leaf.Node) => throw NotSettled(leaf.Node),
            MachineLeaf leaf => leaf,
            MachineEnd => throw NotSettled(null),
            var other => throw new MachineStepException(MachineRules.ImageNotSettled,
                $"The run image rests on instruction {Image.Ip}, a {other.GetType().Name}, which the machine runs without stopping. Apply inputs only to images the machine wrote."),
        };
    }

    private static MachineStepException NotSettled(MachineNodePath? node) => new(MachineRules.ImageNotSettled,
        node is null
            ? "The run image rests on the end instruction without having ended. Apply inputs only to images the machine wrote."
            : $"The run image rests on skipped node '{node}'. Apply inputs only to images the machine wrote.");

    private MachineStepException NotExpected(MachineInput input) => new(MachineRules.InputNotExpected,
        $"A {input.GetType().Name} does not fit a run that is {Describe(Image)}. Ask Decide what to apply.");

    private static string Describe(RunImage image) => image.Ending is not null ? "over"
        : image.Pending switch { RunImageStarted => "running a leaf", RunImageWaiting => "waiting", _ => "between leaves" };

    private void RequireStarted(MachineLeaf leaf)
    {
        if (Image.Pending is not RunImageStarted started)
            throw new MachineStepException(MachineRules.InputNotExpected, $"The leaf '{leaf.Node}' has not been started. Apply LeafStarted first.");
        if (started.Node.ToMachine() != leaf.Node)
            throw new MachineStepException(MachineRules.ImagePendingMismatch, $"The run image says '{started.Node.ToMachine()}' is running, and the instruction pointer is at '{leaf.Node}'.");
    }

    private RunImageLeafState? StateOf(MachineNodePath node) => Image.LeafStates.FirstOrDefault(state => state.Node.ToMachine() == node);

    private void SetState(RunImageLeafState state) =>
        Image = Image with { LeafStates = [.. Image.LeafStates.Where(other => other.Node != state.Node), state] };

    private string DisplayName(MachineLeaf leaf) => policy.Blocks.TryGetValue(leaf.BlockTypeId, out var facts) ? facts.DisplayName : leaf.BlockTypeId;

    private int? IterationIndex => Image.Frames.OfType<RunImageLoopFrame>().LastOrDefault()?.Index;

    private void Log(MachineLeaf leaf, LogEntryLevel level, string message) =>
        events.Add(new NodeLogged(now, Attempt, leaf.Node, leaf.BlockTypeId, level, message, IterationIndex));

    private void BeginLeaf(MachineLeaf leaf, MachineNodePath node)
    {
        if (node != leaf.Node)
            throw new MachineStepException(MachineRules.ImagePendingMismatch, $"The leaf to start is '{node}', and the instruction pointer is at '{leaf.Node}'.");
        var resilience = MachineResilience.Of(leaf, policy);
        var path = RunImageNodePath.Of(leaf.Node);
        var state = StateOf(leaf.Node);
        var recovered = false;
        switch (Image.Pending)
        {
            case RunImageNotPending:
                if (Image.Clock.AttemptNotBefore is { } attemptNotBefore && now < attemptNotBefore || state?.NotBefore is { } notBefore && now < notBefore)
                    throw new MachineStepException(MachineRules.LeafNotDue, $"The leaf '{leaf.Node}' may not start before its attempt or its retry backoff is over. Ask Decide when.");
                if (resilience.RetryCountIgnored is { } ignored)
                {
                    var unused = $"Retry count {ignored} is not used: block '{leaf.BlockTypeId}' does not declare itself idempotent and this node does not set 'retryEnabled'. Set it to ask for those retries.";
                    var key = $"{leaf.Node.NodeId}\0{unused}";
                    if (!Image.Noted.Contains(key))
                    {
                        Log(leaf, LogEntryLevel.Warning, unused);
                        Image = Image with { Noted = [.. Image.Noted, key] };
                    }
                }

                state = (state ?? new RunImageLeafState(path, 0, null, null, now)) with { NotBefore = null };
                break;
            case RunImageStarted started:
                if (started.Node.ToMachine() != leaf.Node)
                    throw new MachineStepException(MachineRules.ImagePendingMismatch, $"The run image says '{started.Node.ToMachine()}' is running, and the instruction pointer is at '{leaf.Node}'.");
                if (!policy.IsIdempotent(leaf))
                    throw new MachineStepException(MachineRules.RecoveryNotIdempotent,
                        $"The leaf '{leaf.Node}' was started before its run was resumed, and block '{leaf.BlockTypeId}' is not idempotent, so it cannot run again. End the run.");
                recovered = true;
                state = (state ?? new RunImageLeafState(path, 0, null, null, now)) with { NotBefore = null, StartedAt = now };
                break;
            default:
                throw NotExpected(new LeafStarted(node));
        }

        SetState(state with { Deadline = resilience.Timeout is { } timeout && !leaf.Evaluates ? now + timeout : null });
        Image = Image with { Pending = new RunImageStarted(path, now) };
        events.Add(new NodeStarted(now, Attempt, leaf.Node, leaf.BlockTypeId, DisplayName(leaf), state.RetryAttempt, recovered));
    }

    private DateTimeOffset StartedAtOf(MachineLeaf leaf) =>
        StateOf(leaf.Node)?.StartedAt ?? (Image.Pending as RunImageStarted)?.At ?? now;

    private void Complete(MachineLeaf leaf, RunImageCanonicalValues outputs, IReadOnlyDictionary<string, object?>? inputs)
    {
        if (leaf.Evaluates)
        {
            Write(leaf.Node.InputsOf(), outputs.Json);
            Image = Image with
            {
                LeafStates = [.. Image.LeafStates.Where(state => state.Node.ToMachine() != leaf.Node)],
                Pending = new RunImageNotPending(),
                Ip = Image.Ip + 1,
            };
            Settle();
            return;
        }

        var startedAt = StartedAtOf(leaf);
        events.Add(new NodeFinished(now, Attempt, leaf.Node, leaf.BlockTypeId, WorkflowExecutionStepStatus.Succeeded, startedAt, now,
            Milliseconds(startedAt), inputs, outputs.Json, null));
        Keep(leaf.Node, outputs.Json, leaf.ContinueAt);
    }

    private long Milliseconds(DateTimeOffset startedAt) => (long)(now - startedAt).TotalMilliseconds;

    private void Write(MachineNodePath path, IReadOnlyDictionary<string, JsonElement> values)
    {
        if (path.NodeId == MachineNodePath.InputsId)
            ForgetInputs();
        Image = Image with
        {
            LiveValues =
            [
                .. Image.LiveValues.Where(value => value.Node.ToMachine() != path),
                .. values.Select(entry => RunImageLiveValue.Of(path, entry.Key, entry.Value)),
            ],
        };
    }

    private void Keep(MachineNodePath path, IReadOnlyDictionary<string, JsonElement> outputs, int? continueAt)
    {
        Write(path, outputs);
        Image = Image with
        {
            LeafStates = [.. Image.LeafStates.Where(state => state.Node.ToMachine() != path)],
            Pending = new RunImageNotPending(),
            Ip = continueAt ?? Image.Ip + 1,
        };
        Settle();
    }

    private void TimeOut(MachineLeaf leaf, IReadOnlyDictionary<string, object?>? inputs)
    {
        if (DeadlineReached)
        {
            TimedOut();
            return;
        }

        if (OutermostDueRegion() is { } due)
        {
            FailRegion(due, null);
            return;
        }

        if (leaf.Evaluates)
            throw new MachineStepException(MachineRules.TimeoutNotDue, $"The leaf '{leaf.Node}' binds the inputs of a container and has no timeout of its own, so it cannot time out.");
        if (StateOf(leaf.Node)?.Deadline is { } deadline && now < deadline)
            throw new MachineStepException(MachineRules.TimeoutNotDue, $"The leaf '{leaf.Node}' has until {deadline:O}. Apply its timeout then.");
        var resilience = MachineResilience.Of(leaf, policy);
        Fail(leaf, MachineErrors.Timeout(resilience.Timeout ?? TimeSpan.Zero), inputs);
    }

    private void WaitTimeOut(MachineLeaf leaf)
    {
        if (Image.Pending is not RunImageWaiting { Spec.Timeout: { } timeout } waiting)
            throw NotExpected(new WaitTimedOut());
        if (now < waiting.Since + timeout)
            throw new MachineStepException(MachineRules.WaitNotDue, $"The wait has until {waiting.Since + timeout:O}. Apply its timeout then.");
        Fail(leaf, new MachineLeafError(
            MachineRules.WaitTimedOut, null, $"The wait timed out after {timeout}.", "WaitTimedOut", null, false, false, true), null);
    }

    private sealed record Subject(
        MachineNodePath Path, CompiledNode Compiled, string BlockTypeId, string DisplayName, int? ContinueAt, IReadOnlyList<MachineNodePath> Downstream,
        RunImageRegionFrame? Region);

    private Subject SubjectOf(MachineLeaf leaf, RunImageRegionFrame? region = null) =>
        new(leaf.Node, leaf.Compiled, leaf.BlockTypeId, DisplayName(leaf), leaf.ContinueAt, leaf.Downstream, region);

    private void Fail(MachineLeaf leaf, MachineLeafError error, IReadOnlyDictionary<string, object?>? inputs)
    {
        if (DeadlineReached)
        {
            TimedOut();
            return;
        }

        if (error.EscapesPolicy)
        {
            if (error.ExceptionType == nameof(InvalidBlockTypeException))
                Log(leaf, LogEntryLevel.Error, $"Block type '{leaf.BlockTypeId}' not found.");
            FailRun(FailureOf(leaf.Node, leaf.BlockTypeId, error), error.RunRetryable);
            return;
        }

        var resilience = MachineResilience.Of(leaf, policy);
        var retried = StateOf(leaf.Node)?.RetryAttempt ?? 0;
        if (error.Retryable && retried < resilience.EffectiveRetries)
        {
            Retry(leaf, error, resilience, retried);
            return;
        }

        ApplyPolicy(SubjectOf(leaf), error, inputs, StartedAtOf(leaf));
    }

    private void ApplyPolicy(Subject subject, MachineLeafError error, IReadOnlyDictionary<string, object?>? inputs, DateTimeOffset startedAt)
    {
        var config = subject.Compiled.ErrorPolicy;
        var message = Cut(error.Message, ErrorMessageLimit);
        var stack = error.StackTrace is { Length: > StackTraceLimit } ? error.StackTrace[..StackTraceLimit] : error.StackTrace;
        var errorJson = JsonSerializer.Serialize(
            new WorkflowNodeErrorNote(error.ExceptionType, message, subject.BlockTypeId, subject.Path.NodeId,
                config.Policy != NodeErrorPolicy.FailWorkflow ? "errorPolicy" : null, config.Policy.ToString(), now),
            CoreJson.Info<WorkflowNodeErrorNote>());
        var display = subject.DisplayName;
        switch (config.Policy)
        {
            case NodeErrorPolicy.ContinueWithDefault:
                ContinueWithDefault(subject, error, config, message, errorJson, display, inputs, startedAt);
                break;
            case NodeErrorPolicy.EmitError:
                EmitError(subject, error, message, errorJson, display, inputs, startedAt);
                break;
            case NodeErrorPolicy.Skip:
                Leave(subject);
                Log(subject, LogEntryLevel.Warning, $"Block '{display}' failed with error (Skip policy): {message}. Skipping node and downstream nodes.");
                Image = Image with
                {
                    Skipped = [.. Image.Skipped.Select(skipped => skipped.ToMachine()).Union(subject.Downstream).Order().Select(RunImageNodePath.Of)],
                };
                events.Add(Finished(subject, WorkflowExecutionStepStatus.Skipped, startedAt, inputs, null, new MachineNodeError(message, stack, errorJson)));
                Keep(subject.Path, new Dictionary<string, JsonElement>(), subject.ContinueAt);
                break;
            default:
                Leave(subject);
                Log(subject, LogEntryLevel.Error, $"Block '{display}' failed with error (FailWorkflow policy): {message}");
                events.Add(Finished(subject, WorkflowExecutionStepStatus.Failed, startedAt, inputs, null, new MachineNodeError(message, stack, errorJson)));
                FailEnclosing(subject, error);
                break;
        }
    }

    private void Leave(Subject subject)
    {
        if (subject.Region is not { } region)
            return;
        ClearBodyScope(subject.Path);
        PopThrough(region);
        Image = Image with { Pending = new RunImageNotPending() };
    }

    private void FailEnclosing(Subject subject, MachineLeafError error)
    {
        if (Image.Frames.OfType<RunImageRegionFrame>().LastOrDefault() is { } outer)
        {
            FailRegion(outer, MachineErrors.Wrapper(error.Message));
            return;
        }

        FailRun(FailureOf(subject.Path, subject.BlockTypeId, error), true);
    }

    private void Log(Subject subject, LogEntryLevel level, string message) =>
        events.Add(new NodeLogged(now, Attempt, subject.Path, subject.BlockTypeId, level, message, IterationIndex));

    private NodeFinished Finished(
        Subject subject, WorkflowExecutionStepStatus status, DateTimeOffset startedAt, IReadOnlyDictionary<string, object?>? inputs,
        IReadOnlyDictionary<string, JsonElement>? outputs, MachineNodeError? error) =>
        new(now, Attempt, subject.Path, subject.BlockTypeId, status, startedAt, now, Milliseconds(startedAt), inputs, outputs, error);

    private static MachineFailure FailureOf(MachineNodePath node, string blockTypeId, MachineLeafError error) =>
        new(error.Code, error.Category, error.Message, node.NodeId, blockTypeId, error.ExceptionType);

    private void Retry(MachineLeaf leaf, MachineLeafError error, MachineResilience resilience, int retried)
    {
        var notBefore = resilience.RetryNotBefore(now, retried);
        Log(leaf, LogEntryLevel.Warning,
            $"Retrying block '{DisplayName(leaf)}' (attempt {retried + 1}/{resilience.RetryCount}) due to: {error.Message}");
        SetState((StateOf(leaf.Node) ?? new RunImageLeafState(RunImageNodePath.Of(leaf.Node), 0, null, null, now)) with { RetryAttempt = retried + 1, NotBefore = notBefore, Deadline = null });
        Image = Image with { Pending = new RunImageNotPending() };
    }

    private void ContinueWithDefault(
        Subject subject, MachineLeafError original, NodeErrorConfig config, string message, string errorJson, string display,
        IReadOnlyDictionary<string, object?>? inputs, DateTimeOffset startedAt)
    {
        Leave(subject);
        Log(subject, LogEntryLevel.Warning, $"Block '{display}' failed with error (ContinueWithDefault policy): {message}. Using default output.");
        RunImageCanonicalValues canonical;
        try
        {
            string? unparsed = null;
            var defaults = subject.Compiled.BindDefaultOutputs() ?? WorkflowGraphExecutor.ReadDefaultOutputs(config.DefaultOutputJson, out unparsed);
            defaults = ValueGate.Outputs(subject.Compiled, defaults);
            if (unparsed is not null)
                Log(subject, LogEntryLevel.Warning, $"Failed to parse DefaultOutputJson: {unparsed}. Using empty outputs.");
            canonical = RunImageValues.Canonicalize(program, subject.Path, defaults);
        }
        catch (Exception ex) when (ex is WorkflowOutputTypeMismatchException or RunImageException)
        {
            var failure = ex is RunImageException image
                ? new MachineLeafError(image.Code, null, image.Message, ex.GetType().Name, null, false, false, true)
                : ErrorOf(ex);
            FailEnclosing(subject, failure);
            return;
        }

        events.Add(Finished(subject, WorkflowExecutionStepStatus.Succeeded, startedAt, inputs, canonical.Json, new MachineNodeError(null, null, errorJson)));
        Keep(subject.Path, canonical.Json, subject.ContinueAt);
    }

    private static MachineLeafError ErrorOf(Exception ex)
    {
        var code = WorkflowFailureCoding.Of(ex);
        return new MachineLeafError(code.Code, code.Category, ex.Message, ex.GetType().Name, null, false, false, true);
    }

    private void EmitError(
        Subject subject, MachineLeafError error, string message, string errorJson, string display,
        IReadOnlyDictionary<string, object?>? inputs, DateTimeOffset startedAt)
    {
        Leave(subject);
        Log(subject, LogEntryLevel.Warning, $"Block '{display}' failed with error (EmitError policy): {message}. Emitting error output.");
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("message", message);
            writer.WriteString("blockTypeId", subject.BlockTypeId);
            writer.WriteString("exceptionType", error.ExceptionType);
            writer.WriteString("nodeId", subject.Path.NodeId);
            writer.WriteString("timestampUtc", now);
            writer.WriteString("code", error.Code);
            if (error.Category is { } category)
                writer.WriteString("category", category);
            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        var canonical = RunImageValues.Canonicalize(program, subject.Path, new Dictionary<string, object?> { ["_error"] = document.RootElement.Clone() });
        events.Add(Finished(subject, WorkflowExecutionStepStatus.Succeeded, startedAt, inputs, canonical.Json, new MachineNodeError(null, null, errorJson)));
        Keep(subject.Path, canonical.Json, subject.ContinueAt);
    }

    public static IReadOnlyDictionary<string, object?> BuildOutputs(MachineProgram program, RunImage image, MachineEnd end)
    {
        var all = RunImageValues.ReadCanvas(image, program, null, null);
        if (program.ParameterNode is { } input)
            all[input.NodeId] = RunImageValues.ReadParameters(image, program);
        return WorkflowExecutionHelpers.BuildResultOutputs(all, end.OutputNodes);
    }

    private void Finish(MachineEnd end)
    {
        IReadOnlyDictionary<string, object?> outputs;
        try
        {
            outputs = BuildOutputs(program, Image, end);
        }
        catch (WorkflowNodeExecutionException ex)
        {
            var code = WorkflowFailureCoding.OfNode(ex);
            FailRun(new MachineFailure(code.Code, code.Category, ex.Message, ex.NodeId, ex.BlockTypeId, (ex.InnerException ?? ex).GetType().Name), true);
            return;
        }

        Image = Image with
        {
            Pending = new RunImageNotPending(),
            Skipped = [],
            LeafStates = [],
            Noted = [],
            Ending = new RunImageEnding(RunImageEndingKind.Completed),
        };
        events.Add(new RunFinished(now, Attempt, WorkflowExecutionStatus.Succeeded, null, null, outputs, false, null));
    }

    private void FailRun(MachineFailure failure, bool runRetry)
    {
        if (runRetry && WorkflowRunAttempt.AllowsAnotherAttempt(WorkflowAttemptOutcome.Failed, Attempt, Image.Run.MaxAttempts))
        {
            Restart(failure);
            return;
        }

        events.Add(new RunFinished(now, Attempt, WorkflowExecutionStatus.Failed, Cut(failure.Message, ErrorMessageLimit), failure, null, false, null));
        Terminal(RunImageEndingKind.Failed, new RunImageFailure(failure.Code, failure.Category, failure.Message, failure.NodeId, failure.BlockTypeId, failure.ExceptionType));
    }

    private void Restart(MachineFailure failure)
    {
        var policyOfRun = new WorkflowRetryPolicy
        {
            MaxAttempts = Image.Run.MaxAttempts,
            InitialDelayMs = Image.Run.InitialDelayMs,
            BackoffStrategy = Image.Run.Exponential ? "exponential" : "fixed",
        };
        var notBefore = now.AddMilliseconds(WorkflowRunAttempt.BackoffDelayMs(policyOfRun, Attempt + 1));
        var deadline = Image.Run.TimeoutSeconds is > 0 and var seconds ? notBefore + TimeSpan.FromSeconds(seconds) : (DateTimeOffset?)null;
        events.Add(new RunFinished(now, Attempt, WorkflowExecutionStatus.Failed, Cut(failure.Message, ErrorMessageLimit), failure, null, true, notBefore));
        ForgetInputs();
        Image = Image with
        {
            Ip = 0,
            Frames = [],
            LiveValues = [],
            Skipped = [],
            LeafStates = [],
            Noted = [],
            Pending = new RunImageNotPending(),
            Clock = Image.Clock with { Deadline = deadline, Attempt = Attempt + 1, AttemptNotBefore = notBefore },
        };
        events.Add(new RunStarted(now, Attempt, Image.ExecutionId, Image.WorkflowId, Image.RootVersionId, Image.Clock.StartedAt, deadline, notBefore));
        Settle();
    }

    private void TimedOut() => End(
        RunImageEndingKind.TimedOut, WorkflowExecutionStatus.TimedOut,
        WorkflowRunEnding.TimedOutMessage(Image.Run.TimeoutSeconds), null);

    private void End(RunImageEndingKind kind, WorkflowExecutionStatus status, string message, RunImageFailure? failure)
    {
        events.Add(new RunFinished(now, Attempt, status, message, null, null, false, null));
        Terminal(kind, failure);
    }

    private void Terminal(RunImageEndingKind kind, RunImageFailure? failure)
    {
        ForgetInputs();
        Image = Image with
        {
            LiveValues = [],
            Skipped = [],
            LeafStates = [],
            Frames = [],
            Handlers = [],
            Noted = [],
            Pending = new RunImageNotPending(),
            Ending = new RunImageEnding(kind, failure),
        };
    }

    private static string Cut(string value, int max) => value.Length > max ? value[..max] : value;
}
