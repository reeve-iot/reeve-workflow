using System.Diagnostics.CodeAnalysis;
using ReeveWorkflow.Core.Hosting;

namespace ReeveWorkflow.Machine.Kernel;

/// <summary>What a signal did, and so whether the host calls <see cref="MachineRunKernel.StepAsync"/>.</summary>
[Experimental("RWMACHINE001")]
public enum MachineRunSignal
{
    /// <summary>There is nothing to do: the delivery is fenced, the run ended or is not active, or the command does not fit the state. Nothing was recorded.</summary>
    Dropped,

    /// <summary>The signal was recorded. A step that is running or chained will see it, and the host has nothing to call.</summary>
    Noted,

    /// <summary>The signal was recorded and no step is running: the host calls <see cref="MachineRunKernel.StepAsync"/> and goes on calling it while it answers <see cref="MachineRunStep.Continue"/>.</summary>
    StartStepping,
}

/// <summary>An event from outside the run for the wait the run is parked on.</summary>
/// <param name="Key">The wait key the event names.</param>
/// <param name="WaitSequence">The park the key was found under, as <see cref="MachineRunWaiter.WaitSequence"/> says; the kernel drops the delivery unless the run is still parked there.</param>
/// <param name="Data">The data a trigger carries.</param>
/// <param name="Variables">The scope variables a predicate wait checks.</param>
[Experimental("RWMACHINE001")]
public sealed record MachineRunDelivery(
    string Key, long WaitSequence, IReadOnlyDictionary<string, object?>? Data = null, IReadOnlyDictionary<string, object?>? Variables = null);

/// <summary>What <see cref="MachineRunKernel.ActivateAsync"/> found, and what the host does about it.</summary>
[Experimental("RWMACHINE001")]
public abstract record MachineRunActivation
{
    private MachineRunActivation()
    {
    }

    /// <summary>A commit of the activation gave a place back; the host reports it to the workflow kernel.</summary>
    public abstract bool PromoteWorkflow { get; init; }

    /// <summary>The failures of the host seams that the kernel called after a commit of the activation; see <see cref="MachineRunStep.Failures"/>.</summary>
    public IReadOnlyList<Exception> Failures { get; init; } = [];

    /// <summary>There is no such run.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record Missing(bool PromoteWorkflow = false) : MachineRunActivation;

    /// <summary>The run is finished, or the activation ended it by name. Nothing is armed.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record Ended(MachineRunRow Row, bool PromoteWorkflow) : MachineRunActivation;

    /// <summary>The run holds no place yet (admitted, queued or restart-pending); the workflow kernel grants it, and the host activates it again then.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record NotGranted(MachineRunRow Row, bool PromoteWorkflow = false) : MachineRunActivation;

    /// <summary>The run has work to do: the host calls <see cref="MachineRunKernel.StepAsync"/> and goes on while it answers <see cref="MachineRunStep.Continue"/>. The schedule is armed.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record Step(bool PromoteWorkflow = false) : MachineRunActivation;

    /// <summary>The run waits for a signal. The schedule is armed.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record Idle(bool PromoteWorkflow = false) : MachineRunActivation;

    /// <summary>The commit that ended the run by name answered that another writer owns it: the host deactivates it.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record Lost(MachineRunRow? Current, bool PromoteWorkflow = false) : MachineRunActivation;
}

/// <summary>What one <see cref="MachineRunKernel.StepAsync"/> did, and what the host does next. Every result says whether the workflow kernel must hear about a place the run gave back.</summary>
[Experimental("RWMACHINE001")]
public abstract record MachineRunStep
{
    private MachineRunStep()
    {
    }

    /// <summary>A commit of the step answered that the run gave a place back: the host reports it to the workflow kernel, which reconciles. When an exception leaves the step after such a commit the result is lost with it; the workflow backstop, which stays armed while a row is running or waiting, reconciles at its next tick.</summary>
    public abstract bool PromoteWorkflow { get; init; }

    /// <summary>The failures of the host seams that the kernel called after a commit (the observer, <see cref="IMachineLeafHost.ReleaseAsync"/>, the schedule): they never stop the run's progress, so the kernel collects them here and the host logs them; empty when there were none.</summary>
    public IReadOnlyList<Exception> Failures { get; init; } = [];

    /// <summary>A pause the debug gate answered as new in this step, which the host announces; null otherwise. A step that would answer <see cref="Held"/> but finds that a signal arrived answers <see cref="Continue"/> and carries the pause here, so a pause is announced exactly once, by the step that found it.</summary>
    public abstract MachineDebugPause? Announce { get; init; }

    /// <summary>Call <see cref="MachineRunKernel.StepAsync"/> again; the host does it as a call of its own, so that queued calls interleave between steps.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record Continue(bool PromoteWorkflow = false, MachineDebugPause? Announce = null) : MachineRunStep;

    /// <summary>Nothing to do until a signal; the schedule is armed. <paramref name="KeepAlive"/> is true while deliveries are queued that the run has not applied yet (a retry holds them), while a debug run is paused (its debug state lives in the kernel) and while a block of the run is unavailable (the give-up counts in the kernel, and a collection would restart it): the host keeps the activation alive instead of collecting it as idle.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record Idle(bool PromoteWorkflow = false, bool KeepAlive = false, MachineDebugPause? Announce = null) : MachineRunStep;

    /// <summary>A debug pause. The host keeps the activation alive, at least for the orphan timeout; the schedule is armed at <see cref="MachineDebugPause.WakeAt"/>. The step announces a pause that is new through <see cref="Announce"/>, and a pause that was announced already, by a <see cref="Continue"/>, is not announced again.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record Held(MachineDebugPause Pause, bool PromoteWorkflow = false, MachineDebugPause? Announce = null) : MachineRunStep;

    /// <summary>The run is finished; <paramref name="Row"/> is its row.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record Ended(MachineRunRow Row, bool PromoteWorkflow, MachineDebugPause? Announce = null) : MachineRunStep;

    /// <summary>This host may not run the next leaf or wake. Nothing was committed; the host moves the run and deactivates it. <paramref name="Undelivered"/> are the queued deliveries that were not applied, in the order they arrived: the host sends them to the run again, and the next activation's fence judges them.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record Migrate(IReadOnlyList<MachineRunDelivery> Undelivered, bool PromoteWorkflow = false, MachineDebugPause? Announce = null) : MachineRunStep;

    /// <summary>The kernel no longer holds the run's current row: a commit answered that another writer owns the run, or a step began with a queued delivery for a park newer than the row the kernel remembers. <paramref name="Current"/> is the run's row, or null when the run is gone: the host deactivates the kernel, and activates the run again if it is unfinished. <paramref name="Undelivered"/> are the queued deliveries that were not applied, in the order they arrived, and <paramref name="CancelPending"/> is an acknowledged run cancel that was not applied; the host sends both to the run again.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record Lost(MachineRunRow? Current, IReadOnlyList<MachineRunDelivery> Undelivered, bool CancelPending, bool PromoteWorkflow = false, MachineDebugPause? Announce = null) : MachineRunStep;

    /// <summary>The host's stop token was cancelled. Nothing more was applied: a leaf in flight is left started, which the pending-leaf rule meets at the next activation, and a wake being built is left unapplied. <paramref name="Undelivered"/> are the queued deliveries that were not applied, in the order they arrived, and <paramref name="CancelPending"/> is an acknowledged run cancel that was not applied: the host sends both to the run again. One exception: an <see cref="OperationCanceledException"/> thrown by a post-commit duty while the host is stopping skips the remaining duties and answers this result, also after a commit that finished the run; the next activation answers <see cref="MachineRunActivation.Ended"/>.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record Stopped(IReadOnlyList<MachineRunDelivery> Undelivered, bool CancelPending, bool PromoteWorkflow = false, MachineDebugPause? Announce = null) : MachineRunStep;
}
