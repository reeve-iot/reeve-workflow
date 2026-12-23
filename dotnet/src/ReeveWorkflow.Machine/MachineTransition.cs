using System.Text.Json;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine;

internal sealed partial class MachineTransition
{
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
        var admitted = MachineTriggerAdmission.Admit(program, policy, start, now);
        foreach (var leaf in program.Instructions.OfType<MachineLeaf>())
            MachineResilience.Refuse(leaf, policy, now);

        var parameters = RunImageValues.CanonicalizeParameters(program, admitted.Parameters);
        var (trigger, _) = RunImageValues.CanonicalizeTrigger(start.TriggerId, admitted.Envelope);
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
            StartChain = [.. start.StartChain],
            Clock = new RunImageClock(now, timeout is { } seconds ? now + TimeSpan.FromSeconds(seconds) : null, 1, 1),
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
                retry?.BackoffStrategy is "exponential" or "Exponential" ? RunImageBackoff.Exponential : RunImageBackoff.Fixed),
        };
        var transition = new MachineTransition(program, policy, image, now);
        transition.events.Add(new RunStarted(now, 1, start.ExecutionId, root.WorkflowId, root.VersionId, start.TriggerId, [.. image.StartChain], now, image.Clock.Deadline, null));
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

        inputsCache.Clear();
        planCache.Clear();
        CheckFrames();
        switch (input)
        {
            case Cancel when Image.Pending is RunImageRestarting restarting:
                CancelBeforeTheNextAttempt(restarting);
                return;
            case Cancel:
                End(RunImageEndingKind.Cancelled, WorkflowExecutionStatus.Cancelled, WorkflowRunEndingMessages.Cancelled, null);
                return;
            case RunDeadlineReached:
                if (RunImageWaitRules.HoldsDeadlines(Image.Pending) || Image.Clock.Deadline is not { } deadline || now < deadline)
                    throw new MachineStepException(MachineRules.DeadlineNotDue, $"The run's deadline has not come at {now:O}, or the run waits at a leaf that parked it or for its next attempt, when no deadline is enforced. Apply it when it is due.");
                TimedOut();
                return;
            case RegionDeadlineReached reached:
                if (RunImageWaitRules.HoldsDeadlines(Image.Pending))
                    throw new MachineStepException(MachineRules.RegionDeadlineNotDue, $"The run waits at a leaf that parked it or for its next attempt, and no region deadline is enforced while it does. Apply the wake or begin the attempt first.");
                RegionDeadline(reached.Node);
                return;
            case RegionRestarted restarted:
                RegionRestart(restarted.Node);
                return;
            case RunRestarted:
                BeginAttempt(input);
                return;
        }

        if (Image.Pending is RunImageRestarting)
            throw NotExpected(input);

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
                if (Image.Pending is RunImageWaiting)
                    throw new MachineStepException(MachineRules.InputNotExpected,
                        $"The leaf '{leaf.Node}' waits, and a wait is answered by WakeFailed, which says when the call that built the failure began. Apply a WakeFailed.");
                RequireStarted(leaf);
                Fail(leaf, failed.Error, failed.ObservedInputs);
                break;
            case WakeFailed wakeFailed:
                if (Image.Pending is not RunImageWaiting failedWait)
                    throw NotExpected(wakeFailed);
                FaultWake(leaf, failedWait, wakeFailed);
                break;
            case LeafTimedOut:
                RequireStarted(leaf);
                TimeOut(leaf, ((LeafTimedOut)input).ObservedInputs);
                break;
            case LeafWaits waits:
                RequireStarted(leaf);
                EnterWait(leaf, waits);
                break;
            case Woken woken:
                Wake(leaf, woken);
                break;
            case WaitTimedOut timedOut:
                WaitTimeOut(leaf, timedOut);
                break;
            case WaitRechecked rechecked:
                WaitRecheck(rechecked);
                break;
            default:
                throw NotExpected(input);
        }
    }

    private void CheckFrames() => CheckFrames(program, policy, Image);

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

    internal static void CheckFrames(MachineProgram program, MachineBlockPolicy policy, RunImage image)
    {
        CheckFramesOnly(program, image);
        CheckHandlers(program, image);
        CheckWaiting(program, policy, image);
    }

    private static void CheckWaiting(MachineProgram program, MachineBlockPolicy policy, RunImage image)
    {
        if (image.Pending is RunImageWaiting waiting
            && (program.Instructions[image.Ip] is not MachineLeaf { Evaluates: false } leaf || leaf.Node != waiting.Node.ToMachine()))
            throw new MachineStepException(MachineRules.ImagePendingMismatch, $"The run image says it waits at '{waiting.Node.ToMachine()}', and the instruction pointer is not at that leaf.");
        if (image.Pending is RunImageRestarting && (image.Ip != (image.Restart?.Ip ?? 0) || image.LeafStates.Count > 0))
            throw new MachineStepException(MachineRules.ImagePendingMismatch,
                "The run image waits for its next attempt, and it holds a position or leaf state the attempt does not begin with.");
        if (image.Restart is { } restart)
        {
            var point = image with { Ip = restart.Ip, Frames = restart.Frames, Handlers = restart.Handlers, LiveValues = restart.LiveValues, Skipped = restart.Skipped, Pending = new RunImageNotPending(), Restart = null };
            CheckFramesOnly(program, point, attemptBeginsHere: true);
            CheckHandlers(program, point);
            RunImageValues.Verify(point, program);
            RunImageValues.CheckKnown(point, program);
            if (restart.Fault is { } fault)
            {
                if (program.Instructions[restart.Ip] is not MachineLeaf { Evaluates: false } faulted
                    || policy.Blocks.GetValueOrDefault(faulted.BlockTypeId) is not { WaitsByContract: true })
                    throw new MachineStepException(MachineRules.RestartFaultInvalid, $"The restart point holds a fault, and its instruction pointer {restart.Ip} is not at a leaf whose block waits by contract.");
            }
        }
    }

    private static void CheckFramesOnly(MachineProgram program, RunImage image, bool attemptBeginsHere = false)
    {
        if (image.Ip < 0 || image.Ip >= program.Instructions.Count)
            throw new RunImageException(RunImageRules.IpOutsideProgram, $"The run image is at instruction {image.Ip}, and the program has {program.Instructions.Count}. Discard the image and start the run again.");
        var actual = image.Frames;
        var segments = new List<(int At, List<RunImageFrame> Frames)>();
        var current = new List<RunImageFrame>();
        var calls = new List<RunImageCallFrame>();
        foreach (var frame in actual)
        {
            if (frame is RunImageCallFrame call)
            {
                if (call.Return < 1 || call.Return >= program.Instructions.Count || program.Instructions[call.Return - 1] is not MachineCall site
                    || site.Node != call.Node.ToMachine() || site.Target.WorkflowId != call.Callee || program.Instructions[call.Return] is not MachineRegionExit)
                    throw FramesRefused($"The call frame of '{call.Node.ToMachine()}' does not return to the call it names.");
                if (calls.Any(other => other.Callee == call.Callee))
                    throw FramesRefused($"The call frames hold workflow {call.Callee} twice, which a run never calls from itself.");
                segments.Add((call.Return - 1, current));
                calls.Add(call);
                current = [];
            }
            else
            {
                current.Add(frame);
            }
        }

        if (calls.Count > WorkflowRunAdmission.MaxWorkflowCallDepth)
            throw FramesRefused($"The call frames are {calls.Count} deep, and a run calls at most {WorkflowRunAdmission.MaxWorkflowCallDepth} levels.");
        segments.Add((image.Ip, current));
        for (var segment = 0; segment < segments.Count; segment++)
        {
            var (at, frames) = segments[segment];
            var owner = segment == 0 ? (Guid?)null : calls[segment - 1].Callee;
            if (program.WorkflowAt(at) != owner)
                throw FramesRefused($"Instruction {at} does not belong to the workflow the call frames say the run is in.");
            var expected = program.FramesAt(at);
            if (expected.Count != frames.Count
                || expected.Where((frame, index) => frames[index].Node.ToMachine() != frame.Path || (frames[index] is RunImageLoopFrame) != frame.Loop).Any())
                throw FramesRefused($"The frames of the run image are not the containers around instruction {at}.");
        }

        for (var index = 0; index < actual.Count; index++)
        {
            switch (actual[index])
            {
                case RunImageRegionFrame { NotBefore: not null } when index != actual.Count - 1 || program.Instructions[image.Ip] is not MachineRegionEnter:
                    throw FramesRefused("A region frame waits out a retry backoff away from its entry.");
                case RunImageRegionFrame { NotBefore: null } when index == actual.Count - 1 && program.Instructions[image.Ip] is MachineRegionEnter && image.Pending is RunImageNotPending && !attemptBeginsHere:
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
        : image.Pending switch { RunImageStarted => "running a leaf", RunImageWaiting => "waiting", RunImageRestarting => "waiting for its next attempt", _ => "between leaves" };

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
        events.Add(new NodeLogged(now, Attempt, Dyn(leaf.Node), leaf.BlockTypeId, level, WorkflowLogEntryRules.Cut(message), IterationIndex, CallStackJson()));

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
                if (state?.NotBefore is { } notBefore && now < notBefore)
                    throw new MachineStepException(MachineRules.LeafNotDue, $"The leaf '{leaf.Node}' may not start before its retry backoff is over. Ask Decide when.");
                NoteRetryCountIgnored(leaf);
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
        events.Add(new NodeStarted(now, Attempt, Dyn(leaf.Node), leaf.BlockTypeId, DisplayName(leaf), state.RetryAttempt, recovered) { CallStackJson = CallStackJson() });
    }

    private void NoteRetryCountIgnored(MachineLeaf leaf)
    {
        if (MachineResilience.Of(leaf, policy).RetryCountIgnored is not { } ignored)
            return;
        var unused = WorkflowWalkTexts.RetryCountIgnored(leaf.BlockTypeId, ignored);
        var note = new RunImageNote(leaf.Canvas.Callee?.WorkflowId, leaf.Node.NodeId, RunImageNoteRule.RetryCountIgnored, leaf.BlockTypeId, ignored);
        if (Image.Noted.Contains(note))
            return;
        Log(leaf, LogEntryLevel.Warning, unused);
        Image = Image with { Noted = [.. Image.Noted, note] };
    }

    private DateTimeOffset StartedAtOf(MachineLeaf leaf) =>
        StateOf(leaf.Node)?.StartedAt ?? (Image.Pending as RunImageStarted)?.At ?? now;

    private bool RestartsAtWake(RunImageWaiting waiting) =>
        RunImageWaitRules.IsParked(waiting) && Image.Run.MaxAttempts > 1;

    private void TakeRestartPoint(RunImageRestartFault? fault = null)
    {
        Image = Image with
        {
            Restart = new RunImageRestartPoint(Image.Ip, Image.Frames, Image.Handlers, RunImageValues.Trim(Image, program).LiveValues, Image.Skipped, fault),
            Clock = Image.Clock with { SegmentFirstAttempt = Attempt },
        };
    }

    private void Complete(MachineLeaf leaf, IReadOnlyDictionary<string, JsonElement> outputs, IReadOnlyDictionary<string, JsonElement>? inputs, bool restartHere = false)
    {
        if (leaf.Evaluates)
        {
            Write(leaf.Node.InputsOf(), outputs);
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
        events.Add(new NodeFinished(now, Attempt, Dyn(leaf.Node), leaf.BlockTypeId, WorkflowExecutionStepStatus.Succeeded, startedAt, now,
            Milliseconds(startedAt), inputs, outputs, null) { CallStackJson = CallStackJson() });
        Keep(leaf.Node, outputs, leaf.ContinueAt, restartHere);
    }

    private long Milliseconds(DateTimeOffset startedAt) => (long)(now - startedAt).TotalMilliseconds;

    private void Write(MachineNodePath path, IReadOnlyDictionary<string, JsonElement> values)
    {
        Image = Image with
        {
            LiveValues =
            [
                .. Image.LiveValues.Where(value => value.Node.ToMachine() != path),
                .. values.Select(entry => RunImageLiveValue.Of(path, entry.Key, entry.Value)),
            ],
        };
    }

    private void Keep(MachineNodePath path, IReadOnlyDictionary<string, JsonElement> outputs, int? continueAt, bool restartHere = false)
    {
        Write(path, outputs);
        Image = Image with
        {
            LeafStates = [.. Image.LeafStates.Where(state => state.Node.ToMachine() != path)],
            Pending = new RunImageNotPending(),
            Ip = continueAt ?? Image.Ip + 1,
        };
        if (restartHere)
            TakeRestartPoint();
        Settle();
    }

    private void TimeOut(MachineLeaf leaf, IReadOnlyDictionary<string, JsonElement>? inputs)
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

    private sealed record Subject(
        MachineNodePath Path, CompiledNode Compiled, string BlockTypeId, string DisplayName, int? ContinueAt, IReadOnlyList<MachineNodePath> Downstream,
        RunImageRegionFrame? Region);

    private Subject SubjectOf(MachineLeaf leaf, RunImageRegionFrame? region = null) =>
        new(leaf.Node, leaf.Compiled, leaf.BlockTypeId, DisplayName(leaf), leaf.ContinueAt, leaf.Downstream, region);

    private void Fail(MachineLeaf leaf, MachineLeafError error, IReadOnlyDictionary<string, JsonElement>? inputs)
    {
        if (DeadlineReached)
        {
            TimedOut();
            return;
        }

        if (error.EscapesPolicy)
        {
            if (IsRethrow(error))
                error = WithCurrentCause(error);
            if (error.ExceptionType == nameof(InvalidBlockTypeException))
                Log(leaf, LogEntryLevel.Error, WorkflowWalkTexts.BlockNotFound(leaf.BlockTypeId));
            Escape(leaf.Node.NodeId, leaf.BlockTypeId, error);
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

    private void ApplyPolicy(Subject subject, MachineLeafError error, IReadOnlyDictionary<string, JsonElement>? inputs, DateTimeOffset startedAt)
    {
        var config = subject.Compiled.ErrorPolicy;
        var message = WorkflowNodeFailureRules.CutMessage(error.Message);
        var stack = WorkflowNodeFailureRules.CutStackTrace(error.StackTrace);
        var errorJson = JsonSerializer.Serialize(
            WorkflowNodeFailureRules.ErrorNote(error.ExceptionType, message, subject.BlockTypeId, subject.Path.NodeId, config.Policy, Image.Handlers.Count > HandlerBase(), now),
            MachineNoteJsonContext.Default.WorkflowNodeErrorNote);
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
                Log(subject, LogEntryLevel.Warning, WorkflowNodeFailureRules.SkipLog(display, message));
                Image = Image with
                {
                    Skipped = [.. Image.Skipped.Select(skipped => skipped.ToMachine()).Union(subject.Downstream).Order().Select(RunImageNodePath.Of)],
                };
                events.Add(Finished(subject, WorkflowExecutionStepStatus.Skipped, startedAt, inputs, null, new MachineNodeError(message, stack, errorJson)));
                Keep(subject.Path, new Dictionary<string, JsonElement>(), subject.ContinueAt);
                break;
            default:
                Leave(subject);
                Log(subject, LogEntryLevel.Error, WorkflowNodeFailureRules.FailWorkflowLog(display, message));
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
        if (NearestHandler() is { } handler)
        {
            Capture(handler, new RunImageCaughtError(error.Code, error.Category, error.Message, error.ExceptionType, subject.Path.NodeId, subject.BlockTypeId), null);
            return;
        }

        if (Image.Frames.OfType<RunImageRegionFrame>().LastOrDefault() is { } outer)
        {
            FailRegion(outer, MachineErrors.Wrapper(error));
            return;
        }

        FailRun(FailureOf(subject.Path, subject.BlockTypeId, error), true);
    }

    private void Log(Subject subject, LogEntryLevel level, string message) =>
        events.Add(new NodeLogged(now, Attempt, Dyn(subject.Path), subject.BlockTypeId, level, WorkflowLogEntryRules.Cut(message), IterationIndex, CallStackJson()));

    private NodeFinished Finished(
        Subject subject, WorkflowExecutionStepStatus status, DateTimeOffset startedAt, IReadOnlyDictionary<string, JsonElement>? inputs,
        IReadOnlyDictionary<string, JsonElement>? outputs, MachineNodeError? error) =>
        new(now, Attempt, Dyn(subject.Path), subject.BlockTypeId, status, startedAt, now, Milliseconds(startedAt), inputs, outputs, error)
        {
            CallStackJson = CallStackJson(),
        };

    private static MachineFailure FailureOf(MachineNodePath node, string blockTypeId, MachineLeafError error) =>
        new(error.Code, error.Category, error.Message, node.NodeId, blockTypeId, error.ExceptionType);

    private void Retry(MachineLeaf leaf, MachineLeafError error, MachineResilience resilience, int retried)
    {
        var notBefore = resilience.RetryNotBefore(now, retried);
        Log(leaf, LogEntryLevel.Warning, WorkflowWalkTexts.Retrying(DisplayName(leaf), retried + 1, resilience.RetryCount, error.Message));
        SetState((StateOf(leaf.Node) ?? new RunImageLeafState(RunImageNodePath.Of(leaf.Node), 0, null, null, now)) with { RetryAttempt = retried + 1, NotBefore = notBefore, Deadline = null });
        Image = Image with { Pending = new RunImageNotPending() };
    }

    private void ContinueWithDefault(
        Subject subject, MachineLeafError original, NodeErrorConfig config, string message, string errorJson, string display,
        IReadOnlyDictionary<string, JsonElement>? inputs, DateTimeOffset startedAt)
    {
        Leave(subject);
        Log(subject, LogEntryLevel.Warning, WorkflowNodeFailureRules.ContinueWithDefaultLog(display, message));
        RunImageCanonicalValues canonical;
        try
        {
            string? unparsed = null;
            var defaults = subject.Compiled.BindDefaultOutputs() ?? DefaultOutputsJson.Read(config.DefaultOutputJson, out unparsed);
            defaults = ValueGate.Outputs(subject.Compiled, defaults);
            if (unparsed is not null)
                Log(subject, LogEntryLevel.Warning, WorkflowNodeFailureRules.DefaultOutputUnparsedLog(unparsed));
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
        IReadOnlyDictionary<string, JsonElement>? inputs, DateTimeOffset startedAt)
    {
        Leave(subject);
        Log(subject, LogEntryLevel.Warning, WorkflowNodeFailureRules.EmitErrorLog(display, message));
        var canonical = RunImageValues.Canonicalize(program, subject.Path, new Dictionary<string, object?>
        {
            ["_error"] = WorkflowNodeFailureRules.ErrorObject(
                message, subject.BlockTypeId, error.ExceptionType, subject.Path.NodeId, now, error.Code, error.Category),
        });
        events.Add(Finished(subject, WorkflowExecutionStepStatus.Succeeded, startedAt, inputs, canonical.Json, new MachineNodeError(null, null, errorJson)));
        Keep(subject.Path, canonical.Json, subject.ContinueAt);
    }

    public static IReadOnlyDictionary<string, JsonElement> BuildOutputs(MachineProgram program, RunImage image, MachineEnd end)
    {
        var all = RunImageValues.ReadCanvas(image, program, null, null);
        if (program.ParameterNode is { } input)
            all[input.NodeId] = RunImageValues.ReadParameters(image, program);
        return RunImageValues.WriteRunOutputs(MachineRunValues.BuildResultOutputs(all, end.OutputNodes), end.OutputTypes);
    }

    private void Finish(MachineEnd end)
    {
        IReadOnlyDictionary<string, JsonElement> outputs;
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
            Restart = null,
            Ending = new RunImageEnding(RunImageEndingKind.Completed),
        };
        events.Add(new RunFinished(now, Attempt, WorkflowExecutionStatus.Succeeded, null, null, outputs, false, null));
    }

    private void FailRun(MachineFailure failure, bool runRetry)
    {
        if (runRetry && WorkflowRunAttempt.AllowsAnotherAttempt(WorkflowAttemptOutcome.Failed, Attempt - Image.Clock.SegmentFirstAttempt + 1, Image.Run.MaxAttempts))
        {
            Restart(failure);
            return;
        }

        events.Add(new RunFinished(now, Attempt, WorkflowExecutionStatus.Failed, WorkflowNodeFailureRules.CutMessage(failure.Message), failure, null, false, null));
        Terminal(RunImageEndingKind.Failed, FailureOf(failure));
    }

    private void Restart(MachineFailure failure)
    {
        var policyOfRun = new WorkflowRetryPolicy
        {
            MaxAttempts = Image.Run.MaxAttempts,
            InitialDelayMs = Image.Run.InitialDelayMs,
            BackoffStrategy = Image.Run.Backoff switch
            {
                RunImageBackoff.Exponential => "exponential",
                RunImageBackoff.Fixed => "fixed",
                var other => throw new InvalidOperationException($"The run image names the backoff '{other}', which this library does not know."),
            },
        };
        var notBefore = now.AddMilliseconds(WorkflowRunAttempt.BackoffDelayMs(policyOfRun, Attempt - Image.Clock.SegmentFirstAttempt + 2));
        events.Add(new RunFinished(now, Attempt, WorkflowExecutionStatus.Failed, WorkflowNodeFailureRules.CutMessage(failure.Message), failure, null, true, notBefore));
        var from = Image.Restart;
        Image = Image with
        {
            Ip = from?.Ip ?? 0,
            Frames = from?.Frames ?? [],
            Handlers = from?.Handlers ?? [],
            LiveValues = from?.LiveValues ?? [],
            Skipped = from?.Skipped ?? [],
            LeafStates = [],
            Noted = [],
            Pending = new RunImageRestarting(FailureOf(failure), notBefore),
            Clock = Image.Clock with { Deadline = null },
        };
    }

    private static RunImageFailure FailureOf(MachineFailure failure) =>
        new(failure.Code, failure.Category, failure.Message, failure.NodeId, failure.BlockTypeId, failure.ExceptionType);

    private void OpenAttempt(RunImageRestarting restarting, DateTimeOffset? deadline)
    {
        Image = Image with
        {
            Pending = new RunImageNotPending(),
            Frames = MachineWaitDeadlines.RebaseFrames(program, policy, Image.Frames, now),
            Clock = Image.Clock with { Deadline = deadline, Attempt = Attempt + 1 },
        };
        events.Add(new RunStarted(now, Attempt, Image.ExecutionId, Image.WorkflowId, Image.RootVersionId, RunImageValues.TriggerIdOf(Image), [.. Image.StartChain], Image.Clock.StartedAt, deadline, restarting.NotBefore));
    }

    private void CancelBeforeTheNextAttempt(RunImageRestarting restarting)
    {
        if (Image.Restart is null)
        {
            Terminal(RunImageEndingKind.Failed, restarting.Failure);
            return;
        }

        OpenAttempt(restarting, null);
        End(RunImageEndingKind.Cancelled, WorkflowExecutionStatus.Cancelled, WorkflowRunEndingMessages.Cancelled, null);
    }

    private void BeginAttempt(MachineInput input)
    {
        if (Image.Pending is not RunImageRestarting restarting)
            throw NotExpected(input);
        if (now < restarting.NotBefore)
            throw new MachineStepException(MachineRules.AttemptNotDue, $"The run's next attempt begins at {restarting.NotBefore:O}, not at {now:O}. Ask Decide when.");
        OpenAttempt(restarting, Image.Run.TimeoutSeconds is > 0 and var seconds ? now + TimeSpan.FromSeconds(seconds) : null);
        if (Image.Restart?.Fault is { } fault)
        {
            var leaf = CurrentLeaf();
            NoteRetryCountIgnored(leaf);
            Fail(leaf, fault.ToError(), MachineObserved.Map(fault.ObservedJson));
            return;
        }

        Settle();
    }

    private void TimedOut() => End(
        RunImageEndingKind.TimedOut, WorkflowExecutionStatus.TimedOut,
        WorkflowRunEndingMessages.TimedOut(Image.Run.TimeoutSeconds), null);

    private void End(RunImageEndingKind kind, WorkflowExecutionStatus status, string message, RunImageFailure? failure)
    {
        events.Add(new RunFinished(now, Attempt, status, message, null, null, false, null));
        Terminal(kind, failure);
    }

    private void Terminal(RunImageEndingKind kind, RunImageFailure? failure)
    {
        Image = Image with
        {
            LiveValues = [],
            Skipped = [],
            LeafStates = [],
            Frames = [],
            Handlers = [],
            Noted = [],
            Pending = new RunImageNotPending(),
            Restart = null,
            Ending = new RunImageEnding(kind, failure),
        };
    }
}
