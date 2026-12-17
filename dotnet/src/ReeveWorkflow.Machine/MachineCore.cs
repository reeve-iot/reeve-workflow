using System.Diagnostics.CodeAnalysis;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine;

/// <summary>A new image and what happened on the way to it.</summary>
[Experimental("RWMACHINE001")]
public sealed record MachineStep(RunImage Image, IReadOnlyList<MachineEvent> Events);

/// <summary>The pure step core. It does no I/O, takes no locks, holds no state, never sleeps and reads no clock: the time is a value
/// the caller gives. Every image it writes is settled: its instruction pointer stands on a leaf that can run, or the run has ended.</summary>
[Experimental("RWMACHINE001")]
public static class MachineCore
{
    /// <summary>Begins a run: the image at its first leaf, and the events of its start.</summary>
    /// <exception cref="MachineStepException">A leaf's block is not in <paramref name="policy"/> (<see cref="MachineRules.BlockNotRegistered"/>), or a
    /// node's timeout or retry delay cannot be applied (<see cref="MachineRules.ResilienceNotApplicable"/>), or a leaf's
    /// block is a durable sleep (<see cref="MachineRules.DurableSleepNotLowered"/>).</exception>
    /// <exception cref="RunImageException">A parameter or the trigger has no canonical form.</exception>
    public static MachineStep Start(MachineProgram program, MachineBlockPolicy policy, MachineRunStart start, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(start);
        return MachineTransition.Start(program, policy, start, now);
    }

    /// <summary>What the driver does next with <paramref name="image"/> at <paramref name="now"/>.</summary>
    /// <exception cref="RunImageException">The image belongs to another program or points outside it.</exception>
    /// <exception cref="MachineStepException">The image is not one the machine wrote.</exception>
    public static MachineAction Decide(MachineProgram program, MachineBlockPolicy policy, RunImage image, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(image);
        RunImageValues.Verify(image, program);
        if (image.Ip < 0 || image.Ip >= program.Instructions.Count)
            throw new RunImageException(RunImageRules.IpOutsideProgram, $"The run image is at instruction {image.Ip}, and the program has {program.Instructions.Count}. Discard the image and start the run again.");

        if (image.Ending is { } ending)
            return new Finished(OutcomeOf(program, image, ending));
        if (image.Clock.Deadline is { } deadline && now >= deadline)
            return new Advance(new RunDeadlineReached());

        if (image.Pending is RunImageWaiting waiting)
            return Waiting(image, waiting, now);

        var leaf = program.Instructions[image.Ip] switch
        {
            MachineLeaf found when image.Skipped.Any(skipped => skipped.ToMachine() == found.Node) => throw NotSettled(found.Node),
            MachineLeaf found => found,
            MachineEnd => throw NotSettled(null),
            var other => throw new MachineStepException(MachineRules.InstructionNotExecutable,
                $"The machine does not execute instruction {image.Ip}, a {other.GetType().Name}, yet. Run this workflow with the 1.x executor."),
        };
        var resilience = MachineResilience.Of(leaf, policy);
        var state = image.LeafStates.FirstOrDefault(candidate => candidate.Node.ToMachine() == leaf.Node);

        if (image.Pending is RunImageStarted started)
        {
            if (started.Node.ToMachine() != leaf.Node)
                throw new MachineStepException(MachineRules.ImagePendingMismatch, $"The run image says '{started.Node.ToMachine()}' is running, and the instruction pointer is at '{leaf.Node}'.");
            return policy.IsIdempotent(leaf.BlockTypeId)
                ? Invoke(image, leaf, resilience, state, now, recovery: true)
                : new Advance(new LeafFailed(new MachineLeafError(
                    WorkflowRunRecoverySweep.NotIdempotentReason, null, $"{WorkflowRunRecoverySweep.NotIdempotentReason}: {leaf.Node.NodeId}",
                    "NotIdempotentRecovery", null, false, true, false)));
        }

        if (image.Clock.AttemptNotBefore is { } attemptNotBefore && now < attemptNotBefore)
            return new Wait(new RunImageWaitUntil(attemptNotBefore), MachineWaitKind.Attempt, Earliest(attemptNotBefore, image.Clock.Deadline));
        if (state?.NotBefore is { } notBefore && now < notBefore)
            return new Wait(new RunImageWaitUntil(notBefore), MachineWaitKind.Backoff, Earliest(notBefore, image.Clock.Deadline));
        return Invoke(image, leaf, resilience, state, now, recovery: false);
    }

    /// <summary>Applies <paramref name="input"/> to <paramref name="image"/> at <paramref name="now"/>.</summary>
    /// <exception cref="MachineStepException">The input does not fit the image (<see cref="MachineRules"/>).</exception>
    /// <exception cref="RunImageException">The image belongs to another program or points outside it.</exception>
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

    private static MachineAction Waiting(RunImage image, RunImageWaiting waiting, DateTimeOffset now)
    {
        var due = waiting.Spec.Timeout is { } timeout ? waiting.Since + timeout : (DateTimeOffset?)null;
        if (due is { } at && now >= at)
            return new Advance(new WaitTimedOut());
        var until = waiting.Spec is RunImageWaitUntil wake ? wake.Time : (DateTimeOffset?)null;
        return new Wait(waiting.Spec, MachineWaitKind.Leaf, Earliest(Earliest(until, due), image.Clock.Deadline));
    }

    private static DateTimeOffset? Earliest(DateTimeOffset? first, DateTimeOffset? second) =>
        first is null ? second : second is null ? first : first < second ? first : second;

    private static InvokeLeaf Invoke(
        RunImage image, MachineLeaf leaf, MachineResilience resilience, RunImageLeafState? state, DateTimeOffset now, bool recovery)
    {
        var timeout = resilience.Timeout;
        if (image.Clock.Deadline is { } deadline && deadline - now < timeout)
            timeout = deadline - now;
        return new InvokeLeaf(leaf.Node, leaf.BlockTypeId, timeout, state?.RetryAttempt ?? 0, recovery);
    }

    private static MachineOutcome OutcomeOf(MachineProgram program, RunImage image, RunImageEnding ending) => ending.Kind switch
    {
        RunImageEndingKind.Completed => new Completed(MachineTransition.BuildOutputs(program, image, (MachineEnd)program.Instructions[image.Ip])),
        RunImageEndingKind.Failed => ending.Failure is { } failure
            ? new Failed(new MachineFailure(failure.Code, failure.Category, failure.Message, failure.NodeId, failure.BlockTypeId, failure.ExceptionType))
            : throw new RunImageException(RunImageRules.FormatUnknown, "The run image says the run failed and names no failure. Discard the image."),
        RunImageEndingKind.TimedOut => new TimedOut(image.Run.TimeoutSeconds),
        _ => new Cancelled(),
    };

    private static MachineStepException NotSettled(MachineNodePath? node) => new(MachineRules.ImageNotSettled,
        node is null
            ? "The run image rests on the end instruction without having ended. Ask Decide about images the machine wrote."
            : $"The run image rests on skipped node '{node}'. Ask Decide about images the machine wrote.");
}
