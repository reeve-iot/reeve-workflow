using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Hosting;

namespace ReeveWorkflow.Machine.Kernel;

/// <summary>Where a run's leaves and wakes execute: the host's process or a pool scope that holds the block. It has the contract of <see cref="MachineLeafRunner"/>: a token cancelled by the caller ends the call with <see cref="OperationCanceledException"/>, and a wake whose lookup failed throws
/// <see cref="MachineStepException"/> with <see cref="MachineRules.WakeLookupFailed"/>. A <see cref="MachineStepException"/> with any other code, the host's own included,
/// from <see cref="ResumeAsync"/>, <see cref="DeliverAsync"/> or <see cref="BeforeSleepEndsAsync"/> ends the run failed with that code, which is how a host refuses to let a parked run go on. A <see cref="MachineRules.WakeLookupFailed"/> from <see cref="BeforeSleepEndsAsync"/> is retried like that of a due wake. The host closes over the services the runner gives the blocks.</summary>
public interface IMachineLeafHost
{
    /// <summary>Runs the leaf <paramref name="invoke"/> names against <paramref name="image"/>; see <see cref="MachineLeafRunner.RunAsync"/>.</summary>
    Task<MachineInput> RunAsync(MachineProgram program, RunImage image, InvokeLeaf invoke, CancellationToken cancellationToken);

    /// <summary>Answers the input for a wait that is due; see <see cref="MachineLeafRunner.ResumeAsync"/>. Null is an answer only for <see cref="MachineDue.RecheckDue"/>, and means the wait stays as it is; for any other due the kernel refuses it as
    /// <see cref="MachineKernelRules.WakeNotAnswered"/>.</summary>
    Task<MachineInput?> ResumeAsync(MachineProgram program, RunImage image, MachineDue due, CancellationToken cancellationToken);

    /// <summary>Answers the input for a delivery to the waiting leaf, or null when the wait stays as it is; see <see cref="MachineLeafRunner.DeliverAsync"/>.</summary>
    Task<MachineInput?> DeliverAsync(MachineProgram program, RunImage image, MachineWakeDelivery delivery, CancellationToken cancellationToken);

    /// <summary>Called when a durable sleep ends, because its time came or because the deadline of a region around it did, before the kernel commits it, with <paramref name="image"/> still parked on the sleep. It is not called when the run's own deadline or a cancel ends the run, because nothing runs after it. It answers nothing: returning lets the run go on, which is what the default does. It may be called more than once for one sleep, after a retry, a stop, an exception or a commit that failed.
    /// Eligibility is not asked for it. A host that wraps another host forwards it.</summary>
    Task BeforeSleepEndsAsync(MachineProgram program, RunImage image, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>The run parked or ended: closes what its leaves held, such as the scopes of a plugin pool.</summary>
    ValueTask ReleaseAsync(CancellationToken cancellationToken);
}

/// <summary>The next instant a run must be looked at, which the host keeps in a timer or a reminder.</summary>
/// <param name="At">When the wake is due.</param>
/// <param name="Durable">The wake must outlive the run's activation, because nothing else brings the run back: it is true exactly while the run is parked on a trigger. A wake that is not durable is a timer while the run is active, and the backstop is behind it.</param>
public sealed record MachineWake(DateTimeOffset At, bool Durable);

/// <summary>The host's reminders and timers of one run. The kernel decides every value and the host only keeps them; a fired backstop or wake is reported to the kernel with <see cref="MachineRunKernel.Wake"/>.</summary>
public interface IMachineWakeScheduler
{
    /// <summary>Arms or disarms the periodic backstop of this run, which finds a run whose activation was lost. The kernel holds it armed while the run is parked on a sleep or a recheck and while it is running after it parked once, and does not disarm it while a retry is pending. It protects the stored state only: no signal arms it. A run that never parked has none: the host keeps the backstop of its workflow armed while <see cref="MachineWorkflowActions.Backstop"/> is true, from before a run is stored, and sends Run to every row in <see cref="MachineWorkflowActions.Run"/> at each tick.</summary>
    ValueTask SetBackstopAsync(bool armed, CancellationToken cancellationToken);

    /// <summary>Replaces the single wake; null cancels it. A wake is level-triggered: once armed it stays armed, fires at <see cref="MachineWake.At"/> and again every <see cref="MachineKernelOptions.RetryInterval"/> after that, until the kernel replaces it or clears it with null. A firing the kernel could not act on (a step that threw, a stop, an activation that failed) is therefore repeated, and the kernel keeps no state for it. A durable wake is a reminder due at <see cref="MachineWake.At"/> with that period, and a volatile one a periodic timer.</summary>
    ValueTask SetWakeAsync(MachineWake? wake, CancellationToken cancellationToken);
}

/// <summary>Whether this host may run the leaves of a block now.</summary>
public abstract record MachineEligibility
{
    private MachineEligibility()
    {
    }

    /// <summary>The host may run the block's leaves.</summary>
    public sealed record Eligible : MachineEligibility;

    /// <summary>This host may not run leaves now: the run belongs on another host, which the kernel answers with <see cref="MachineRunStep.Migrate"/> before it commits anything.</summary>
    public sealed record HostIneligible : MachineEligibility;

    /// <summary>The block cannot run now: its pool is down or the block is not registered. The kernel retries every <see cref="MachineKernelOptions.RetryInterval"/> and ends the run after <see cref="MachineKernelOptions.BlockUnavailableGiveUp"/>.</summary>
    public sealed record BlockUnavailable : MachineEligibility;
}

/// <summary>Asked before the kernel applies <see cref="LeafStarted"/> and before it builds a wake.</summary>
public interface IMachineRunEligibility
{
    /// <summary>Answers whether this host may run the leaves of <paramref name="blockTypeId"/> now.</summary>
    ValueTask<MachineEligibility> CheckAsync(string blockTypeId, CancellationToken cancellationToken);
}

/// <summary>Builds the root a resumed run links from.</summary>
public interface IMachineProgramSource
{
    /// <summary>The root workflow of the run <paramref name="image"/> belongs to, with the versions the image pins (see <see cref="RunImage.PinnedVersions"/>) and the source its callees load from.</summary>
    /// <exception cref="RunImageException">With <see cref="RunImageRules.ProgramMismatch"/> when a pinned version is gone, or does not compile against a complete catalogue. The kernel ends the run failed with that code.</exception>
    /// <exception cref="MachineLinkException">The root cannot be built for a reason <see cref="MachineLinkException.Code"/> names; the kernel ends the run failed with it. Every other exception leaves <see cref="MachineRunKernel.ActivateAsync(CancellationToken)"/> with nothing committed, armed or disarmed, and the run is activated again by a new kernel. A source that meets the <see cref="CompilationRules.BlockTypeUnknown"/> diagnostic while its catalogue may still be incomplete, as after a restart before every plugin is registered, throws such an exception, and the host bounds how long it goes on doing so.</exception>
    Task<MachineLinkRoot> RootForResumeAsync(RunImage image, CancellationToken cancellationToken);
}

/// <summary>What one commit changed, handed to <see cref="IMachineRunObserver"/> after the commit succeeded. For a first leaf that the start stored as started it is what the start's transaction holds.</summary>
/// <param name="Row">The run's row after the commit; the row of the grant for a first leaf that the start stored as started.</param>
/// <param name="Events">The events of the commit; none for a run that is ended by name.</param>
/// <param name="ImageSizeBytes">The size of the image the commit wrote, for the host's size warning.</param>
/// <param name="PlaceReleased">The run gave a place back.</param>
public sealed record MachineRunCommitted(MachineRunRow Row, IReadOnlyList<MachineEvent> Events, int ImageSizeBytes, bool PlaceReleased);

/// <summary>What hangs off the commits of a run: the live view, metrics, audit and the image-size warning.</summary>
public interface IMachineRunObserver
{
    /// <summary>Called after a commit succeeded, never for one that did not. A first leaf that the start stored as started is told when the kernel begins it, without a commit of its own: when the snapshot handed to the kernel was out of date, the run may have moved on, and the <see cref="MachineRunRow.Revision"/> of the row is then lower than the stored one.</summary>
    ValueTask CommittedAsync(MachineRunCommitted committed, CancellationToken cancellationToken);
}

/// <summary>What the kernel is given besides the store: the seams a host implements.</summary>
/// <param name="Store">The run store.</param>
/// <param name="Runner">The leaf runner whose <see cref="MachineLeafRunner.PolicyFor"/> builds the policy, and whose time provider is the one clock of the run.</param>
/// <param name="Leaves">Where the leaves and wakes run.</param>
/// <param name="Scheduler">The run's reminders and timers.</param>
/// <param name="Eligibility">Whether this host may run a block's leaves.</param>
/// <param name="Programs">Builds the root of a resumed run.</param>
/// <param name="Observer">Told of every commit.</param>
/// <param name="Options">The kernel's intervals; the defaults when null.</param>
public sealed record MachineRunKernelServices(
    IMachineRunStore Store, MachineLeafRunner Runner, IMachineLeafHost Leaves, IMachineWakeScheduler Scheduler, IMachineRunEligibility Eligibility,
    IMachineProgramSource Programs, IMachineRunObserver Observer, MachineKernelOptions? Options = null);

/// <summary>The kernel's intervals.</summary>
public sealed record MachineKernelOptions
{
    private readonly TimeSpan retryInterval = TimeSpan.FromMinutes(1);
    private readonly TimeSpan blockUnavailableGiveUp = TimeSpan.FromSeconds(3600);

    /// <summary>When a retry is due after a wake that may not take a place, a wake whose lookup failed, or a block that is unavailable: one minute unless set. It is also the period of the backstop the host keeps and of a wake that fired and was not replaced.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive.</exception>
    public TimeSpan RetryInterval
    {
        get => retryInterval;
        init => retryInterval = value > TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(value), value, "The retry interval is positive.");
    }

    /// <summary>How long a block may stay unavailable, from the first refused check of an activation, before the run ends <see cref="MachineRules.BlockNotRegistered"/>: 3600 seconds unless set. The count belongs to the refused node: it starts again when another node is refused, or when the run decides anything but a leaf with no delivery queued.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive.</exception>
    public TimeSpan BlockUnavailableGiveUp
    {
        get => blockUnavailableGiveUp;
        init => blockUnavailableGiveUp = value > TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(value), value, "The give-up is positive.");
    }
}
