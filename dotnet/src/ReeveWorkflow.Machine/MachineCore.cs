using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine;

/// <summary>A new image and what happened on the way to it.</summary>
public sealed record MachineStep(RunImage Image, IReadOnlyList<MachineEvent> Events);

/// <summary>The pure step core. It does no I/O, takes no locks, holds no state, never sleeps and reads no clock: the time is a value
/// the caller gives. The one call out is at <see cref="Start"/>, which asks the static check of the host's trigger namespace, in the compilation options of the policy, for the term of each trigger payload key. Every image it writes is settled: its instruction pointer stands on a leaf that can run, or the run has ended.</summary>
public static class MachineCore
{
    /// <summary>Begins a run: the image at its first leaf, and the events of its start.</summary>
    /// <exception cref="MachineStepException">A leaf's block is not in <paramref name="policy"/> (<see cref="MachineRules.BlockNotRegistered"/>), or a
    /// node's timeout or retry delay cannot be applied (<see cref="MachineRules.ResilienceNotApplicable"/>).</exception>
    /// <exception cref="MachineStepException">A container's factory is not the one of the standard blocks (<see cref="MachineRules.ContainerFactoryNotStandard"/>).</exception>
    /// <exception cref="WorkflowStartFindingsException">A required parameter is missing (<see cref="WorkflowStartArgumentCodes.Missing"/>), an argument is not a parameter (<see cref="WorkflowStartArgumentCodes.Unknown"/>) or a parameter does not read as its declared type (<see cref="WorkflowStartArgumentCodes.TypeMismatch"/>), or a payload field of the trigger envelope does not read as the term the trigger namespace of the policy's compilation options gives its key
    /// (<see cref="WorkflowStartArgumentCodes.TypeMismatch"/>); the parameter findings come first, all in one exception. A payload key the namespace gives no term is dropped.</exception>
    /// <exception cref="WorkflowStartRefusedException">The trigger namespace's check threw while the payload was read (<see cref="WorkflowStartRefusalCodes.AdmissionFaulted"/>).</exception>
    /// <exception cref="RunImageException">A parameter or the trigger has no canonical form (<see cref="RunImageRules.ConstantNotCanonical"/>), or the policy comes from a leaf runner built without compilation options and the workflow declares parameters, the start carries arguments or the envelope carries a payload, so that no type or term reads them.</exception>
    public static MachineStep Start(MachineLinkedStart linked, MachineBlockPolicy policy, MachineRunStart start, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(linked);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(start.StartChain);
        return MachineTransition.Start(linked.Program, policy, start, now);
    }

    /// <summary>What the driver does next with <paramref name="image"/> at <paramref name="now"/>. Once the retention sweep has cleared
    /// the image of a finished run, its outputs, parameters and trigger cannot be read from it: a completed run answers outputs that are
    /// empty or partial, or fails.</summary>
    /// <param name="program">The program of the run.</param>
    /// <param name="policy">What the host says about the program's blocks.</param>
    /// <param name="image">The image to decide about.</param>
    /// <param name="now">The instant of the decision.</param>
    /// <param name="checkedAt">When the caller last asked the recheck wait the image stands at, which the image does not hold. Null means it was not asked,
    /// so the check is due from the start of the wait; otherwise <see cref="MachineDue.RecheckDue"/> is due an interval after it. It has no effect on any
    /// other wait, and a timeout that has come is answered first. A caller passes an instant only for the wait it asked, never for the image after it.</param>
    /// <exception cref="RunImageException">The image belongs to another program or points outside it, or its frames are not the containers around its instruction pointer (<see cref="MachineRules.ImageFrameMismatch"/>).</exception>
    /// <exception cref="MachineStepException">The image is not one the machine wrote.</exception>
    public static MachineAction Decide(
        MachineProgram program, MachineBlockPolicy policy, RunImage image, DateTimeOffset now, DateTimeOffset? checkedAt = null)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(image);
        RunImageValues.Verify(image, program);
        if (image.Ip < 0 || image.Ip >= program.Instructions.Count)
            throw new RunImageException(RunImageRules.IpOutsideProgram, $"The run image is at instruction {image.Ip}, and the program has {program.Instructions.Count}. Discard the image and start the run again.");

        if (image.Ending is { } ending)
            return new Finished(OutcomeOf(program, image, ending));
        MachineTransition.CheckFrames(program, policy, image);
        if (image.Pending is RunImageRestarting { NotBefore: var begins })
        {
            return now < begins ? new Wait(null, MachineWaitKind.Attempt, begins) : new Advance(new RunRestarted());
        }

        var parked = RunImageWaitRules.IsParked(image.Pending);
        if (!parked && image.Clock.Deadline is { } deadline && now >= deadline)
            return new Advance(new RunDeadlineReached());
        if (!parked && image.Frames.OfType<RunImageRegionFrame>().FirstOrDefault(frame => frame.Deadline is { } due && now >= due) is { } region)
            return new Advance(new RegionDeadlineReached(region.Node.ToMachine()));

        if (image.Pending is RunImageWaiting waiting)
            return Waiting(program, image, waiting, now, checkedAt);

        if (program.Instructions[image.Ip] is MachineRegionEnter enter && image.Pending is RunImageNotPending)
        {
            if (image.Frames.Count > 0 && image.Frames[^1] is RunImageRegionFrame { NotBefore: { } backoff } top && top.Node.ToMachine() == enter.Node)
            {
                return now < backoff
                    ? new Wait(null, MachineWaitKind.Backoff, Earliest(backoff, Deadlines(image)))
                    : new Advance(new RegionRestarted(enter.Node));
            }

            throw NotSettled(enter.Node);
        }

        var leaf = program.Instructions[image.Ip] switch
        {
            MachineLeaf found when image.Skipped.Any(skipped => skipped.ToMachine() == found.Node) => throw NotSettled(found.Node),
            MachineLeaf found => found,
            MachineEnd => throw NotSettled(null),
            var other => throw new MachineStepException(MachineRules.ImageNotSettled,
                $"The run image rests on instruction {image.Ip}, a {other.GetType().Name}, which the machine runs without stopping. Ask Decide about images the machine wrote."),
        };
        var resilience = MachineResilience.Of(leaf, policy);
        var state = image.LeafStates.FirstOrDefault(candidate => candidate.Node.ToMachine() == leaf.Node);

        if (image.Pending is RunImageStarted started)
        {
            if (started.Node.ToMachine() != leaf.Node)
                throw new MachineStepException(MachineRules.ImagePendingMismatch, $"The run image says '{started.Node.ToMachine()}' is running, and the instruction pointer is at '{leaf.Node}'.");
            return policy.IsIdempotent(leaf)
                ? Invoke(image, leaf, resilience, state, now, recovery: true)
                : new Advance(new LeafFailed(new MachineLeafError(
                    MachineRunReasons.NotIdempotent, null, $"{MachineRunReasons.NotIdempotent}: {leaf.Node.NodeId}",
                    "NotIdempotentRecovery", null, false, true, false), null));
        }

        if (state?.NotBefore is { } notBefore && now < notBefore)
            return new Wait(null, MachineWaitKind.Backoff, Earliest(notBefore, Deadlines(image)));
        return Invoke(image, leaf, resilience, state, now, recovery: false);
    }

    /// <summary>Applies <paramref name="input"/> to <paramref name="image"/> at <paramref name="now"/>.</summary>
    /// <exception cref="MachineStepException">The input does not fit the image (<see cref="MachineRules"/>).</exception>
    /// <exception cref="RunImageException">The image belongs to another program or points outside it, or its frames are not the containers around its instruction pointer (<see cref="MachineRules.ImageFrameMismatch"/>).</exception>
    public static MachineStep Apply(MachineProgram program, MachineBlockPolicy policy, RunImage image, MachineInput input, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(input);
        RunImageValues.Verify(image, program);
        var transition = new MachineTransition(program, policy, image, now);
        transition.Apply(input);
        return transition.Result;
    }

    private static MachineAction Waiting(
        MachineProgram program, RunImage image, RunImageWaiting waiting, DateTimeOffset now, DateTimeOffset? checkedAt)
    {
        var node = waiting.Node.ToMachine();
        var block = program.LeafOf(node)!.BlockTypeId;
        var timeoutAt = RunImageWaitRules.TimeoutOf(waiting.Spec) is { } timeout ? waiting.Since + timeout : (DateTimeOffset?)null;
        if (timeoutAt is { } expired && now >= expired)
            return new ResumeLeaf(node, block, MachineDue.TimedOut);
        var nextCheck = RunImageWaitRules.NextCheck(waiting, checkedAt);
        switch (waiting.Spec)
        {
            case RunImageWaitSleep sleep when now >= sleep.Time:
                return new Advance(new Woken(RunImageWaitRules.SleepOutputs(sleep), MachineWakeCause.Until, now));
            case RunImageWaitUntil until when now >= until.Time:
                return new ResumeLeaf(node, block, MachineDue.UntilReached);
            case RunImageWaitRecheck when now >= nextCheck:
                return new ResumeLeaf(node, block, MachineDue.RecheckDue);
        }

        var due = waiting.Spec switch
        {
            RunImageWaitUntil wake => wake.Time,
            RunImageWaitSleep wake => wake.Time,
            _ => (DateTimeOffset?)null,
        };
        var earliest = Earliest(Earliest(due, timeoutAt), nextCheck);
        if (waiting.Spec is RunImageWaitSleep)
            earliest = Earliest(earliest, Deadlines(image));
        return new Wait(waiting.Spec, MachineWaitKind.Leaf, earliest);
    }

    private static DateTimeOffset? Earliest(DateTimeOffset? first, DateTimeOffset? second) =>
        first is null ? second : second is null ? first : first < second ? first : second;

    private static DateTimeOffset? Deadlines(RunImage image) =>
        image.Frames.OfType<RunImageRegionFrame>().Select(frame => frame.Deadline).Append(image.Clock.Deadline).Aggregate((DateTimeOffset?)null, Earliest);

    private static InvokeLeaf Invoke(
        RunImage image, MachineLeaf leaf, MachineResilience resilience, RunImageLeafState? state, DateTimeOffset now, bool recovery)
    {
        var timeout = leaf.Evaluates ? null : resilience.Timeout;
        foreach (var deadline in image.Frames.OfType<RunImageRegionFrame>().Select(frame => frame.Deadline).Append(image.Clock.Deadline))
        {
            if (deadline is { } at && (timeout is null || at - now < timeout))
                timeout = at - now;
        }

        return new InvokeLeaf(leaf.Node, leaf.BlockTypeId, timeout is { } left ? left : Timeout.InfiniteTimeSpan, state?.RetryAttempt ?? 0, recovery);
    }

    private static MachineOutcome OutcomeOf(MachineProgram program, RunImage image, RunImageEnding ending) => ending.Kind switch
    {
        RunImageEndingKind.Completed => new MachineOutcome.Completed(MachineTransition.BuildOutputs(program, image, (MachineEnd)program.Instructions[image.Ip])),
        RunImageEndingKind.Failed => ending.Failure is { } failure
            ? new MachineOutcome.Failed(new MachineFailure(failure.Code, failure.Category, failure.Message, failure.NodeId, failure.BlockTypeId, failure.ExceptionType))
            : throw new RunImageException(RunImageRules.FormatUnknown, "The run image says the run failed and names no failure. Discard the image."),
        RunImageEndingKind.TimedOut => new MachineOutcome.TimedOut(image.Run.TimeoutSeconds),
        _ => new MachineOutcome.Cancelled(),
    };

    private static MachineStepException NotSettled(MachineNodePath? node) => new(MachineRules.ImageNotSettled,
        node is null
            ? "The run image rests on the end instruction without having ended. Ask Decide about images the machine wrote."
            : $"The run image rests on skipped node '{node}'. Ask Decide about images the machine wrote.");
}
