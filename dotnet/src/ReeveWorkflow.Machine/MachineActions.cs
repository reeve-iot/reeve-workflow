using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace ReeveWorkflow.Machine;

/// <summary>What a driver does next, as <see cref="MachineCore.Decide"/> answers it.</summary>
[Experimental("RWMACHINE001")]
public abstract record MachineAction
{
    private protected MachineAction()
    {
    }
}

/// <summary>Run the leaf at <paramref name="Node"/>. The driver first applies <see cref="LeafStarted"/> and persists the image, then
/// runs the leaf through <see cref="MachineLeafRunner"/> and applies what it returns.</summary>
/// <param name="Node">The leaf.</param>
/// <param name="BlockTypeId">The block it runs.</param>
/// <param name="Timeout">The shorter of the node's timeout and the time left to the run's deadline.</param>
/// <param name="RetryAttempt">The retries this visit of the leaf has used.</param>
/// <param name="Recovery">The leaf was started before and its run was resumed; the block is idempotent, so it runs again.</param>
[Experimental("RWMACHINE001")]
public sealed record InvokeLeaf(MachineNodePath Node, string BlockTypeId, TimeSpan Timeout, int RetryAttempt, bool Recovery) : MachineAction;

/// <summary>What a wait is for. <see cref="Backoff"/> and <see cref="Attempt"/> end by themselves: the driver asks again once
/// <see cref="Wait.WakeAt"/> has come. <see cref="Leaf"/> ends with <see cref="Woken"/> or <see cref="WaitTimedOut"/>, and the core answers <see cref="ResumeLeaf"/> when its time comes.</summary>
[Experimental("RWMACHINE001")]
public enum MachineWaitKind
{
    Backoff,
    Attempt,
    Leaf,
}

/// <summary>The run waits. <paramref name="Spec"/> is what a leaf waits for, null for a retry backoff and for the wait before a run's next attempt; <paramref name="WakeAt"/> is the earliest instant anything happens on its own.</summary>
[Experimental("RWMACHINE001")]
public sealed record Wait(RunImageWaitSpec? Spec, MachineWaitKind Kind, DateTimeOffset? WakeAt) : MachineAction;

/// <summary>What is due on a waiting leaf: the time of an <see cref="RunImageWaitUntil"/> has come, the timeout of a wait has come, or a <see cref="RunImageWaitRecheck"/> is due to be asked again.</summary>
[Experimental("RWMACHINE001")]
public enum MachineDue
{
    UntilReached,
    TimedOut,
    RecheckDue,
}

/// <summary>The waiting leaf at <paramref name="Node"/> is due. The driver asks <see cref="MachineLeafRunner.ResumeAsync"/> for the input to apply.</summary>
[Experimental("RWMACHINE001")]
public sealed record ResumeLeaf(MachineNodePath Node, string BlockTypeId, MachineDue Due) : MachineAction;

/// <summary>An input the core can work out from the image and the time alone, which must be applied so the image records it.</summary>
[Experimental("RWMACHINE001")]
public sealed record Advance(MachineInput Input) : MachineAction;

/// <summary>The run has ended.</summary>
[Experimental("RWMACHINE001")]
public sealed record Finished(MachineOutcome Outcome) : MachineAction;

/// <summary>What <see cref="MachineCore.Apply"/> takes.</summary>
[Experimental("RWMACHINE001")]
public abstract record MachineInput
{
    private protected MachineInput()
    {
    }
}

/// <summary>The driver is about to run the leaf at <paramref name="Node"/>.</summary>
[Experimental("RWMACHINE001")]
public sealed record LeafStarted(MachineNodePath Node) : MachineInput;

/// <summary>The leaf finished; <paramref name="Outputs"/> are its outputs as canonical JSON by port. <paramref name="ObservedInputs"/> are the inputs it ran with for the history, secrets masked and cut per value as the
/// runner cuts them, null when it ran with none.</summary>
[Experimental("RWMACHINE001")]
public sealed record LeafCompleted(IReadOnlyDictionary<string, JsonElement> Outputs, IReadOnlyDictionary<string, JsonElement>? ObservedInputs) : MachineInput
{
    public bool Equals(LeafCompleted? other) =>
        other is not null && MachineEquality.Same(Outputs, other.Outputs) && MachineEquality.Same(ObservedInputs, other.ObservedInputs);

    public override int GetHashCode() => HashCode.Combine(Outputs.Count, ObservedInputs?.Count);
}

/// <summary>The leaf failed. <paramref name="ObservedInputs"/> are the inputs it ran with for the history, masked and cut as the runner cuts them, null when it ran with none. A leaf that waits is answered by <see cref="WakeFailed"/> instead.</summary>
[Experimental("RWMACHINE001")]
public sealed record LeafFailed(MachineLeafError Error, IReadOnlyDictionary<string, JsonElement>? ObservedInputs) : MachineInput
{
    public bool Equals(LeafFailed? other) =>
        other is not null && Equals(Error, other.Error) && MachineEquality.Same(ObservedInputs, other.ObservedInputs);

    public override int GetHashCode() => HashCode.Combine(Error, ObservedInputs?.Count);
}

/// <summary>The wake of the wait the leaf holds failed with <paramref name="Error"/>; the step of the wake records the inputs the park observed. <paramref name="AskedAt"/> is the instant the call that built the failure began,
/// at which the wait's own timeout is judged; it may not be before the wait began or after the core applies it. <paramref name="Due"/> is what was due when the leaf runner was asked, null for a delivery: a failure that answers a wait
/// that ran out is the only answer such a wait still takes, and one that answers a recheck or a time is refused when that was not due at <paramref name="AskedAt"/>.</summary>
[Experimental("RWMACHINE001")]
public sealed record WakeFailed(MachineLeafError Error, DateTimeOffset AskedAt, MachineDue? Due) : MachineInput;

/// <summary>The leaf did not finish within the timeout it was given. <paramref name="ObservedInputs"/> are the inputs it ran with, secrets masked.</summary>
[Experimental("RWMACHINE001")]
public sealed record LeafTimedOut(IReadOnlyDictionary<string, JsonElement>? ObservedInputs) : MachineInput
{
    public bool Equals(LeafTimedOut? other) =>
        other is not null && MachineEquality.Same(ObservedInputs, other.ObservedInputs);

    public override int GetHashCode() => ObservedInputs?.Count ?? -1;
}

/// <summary>The leaf asks the run to wait for <paramref name="Spec"/>. <paramref name="ObservedInputs"/> are the inputs it ran with, secrets masked.</summary>
[Experimental("RWMACHINE001")]
public sealed record LeafWaits(RunImageWaitSpec Spec, IReadOnlyDictionary<string, JsonElement>? ObservedInputs) : MachineInput
{
    public bool Equals(LeafWaits? other) =>
        other is not null && Equals(Spec, other.Spec) && MachineEquality.Same(ObservedInputs, other.ObservedInputs);

    public override int GetHashCode() => HashCode.Combine(Spec, ObservedInputs?.Count);
}

/// <summary>Why a wait ended.</summary>
[Experimental("RWMACHINE001")]
public enum MachineWakeCause
{
    Trigger,
    HelperChange,
    Poll,
    Until,
    Timeout,
}

/// <summary>The wait the leaf asked for is over, and <paramref name="Outputs"/> are the leaf's outputs as canonical JSON by port. <paramref name="AskedAt"/> is the instant the call that built the wake began, at which the wait's own timeout is judged,
/// as the 1.x waker decides a wake from the time it read before the outputs were built. It may not be before the wait began or after the core applies it.</summary>
[Experimental("RWMACHINE001")]
public sealed record Woken(IReadOnlyDictionary<string, JsonElement> Outputs, MachineWakeCause Cause, DateTimeOffset AskedAt) : MachineInput
{
    public bool Equals(Woken? other) =>
        other is not null && MachineEquality.Same(Outputs, other.Outputs) && Cause == other.Cause && AskedAt == other.AskedAt;

    public override int GetHashCode() => HashCode.Combine(Outputs.Count, Cause, AskedAt);
}

/// <summary>The wait ran past its timeout; <paramref name="Outputs"/> are the leaf's outputs for a timed-out wait as canonical JSON by port. A wait that times out is not a failure.</summary>
[Experimental("RWMACHINE001")]
public sealed record WaitTimedOut(IReadOnlyDictionary<string, JsonElement> Outputs) : MachineInput
{
    public bool Equals(WaitTimedOut? other) =>
        other is not null && MachineEquality.Same(Outputs, other.Outputs);

    public override int GetHashCode() => Outputs.Count;
}

/// <summary>A recheck wait was asked again and did not hold yet. <paramref name="AskedAt"/> is the instant the check began, at which the wait's own timeout is judged and from which the next check is counted,
/// as 1.x starts its next pass a poll interval after the last one began. It may not be before the wait began or after the core applies it.</summary>
[Experimental("RWMACHINE001")]
public sealed record WaitRechecked(DateTimeOffset AskedAt) : MachineInput;

/// <summary>The deadline of the region of the container at <paramref name="Node"/> has come.</summary>
[Experimental("RWMACHINE001")]
public sealed record RegionDeadlineReached(MachineNodePath Node) : MachineInput;

/// <summary>The retry backoff of the region of the container at <paramref name="Node"/> is over.</summary>
[Experimental("RWMACHINE001")]
public sealed record RegionRestarted(MachineNodePath Node) : MachineInput;

/// <summary>The backoff before the run's next attempt is over, and the attempt begins.</summary>
[Experimental("RWMACHINE001")]
public sealed record RunRestarted : MachineInput;

/// <summary>The run's deadline has come.</summary>
[Experimental("RWMACHINE001")]
public sealed record RunDeadlineReached : MachineInput;

/// <summary>The run is stopped from outside.</summary>
[Experimental("RWMACHINE001")]
public sealed record Cancel : MachineInput;

/// <summary>A leaf's failure as plain data.</summary>
/// <param name="Code">The failure code the 1.x executor would have given, or a <see cref="MachineRules"/> code.</param>
/// <param name="Category">The category of the code, when it has one.</param>
/// <param name="Message">The exception's message.</param>
/// <param name="ExceptionType">The exception's type name.</param>
/// <param name="StackTrace">The exception's stack trace.</param>
/// <param name="Retryable">The 1.x retry policy would have retried it: a timeout, an HTTP failure, or a cancellation nobody asked for.</param>
/// <param name="EscapesPolicy">The failure ends the run whatever the node's error policy says.</param>
/// <param name="RunRetryable">The run retry policy may attempt the run again after a failure that escapes the node's policy; 1.x never does for a definition the engine cannot run.</param>
[Experimental("RWMACHINE001")]
public sealed record MachineLeafError(
    string Code, string? Category, string Message, string ExceptionType, string? StackTrace, bool Retryable, bool EscapesPolicy,
    bool RunRetryable);

/// <summary>How a run failed.</summary>
[Experimental("RWMACHINE001")]
public sealed record MachineFailure(string Code, string? Category, string Message, string? NodeId, string? BlockTypeId, string? ExceptionType);

/// <summary>How a run ended: <see cref="Completed"/>, <see cref="Failed"/>, <see cref="Cancelled"/> or <see cref="TimedOut"/>.</summary>
[Experimental("RWMACHINE001")]
public abstract record MachineOutcome
{
    private MachineOutcome()
    {
    }

    /// <summary>The run finished; <paramref name="Outputs"/> are its result outputs as the canonical JSON of their port terms, which <see cref="RunImageValues.ReadRunOutputs"/> reads back as typed values.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record Completed(IReadOnlyDictionary<string, JsonElement> Outputs) : MachineOutcome
    {
        public bool Equals(Completed? other) => other is not null && MachineEquality.Same(Outputs, other.Outputs);

        public override int GetHashCode() => Outputs.Count;
    }

    /// <summary>The run failed with <paramref name="Failure"/>.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record Failed(MachineFailure Failure) : MachineOutcome;

    /// <summary>The run was cancelled.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record Cancelled : MachineOutcome;

    /// <summary>The run's deadline came before it finished.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record TimedOut(int? TimeoutSeconds) : MachineOutcome;
}
