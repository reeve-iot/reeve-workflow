using System.Text.Json;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine;

internal sealed class MachineTransition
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
            if (program.Instructions[index] is not (MachineLeaf or MachineEnd))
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

        switch (input)
        {
            case Cancel:
                End(RunImageEndingKind.Cancelled, WorkflowExecutionStatus.Cancelled, "Workflow execution was cancelled.", null);
                return;
            case RunDeadlineReached:
                if (Image.Clock.Deadline is not { } deadline || now < deadline)
                    throw new MachineStepException(MachineRules.DeadlineNotDue, $"The run's deadline has not come at {now:O}. Apply it when it does.");
                TimedOut();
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

    private MachineLeaf CurrentLeaf()
    {
        if (Image.Ip < 0 || Image.Ip >= program.Instructions.Count)
            throw new RunImageException(RunImageRules.IpOutsideProgram, $"The run image is at instruction {Image.Ip}, and the program has {program.Instructions.Count}. Discard the image and start the run again.");
        return program.Instructions[Image.Ip] switch
        {
            MachineLeaf leaf when Image.Skipped.Any(skipped => skipped.ToMachine() == leaf.Node) => throw NotSettled(leaf.Node),
            MachineLeaf leaf => leaf,
            MachineEnd => throw NotSettled(null),
            var other => throw new MachineStepException(MachineRules.InstructionNotExecutable,
                $"The machine does not execute instruction {Image.Ip}, a {other.GetType().Name}, yet. Run this workflow with the 1.x executor."),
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

    private void Log(MachineLeaf leaf, LogEntryLevel level, string message) =>
        events.Add(new NodeLogged(now, Attempt, leaf.Node, leaf.BlockTypeId, level, message));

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
                if (state is null && resilience.RetryCountIgnored is { } ignored)
                {
                    Log(leaf, LogEntryLevel.Warning,
                        $"Retry count {ignored} is not used: block '{leaf.BlockTypeId}' does not declare itself idempotent and this node does not set 'retryEnabled'. Set it to ask for those retries.");
                }

                state = (state ?? new RunImageLeafState(path, 0, null, null, now)) with { NotBefore = null };
                break;
            case RunImageStarted started:
                if (started.Node.ToMachine() != leaf.Node)
                    throw new MachineStepException(MachineRules.ImagePendingMismatch, $"The run image says '{started.Node.ToMachine()}' is running, and the instruction pointer is at '{leaf.Node}'.");
                if (!policy.IsIdempotent(leaf.BlockTypeId))
                    throw new MachineStepException(MachineRules.RecoveryNotIdempotent,
                        $"The leaf '{leaf.Node}' was started before its run was resumed, and block '{leaf.BlockTypeId}' is not idempotent, so it cannot run again. End the run.");
                recovered = true;
                state = (state ?? new RunImageLeafState(path, 0, null, null, now)) with { NotBefore = null, StartedAt = now };
                break;
            default:
                throw NotExpected(new LeafStarted(node));
        }

        SetState(state with { Deadline = now + resilience.Timeout });
        Image = Image with { Pending = new RunImageStarted(path, now) };
        events.Add(new NodeStarted(now, Attempt, leaf.Node, leaf.BlockTypeId, DisplayName(leaf), state.RetryAttempt, recovered));
    }

    private DateTimeOffset StartedAtOf(MachineLeaf leaf) =>
        StateOf(leaf.Node)?.StartedAt ?? (Image.Pending as RunImageStarted)?.At ?? now;

    private void Complete(MachineLeaf leaf, RunImageCanonicalValues outputs, IReadOnlyDictionary<string, object?>? inputs)
    {
        var startedAt = StartedAtOf(leaf);
        events.Add(new NodeFinished(now, Attempt, leaf.Node, leaf.BlockTypeId, WorkflowExecutionStepStatus.Succeeded, startedAt, now,
            Milliseconds(startedAt), inputs, outputs.Json, null));
        Keep(leaf, outputs.Json);
    }

    private long Milliseconds(DateTimeOffset startedAt) => (long)(now - startedAt).TotalMilliseconds;

    private void Keep(MachineLeaf leaf, IReadOnlyDictionary<string, JsonElement> outputs)
    {
        Image = Image with
        {
            LiveValues =
            [
                .. Image.LiveValues.Where(value => value.Node.ToMachine() != leaf.Node),
                .. outputs.Select(entry => RunImageLiveValue.Of(leaf.Node, entry.Key, entry.Value)),
            ],
            LeafStates = [.. Image.LeafStates.Where(state => state.Node.ToMachine() != leaf.Node)],
            Pending = new RunImageNotPending(),
            Ip = Image.Ip + 1,
        };
        Settle();
    }

    private void TimeOut(MachineLeaf leaf, IReadOnlyDictionary<string, object?>? inputs)
    {
        if (!DeadlineReached && StateOf(leaf.Node)?.Deadline is { } deadline && now < deadline)
            throw new MachineStepException(MachineRules.TimeoutNotDue, $"The leaf '{leaf.Node}' has until {deadline:O}. Apply its timeout then.");
        var resilience = MachineResilience.Of(leaf, policy);
        Fail(leaf, new MachineLeafError(
            WorkflowErrorCodes.BlockFailed, null,
            $"The operation didn't complete within the allowed timeout of '{resilience.Timeout}'.", "TimeoutRejectedException", null, true, false, true), inputs);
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
            FailRun(FailureOf(leaf, error), error.RunRetryable);
            return;
        }

        var resilience = MachineResilience.Of(leaf, policy);
        var retried = StateOf(leaf.Node)?.RetryAttempt ?? 0;
        if (error.Retryable && retried < resilience.EffectiveRetries)
        {
            Retry(leaf, error, resilience, retried);
            return;
        }

        var config = leaf.Compiled.ErrorPolicy;
        var message = Cut(error.Message, ErrorMessageLimit);
        var stack = error.StackTrace is { Length: > StackTraceLimit } ? error.StackTrace[..StackTraceLimit] : error.StackTrace;
        var errorJson = JsonSerializer.Serialize(
            new WorkflowNodeErrorNote(error.ExceptionType, message, leaf.BlockTypeId, leaf.Node.NodeId,
                config.Policy != NodeErrorPolicy.FailWorkflow ? "errorPolicy" : null, config.Policy.ToString(), now),
            CoreJson.Info<WorkflowNodeErrorNote>());
        var display = DisplayName(leaf);
        var startedAt = StartedAtOf(leaf);
        switch (config.Policy)
        {
            case NodeErrorPolicy.ContinueWithDefault:
                ContinueWithDefault(leaf, config, error, message, errorJson, display, inputs, startedAt);
                break;
            case NodeErrorPolicy.EmitError:
                EmitError(leaf, error, message, errorJson, display, inputs, startedAt);
                break;
            case NodeErrorPolicy.Skip:
                Log(leaf, LogEntryLevel.Warning, $"Block '{display}' failed with error (Skip policy): {message}. Skipping node and downstream nodes.");
                Image = Image with
                {
                    Skipped = [.. Image.Skipped.Select(skipped => skipped.ToMachine()).Union(program.DownstreamOf(leaf.Node)).Order().Select(RunImageNodePath.Of)],
                };
                events.Add(Finished(leaf, WorkflowExecutionStepStatus.Skipped, startedAt, inputs, null, new MachineNodeError(message, stack, errorJson)));
                Keep(leaf, new Dictionary<string, JsonElement>());
                break;
            default:
                Log(leaf, LogEntryLevel.Error, $"Block '{display}' failed with error (FailWorkflow policy): {message}");
                events.Add(Finished(leaf, WorkflowExecutionStepStatus.Failed, startedAt, inputs, null, new MachineNodeError(message, stack, errorJson)));
                FailRun(FailureOf(leaf, error), true);
                break;
        }
    }

    private NodeFinished Finished(
        MachineLeaf leaf, WorkflowExecutionStepStatus status, DateTimeOffset startedAt, IReadOnlyDictionary<string, object?>? inputs,
        IReadOnlyDictionary<string, JsonElement>? outputs, MachineNodeError? error) =>
        new(now, Attempt, leaf.Node, leaf.BlockTypeId, status, startedAt, now, Milliseconds(startedAt), inputs, outputs, error);

    private static MachineFailure FailureOf(MachineLeaf leaf, MachineLeafError error) =>
        new(error.Code, error.Category, error.Message, leaf.Node.NodeId, leaf.BlockTypeId, error.ExceptionType);

    private void Retry(MachineLeaf leaf, MachineLeafError error, MachineResilience resilience, int retried)
    {
        var notBefore = resilience.RetryNotBefore(now, retried);
        Log(leaf, LogEntryLevel.Warning,
            $"Retrying block '{DisplayName(leaf)}' (attempt {retried + 1}/{resilience.RetryCount}) due to: {error.Message}");
        SetState((StateOf(leaf.Node) ?? new RunImageLeafState(RunImageNodePath.Of(leaf.Node), 0, null, null, now)) with { RetryAttempt = retried + 1, NotBefore = notBefore, Deadline = null });
        Image = Image with { Pending = new RunImageNotPending() };
    }

    private void ContinueWithDefault(
        MachineLeaf leaf, NodeErrorConfig config, MachineLeafError error, string message, string errorJson, string display,
        IReadOnlyDictionary<string, object?>? inputs, DateTimeOffset startedAt)
    {
        Log(leaf, LogEntryLevel.Warning, $"Block '{display}' failed with error (ContinueWithDefault policy): {message}. Using default output.");
        RunImageCanonicalValues canonical;
        try
        {
            string? unparsed = null;
            var defaults = leaf.Compiled.BindDefaultOutputs() ?? WorkflowGraphExecutor.ReadDefaultOutputs(config.DefaultOutputJson, out unparsed);
            defaults = ValueGate.Outputs(leaf.Compiled, defaults);
            if (unparsed is not null)
                Log(leaf, LogEntryLevel.Warning, $"Failed to parse DefaultOutputJson: {unparsed}. Using empty outputs.");
            canonical = RunImageValues.Canonicalize(program, leaf.Node, defaults);
        }
        catch (Exception ex) when (ex is WorkflowOutputTypeMismatchException or RunImageException)
        {
            var failure = ex is RunImageException image
                ? new MachineFailure(image.Code, null, image.Message, leaf.Node.NodeId, leaf.BlockTypeId, ex.GetType().Name)
                : FailureOf(leaf, ErrorOf(ex));
            FailRun(failure, true);
            return;
        }

        events.Add(Finished(leaf, WorkflowExecutionStepStatus.Succeeded, startedAt, inputs, canonical.Json, new MachineNodeError(null, null, errorJson)));
        Keep(leaf, canonical.Json);
    }

    private static MachineLeafError ErrorOf(Exception ex)
    {
        var code = WorkflowFailureCoding.Of(ex);
        return new MachineLeafError(code.Code, code.Category, ex.Message, ex.GetType().Name, null, false, false, true);
    }

    private void EmitError(
        MachineLeaf leaf, MachineLeafError error, string message, string errorJson, string display,
        IReadOnlyDictionary<string, object?>? inputs, DateTimeOffset startedAt)
    {
        Log(leaf, LogEntryLevel.Warning, $"Block '{display}' failed with error (EmitError policy): {message}. Emitting error output.");
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("message", message);
            writer.WriteString("blockTypeId", leaf.BlockTypeId);
            writer.WriteString("exceptionType", error.ExceptionType);
            writer.WriteString("nodeId", leaf.Node.NodeId);
            writer.WriteString("timestampUtc", now);
            writer.WriteString("code", error.Code);
            if (error.Category is { } category)
                writer.WriteString("category", category);
            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        var canonical = RunImageValues.Canonicalize(program, leaf.Node, new Dictionary<string, object?> { ["_error"] = document.RootElement.Clone() });
        events.Add(Finished(leaf, WorkflowExecutionStepStatus.Succeeded, startedAt, inputs, canonical.Json, new MachineNodeError(null, null, errorJson)));
        Keep(leaf, canonical.Json);
    }

    public void Settle()
    {
        while (true)
        {
            if (Image.Ip < 0 || Image.Ip >= program.Instructions.Count)
                throw new RunImageException(RunImageRules.IpOutsideProgram, $"The run image is at instruction {Image.Ip}, and the program has {program.Instructions.Count}. Discard the image and start the run again.");
            switch (program.Instructions[Image.Ip])
            {
                case MachineLeaf leaf when Image.Skipped.Any(skipped => skipped.ToMachine() == leaf.Node):
                    Log(leaf, LogEntryLevel.Warning, "Node skipped due to upstream error policy.");
                    Image = Image with { Ip = Image.Ip + 1 };
                    continue;
                case MachineLeaf:
                    Image = RunImageValues.Trim(Image, program);
                    return;
                case MachineEnd end:
                    Image = RunImageValues.Trim(Image, program);
                    Finish(end);
                    return;
                case var other:
                    throw new MachineStepException(MachineRules.InstructionNotExecutable,
                        $"The machine does not execute instruction {Image.Ip}, a {other.GetType().Name}, yet. Run this workflow with the 1.x executor.");
            }
        }
    }

    public static IReadOnlyDictionary<string, object?> BuildOutputs(MachineProgram program, RunImage image, MachineEnd end)
    {
        var all = new Dictionary<string, IReadOnlyDictionary<string, object?>>(StringComparer.Ordinal);
        foreach (var group in RunImageValues.ReadLiveValues(image, program).GroupBy(entry => entry.Key.Node.NodeId))
            all[group.Key] = group.ToDictionary(entry => entry.Key.Output!, entry => entry.Value, StringComparer.Ordinal);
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
        Image = Image with
        {
            Ip = 0,
            LiveValues = [],
            Skipped = [],
            LeafStates = [],
            Pending = new RunImageNotPending(),
            Clock = Image.Clock with { Deadline = deadline, Attempt = Attempt + 1, AttemptNotBefore = notBefore },
        };
        events.Add(new RunStarted(now, Attempt, Image.ExecutionId, Image.WorkflowId, Image.RootVersionId, Image.Clock.StartedAt, deadline, notBefore));
        Settle();
    }

    private void TimedOut() => End(
        RunImageEndingKind.TimedOut, WorkflowExecutionStatus.TimedOut,
        $"Workflow execution timed out after {Image.Run.TimeoutSeconds} seconds.", null);

    private void End(RunImageEndingKind kind, WorkflowExecutionStatus status, string message, RunImageFailure? failure)
    {
        events.Add(new RunFinished(now, Attempt, status, message, null, null, false, null));
        Terminal(kind, failure);
    }

    private void Terminal(RunImageEndingKind kind, RunImageFailure? failure) =>
        Image = Image with
        {
            LiveValues = [],
            Skipped = [],
            LeafStates = [],
            Frames = [],
            Handlers = [],
            Pending = new RunImageNotPending(),
            Ending = new RunImageEnding(kind, failure),
        };

    private static string Cut(string value, int max) => value.Length > max ? value[..max] : value;
}
