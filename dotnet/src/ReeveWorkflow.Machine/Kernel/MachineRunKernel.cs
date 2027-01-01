using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;

namespace ReeveWorkflow.Machine.Kernel;

/// <summary>The loop over one run: it reads the run's row, decides, runs the leaves and wakes through the host's <see cref="IMachineLeafHost"/>, applies what they answer, and commits every change to the <see cref="IMachineRunStore"/> before it goes on. A host creates one kernel
/// for each activation of a run and only schedules and routes: every result tells it what to do next (call again, wait for a signal, move the run, deactivate it), and none asks it to judge the run's or the budget's state. Memory is a cache that <see cref="ActivateAsync(CancellationToken)"/> rebuilds from the row.
/// <para>The host calls <see cref="StepAsync"/> from one logical thread at a time and goes on while it answers <see cref="MachineRunStep.Continue"/>. The signals (<see cref="Wake"/>, <see cref="Deliver"/>, <see cref="Cancel"/>, <see cref="BeginDebug"/>, <see cref="SetBreakpoints"/>, <see cref="Command"/>) may be
/// called at any time, also while a step awaits; they await nothing, change the kernel's state under a lock and answer whether a step must be started. A step chain is active from a signal that answered <see cref="MachineRunSignal.StartStepping"/>, or an activation that answered
/// <see cref="MachineRunActivation.Step"/>, until a step answers anything but <see cref="MachineRunStep.Continue"/>; a step that would end the chain answers <see cref="MachineRunStep.Continue"/> instead when a signal arrived while it ran.</para>
/// <para>The kernel reads one clock, the leaf runner's time provider. A refusal it does not repair is a named exception, and a <see cref="MachineRunStoreException"/> or a history write exception from a commit propagates out of the step: the host logs the exception and calls <see cref="Wake"/> and steps again after <see cref="MachineKernelOptions.RetryInterval"/>, by a timer of its own: the kernel arms nothing for a step that threw. The reminders protect the stored state only, so that a lost activation is brought back: a signal that is queued lives in the kernel and arms nothing. A run holds a backstop of its own from its first park on, and before that the workflow's backstop (<see cref="MachineWorkflowActions.Backstop"/>) covers it. A duty that follows a commit (the observer, <see cref="IMachineLeafHost.ReleaseAsync"/>, the disarm) never stops the run's progress: its failures, of any type, are collected in <see cref="MachineRunStep.Failures"/> of the result for the host to log, except an <see cref="OperationCanceledException"/> while the host's stop token is cancelled, which makes the step answer <see cref="MachineRunStep.Stopped"/>. <see cref="StepAsync"/> and <see cref="ActivateAsync(CancellationToken)"/> throw only for their own failure before a result exists; after a throw from a step the kernel stays usable with its signals kept, and the host keeps the activation. A signal that answers <see cref="MachineRunSignal.Dropped"/> after a closing result means the kernel is closed, and the host discards it.</para></summary>
public sealed partial class MachineRunKernel : IDisposable
{
    internal const int WakeLookupRetries = 3;

    private enum Phase
    {
        Fresh,
        Active,
        Closed,
        Disposed,
    }

    private readonly Lock gate = new();
    private readonly Guid executionId;
    private readonly MachineRunKernelServices services;
    private readonly MachineKernelOptions options;
    private readonly MachineKernelSchedule schedule;
    private readonly CancellationTokenSource runCancel = new();
    private readonly CancellationToken runToken;
    private readonly Queue<MachineRunDelivery> deliveries = new();

    private Phase phase = Phase.Fresh;
    private bool chainActive;
    private bool stepRunning;
    private bool activating;
    private bool passNeeded;
    private bool firstLeafIsStored;
    private long? releasedRevision;
    private MachineRunRow? row;
    private MachineDebugState? debug;
    private MachineDebugOptions debugOptions = new();

    private RunImage? image;
    private byte[] imageBytes = [];
    private MachineProgram program = null!;
    private MachineBlockPolicy policy = null!;
    private MachineHistoryCursor? cursor;
    private MachineHistoryOptions? historyOptions;
    private DateTimeOffset? retryNotBefore;
    private DateTimeOffset? unavailableSince;
    private MachineNodePath? unavailableNode;
    private int lookupFailures;
    private DateTimeOffset? checkedAt;
    private bool commitUnanswered;
    private bool wakeFired;
    private bool cancelAcknowledged;
    private readonly List<Exception> failures = [];

    /// <summary>Creates the kernel of one activation of the run <paramref name="executionId"/>.</summary>
    public MachineRunKernel(Guid executionId, MachineRunKernelServices services)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(services.Store);
        ArgumentNullException.ThrowIfNull(services.Runner);
        ArgumentNullException.ThrowIfNull(services.Leaves);
        ArgumentNullException.ThrowIfNull(services.Scheduler);
        ArgumentNullException.ThrowIfNull(services.Eligibility);
        ArgumentNullException.ThrowIfNull(services.Programs);
        ArgumentNullException.ThrowIfNull(services.Observer);
        this.executionId = executionId;
        this.services = services;
        runToken = runCancel.Token;
        options = services.Options ?? new MachineKernelOptions();
        schedule = new MachineKernelSchedule(services.Scheduler);
    }

    /// <summary>Releases what the kernel holds. The host disposes a kernel it discards, once its last <see cref="ActivateAsync(CancellationToken)"/> or <see cref="StepAsync"/> call has returned. It cancels nothing and writes nothing to the store. Every signal that follows is answered as for a kernel that is not active, and a later <see cref="ActivateAsync(CancellationToken)"/> or <see cref="StepAsync"/> throws <see cref="ObjectDisposedException"/>. Calling it again does nothing.</summary>
    public void Dispose()
    {
        lock (gate)
        {
            if (phase == Phase.Disposed)
                return;
            phase = Phase.Disposed;
            chainActive = false;
            runCancel.Dispose();
        }
    }

    private void MoveTo(Phase next)
    {
        if (phase != Phase.Disposed)
            phase = next;
    }

    private MachineRunSignal CancelLeaves(MachineRunSignal accepted)
    {
        try
        {
            runCancel.Cancel();
            return accepted;
        }
        catch (ObjectDisposedException)
        {
            return MachineRunSignal.Dropped;
        }
    }

    private bool Released => releasedRevision is not null;

    private DateTimeOffset Now() => services.Runner.Clock.GetUtcNow();

    private MachineRunSignal StartOrNote()
    {
        if (chainActive || activating)
            return MachineRunSignal.Noted;
        chainActive = true;
        return MachineRunSignal.StartStepping;
    }

    /// <summary>A backstop or a wake fired, or the host repeats a step that threw: the run is decided again. The kernel cannot tell which fired. An armed wake stays armed and fires again every <see cref="MachineKernelOptions.RetryInterval"/>, so the kernel arms nothing afresh: the next step replaces the wake when the run needs another and clears it when it needs none. A step that decides before the armed wake's instant and ends idle or held sets that wake again, so a firing that came early is repeated at the instant, also when the instant passes while the step runs; because the two firings are not told apart, a backstop tick before the instant does that too, which changes nothing.</summary>
    public MachineRunSignal Wake()
    {
        lock (gate)
        {
            if (phase != Phase.Active)
                return MachineRunSignal.Dropped;
            passNeeded = true;
            wakeFired = true;
            return StartOrNote();
        }
    }

    /// <summary>An event for the wait the run is parked on. It is dropped unless the run is parked on a trigger or a recheck, <see cref="MachineRunDelivery.WaitSequence"/> is the run's current park and the key is one the wait names, so a delivery that arrives after the wake finds the run running and is dropped; a duplicate that arrives
    /// while the run is still parked is evaluated again, which is harmless. A delivery for a park newer than the kernel has seen is queued: the store committed a park that the kernel has not remembered. A step that is committing it remembers the park, and the delivery is fenced again at its turn; when a step begins and the kernel's row is still behind a queued delivery, the answer of that commit was lost, and the step answers <see cref="MachineRunStep.Lost"/> with the delivery in <see cref="MachineRunStep.Lost.Undelivered"/>. The first step after a commit that threw reads the row too, and answers <see cref="MachineRunStep.Lost"/> when the commit was stored after all. Deliveries are evaluated in the order they arrived, except that a wait that is due on the clock is resumed first, so a delivery that waited past the timeout cannot wedge the run; it is fenced out afterwards. A signal that arrives before <see cref="ActivateAsync(CancellationToken)"/> finished is dropped.</summary>
    public MachineRunSignal Deliver(MachineRunDelivery delivery)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        lock (gate)
        {
            if (phase != Phase.Active || !AdmitsDelivery(delivery))
                return MachineRunSignal.Dropped;
            deliveries.Enqueue(delivery);
            passNeeded = true;
            return StartOrNote();
        }
    }

    /// <summary>Cancels the run: the cancel reaches every leaf and every wake being built through their tokens, and the next step applies <see cref="ReeveWorkflow.Machine.Cancel"/>.</summary>
    public MachineRunSignal Cancel()
    {
        MachineRunSignal signal;
        lock (gate)
        {
            if (phase != Phase.Active)
                return MachineRunSignal.Dropped;
            cancelAcknowledged = true;
            passNeeded = true;
            signal = StartOrNote();
        }

        return CancelLeaves(signal);
    }

    /// <summary>Starts debugging the run, stopping before the nodes whose ids are <paramref name="breakpointNodeIds"/>. Nothing needs a step: the breakpoints take effect at the next decision.</summary>
    /// <exception cref="ArgumentException">An id is null or empty.</exception>
    public MachineRunSignal BeginDebug(IEnumerable<string> breakpointNodeIds, MachineDebugOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var begun = MachineDebugger.Begin(breakpointNodeIds);
        lock (gate)
        {
            if (phase != Phase.Active)
                return MachineRunSignal.Dropped;
            debug = begun;
            debugOptions = options;
            return MachineRunSignal.Noted;
        }
    }

    /// <summary>Replaces the breakpoints of a debugged run; dropped for a run that is not debugged.</summary>
    /// <exception cref="ArgumentException">An id is null or empty.</exception>
    public MachineRunSignal SetBreakpoints(IEnumerable<string> breakpointNodeIds)
    {
        ArgumentNullException.ThrowIfNull(breakpointNodeIds);
        var ids = breakpointNodeIds.ToList();
        lock (gate)
        {
            if (phase != Phase.Active || debug is not { } state)
                return MachineRunSignal.Dropped;
            debug = MachineDebugger.SetBreakpoints(state, ids);
            return MachineRunSignal.Noted;
        }
    }

    /// <summary>Applies a debugger command. <see cref="MachineDebugCommand.Kill"/> cancels the run as <see cref="Cancel"/> does. A command for a run that is not debugged or not active is <see cref="MachineDebugCommandResult.WrongState"/> and its signal is <see cref="MachineRunSignal.Dropped"/>.</summary>
    public (MachineDebugCommandResult Result, MachineRunSignal Signal) Command(MachineDebugCommand command)
    {
        MachineDebugCommandResult result;
        MachineRunSignal? cancelSignal = null;
        lock (gate)
        {
            if (phase != Phase.Active || debug is not { } state)
                return (new MachineDebugCommandResult.WrongState(MachineDebugStatus.Ended), MachineRunSignal.Dropped);
            result = MachineDebugger.Command(state, command, Now());
            switch (result)
            {
                case MachineDebugCommandResult.Applied applied:
                    debug = applied.State;
                    break;
                case MachineDebugCommandResult.CancelRun cancel:
                    debug = cancel.State;
                    cancelAcknowledged = true;
                    passNeeded = true;
                    cancelSignal = StartOrNote();
                    break;
                default:
                    return (result, MachineRunSignal.Dropped);
            }
        }

        return (result, cancelSignal is { } signal ? CancelLeaves(signal) : Pass());
    }

    private MachineRunSignal Pass()
    {
        lock (gate)
        {
            if (phase != Phase.Active)
                return MachineRunSignal.Dropped;
            passNeeded = true;
            return StartOrNote();
        }
    }

    private bool AdmitsDelivery(MachineRunDelivery delivery) => IsNewerThanTheRow(delivery) || IsFenceOpen(delivery);

    private bool IsNewerThanTheRow(MachineRunDelivery delivery) => row is { } current && delivery.WaitSequence > current.WaitSequence;

    private bool HoldsADeliveryForANewerPark()
    {
        lock (gate)
            return deliveries.Any(IsNewerThanTheRow);
    }

    private bool IsFenceOpen(MachineRunDelivery delivery) =>
        row is { State: MachineRunState.Parked, ParkedKind: MachineRunParkedKind.Trigger or MachineRunParkedKind.Recheck } parked
        && parked.WaitSequence == delivery.WaitSequence
        && image is { Pending: RunImageWaiting { Spec: var spec } }
        && NamedBy(spec, delivery.Key);

    private static bool NamedBy(RunImageWaitSpec spec, string key) => spec switch
    {
        RunImageWaitTrigger trigger => trigger.Keys.Contains(key),
        RunImageWaitRecheck recheck => recheck.Keys.Contains(key),
        _ => false,
    };

    private IReadOnlyList<MachineRunDelivery> Undelivered()
    {
        lock (gate)
            return [.. deliveries];
    }

    private MachineRunDelivery? HeadDelivery()
    {
        lock (gate)
        {
            while (deliveries.TryPeek(out var head))
            {
                if (IsFenceOpen(head))
                    return head;
                if (IsNewerThanTheRow(head))
                    return null;
                DequeueDelivery();
            }

            return null;
        }
    }

    private void DequeueDelivery()
    {
        lock (gate)
        {
            deliveries.Dequeue();
            lookupFailures = 0;
        }
    }

    private bool NeedsBackstop(MachineRunTarget target) => MachineRunTargets.HoldsBackstop(target, row!.WaitSequence > 0);

    private bool TakeWakeFired()
    {
        lock (gate)
        {
            var fired = wakeFired;
            wakeFired = false;
            return fired;
        }
    }

    private bool CancelRequested
    {
        get
        {
            lock (gate)
                return cancelAcknowledged;
        }
    }

    private bool CancelPending()
    {
        lock (gate)
            return cancelAcknowledged && image?.Ending is null;
    }

    private async Task HoldAsync(Func<Task> duty, CancellationToken stop)
    {
        try
        {
            await duty().ConfigureAwait(false);
        }
        catch (Exception ex) when (IsHeld(ex, stop))
        {
            CollectFailure(ex);
        }
    }

    private static bool IsHeld(Exception failure, CancellationToken stop) =>
        failure is not OperationCanceledException || !stop.IsCancellationRequested;

    private void CollectFailure(Exception failure)
    {
        lock (gate)
            failures.Add(failure);
    }

    private IReadOnlyList<Exception> TakeFailures()
    {
        lock (gate)
        {
            var taken = failures.ToArray();
            failures.Clear();
            return taken;
        }
    }

    private void Close()
    {
        lock (gate)
        {
            MoveTo(Phase.Closed);
            chainActive = false;
        }
    }
}
