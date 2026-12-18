using System.Diagnostics.CodeAnalysis;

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
/// <see cref="Wait.WakeAt"/> has come. <see cref="Leaf"/> ends with <see cref="Woken"/> or <see cref="WaitTimedOut"/>.</summary>
[Experimental("RWMACHINE001")]
public enum MachineWaitKind
{
    Backoff,
    Attempt,
    Leaf,
}

/// <summary>The run waits for <paramref name="Spec"/>; <paramref name="WakeAt"/> is the earliest instant anything happens on its own.</summary>
[Experimental("RWMACHINE001")]
public sealed record Wait(RunImageWaitSpec Spec, MachineWaitKind Kind, DateTimeOffset? WakeAt) : MachineAction;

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

/// <summary>The leaf finished; its outputs are canonical. <paramref name="ObservedInputs"/> are the inputs it ran with, secrets masked.</summary>
[Experimental("RWMACHINE001")]
public sealed record LeafCompleted(RunImageCanonicalValues Outputs, IReadOnlyDictionary<string, object?>? ObservedInputs = null) : MachineInput;

/// <summary>The leaf failed.</summary>
[Experimental("RWMACHINE001")]
public sealed record LeafFailed(MachineLeafError Error, IReadOnlyDictionary<string, object?>? ObservedInputs = null) : MachineInput;

/// <summary>The leaf did not finish within the timeout it was given. <paramref name="ObservedInputs"/> are the inputs it ran with, secrets masked.</summary>
[Experimental("RWMACHINE001")]
public sealed record LeafTimedOut(IReadOnlyDictionary<string, object?>? ObservedInputs = null) : MachineInput;

/// <summary>The leaf asks the run to wait for <paramref name="Spec"/>.</summary>
[Experimental("RWMACHINE001")]
public sealed record LeafWaits(RunImageWaitSpec Spec) : MachineInput;

/// <summary>The wait the leaf asked for is over, and the leaf's outputs are canonical.</summary>
[Experimental("RWMACHINE001")]
public sealed record Woken(RunImageCanonicalValues Outputs) : MachineInput;

/// <summary>The wait ran past its timeout.</summary>
[Experimental("RWMACHINE001")]
public sealed record WaitTimedOut : MachineInput;

/// <summary>The deadline of the region of the container at <paramref name="Node"/> has come.</summary>
[Experimental("RWMACHINE001")]
public sealed record RegionDeadlineReached(MachineNodePath Node) : MachineInput;

/// <summary>The retry backoff of the region of the container at <paramref name="Node"/> is over.</summary>
[Experimental("RWMACHINE001")]
public sealed record RegionRestarted(MachineNodePath Node) : MachineInput;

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

/// <summary>How a run ended.</summary>
[Experimental("RWMACHINE001")]
public abstract record MachineOutcome
{
    private protected MachineOutcome()
    {
    }
}

/// <summary>The run finished; <paramref name="Outputs"/> are its result outputs, canonical typed values.</summary>
[Experimental("RWMACHINE001")]
public sealed record Completed(IReadOnlyDictionary<string, object?> Outputs) : MachineOutcome;

[Experimental("RWMACHINE001")]
public sealed record Failed(MachineFailure Failure) : MachineOutcome;

[Experimental("RWMACHINE001")]
public sealed record Cancelled : MachineOutcome;

/// <summary>The run's deadline came before it finished.</summary>
[Experimental("RWMACHINE001")]
public sealed record TimedOut(int? TimeoutSeconds) : MachineOutcome;
