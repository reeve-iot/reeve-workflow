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

    /// <summary>The commit that ended the run by name answered that another writer owns it: the host deactivates it. No delivery was queued before the activation finished, so nothing is undelivered.</summary>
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

    /// <summary>A commit of the step answered that the run gave a place back: the host reports it to the workflow kernel, which reconciles.</summary>
    public abstract bool PromoteWorkflow { get; init; }

    /// <summary>Call <see cref="MachineRunKernel.StepAsync"/> again; the host does it as a call of its own, so that queued calls interleave between steps.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record Continue(bool PromoteWorkflow = false) : MachineRunStep;

    /// <summary>Nothing to do until a signal; the schedule is armed. <paramref name="KeepAlive"/> is true while deliveries are queued that the run has not applied yet (a retry holds them): the host keeps the activation alive instead of collecting it as idle.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record Idle(bool PromoteWorkflow = false, bool KeepAlive = false) : MachineRunStep;

    /// <summary>A debug pause. The host keeps the activation alive, as for every <see cref="Held"/>, at least for the orphan timeout, and announces the pause when <paramref name="IsNew"/>; the schedule is armed at <see cref="MachineDebugPause.WakeAt"/>.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record Held(MachineDebugPause Pause, bool IsNew, bool PromoteWorkflow = false) : MachineRunStep;

    /// <summary>The run is finished; <paramref name="Row"/> is its row.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record Ended(MachineRunRow Row, bool PromoteWorkflow) : MachineRunStep;

    /// <summary>This host may not run the next leaf or wake. Nothing was committed; the host moves the run and deactivates it. <paramref name="Undelivered"/> are the queued deliveries that were not applied, in the order they arrived: the host sends them to the run again, and the next activation's fence judges them.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record Migrate(IReadOnlyList<MachineRunDelivery> Undelivered, bool PromoteWorkflow = false) : MachineRunStep;

    /// <summary>A commit answered that another writer owns the run (<paramref name="Current"/> is its row, or null when the run is gone): the host deactivates it. <paramref name="Undelivered"/> are the queued deliveries that were not applied, in the order they arrived; the host sends them to the run again.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record Lost(MachineRunRow? Current, IReadOnlyList<MachineRunDelivery> Undelivered, bool PromoteWorkflow = false) : MachineRunStep;

    /// <summary>The host's stop token was cancelled. Nothing more was applied: a leaf in flight is left started, which the pending-leaf rule meets at the next activation, and a wake being built is left unapplied. <paramref name="Undelivered"/> are the queued deliveries that were not applied, in the order they arrived: the host sends them to the run again.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record Stopped(IReadOnlyList<MachineRunDelivery> Undelivered, bool PromoteWorkflow = false) : MachineRunStep;
}
