using ReeveWorkflow.Core.Hosting;
using MachineCancel = ReeveWorkflow.Machine.Cancel;

namespace ReeveWorkflow.Machine.Kernel;

public sealed partial class MachineRunKernel
{
    /// <summary>Does one unit of work for the run and says what the host does next. The unit is one of: applying the run-level cancel, evaluating the delivery at the head of the queue, or deciding and acting on what <see cref="MachineCore.Decide"/> answers. Every change is committed before the step goes on;
    /// a leaf is started and committed before it runs, and a leaf's result is applied and committed after. When the next leaf may start at once, its start is committed together with that result and the step goes on with it, so one step can run a chain of leaves; a debugger, a pending cancel, a queued delivery, a collected failure (<see cref="MachineRunStep.Failures"/>) or an eligibility answer other than <see cref="MachineEligibility.Eligible"/> ends the step after the result.</summary>
    /// <param name="hostStop">Cancelled when the host stops. Nothing more is applied then, and the step answers <see cref="MachineRunStep.Stopped"/>.</param>
    /// <exception cref="InvalidOperationException">The kernel is not active, or another step is running: the host calls <see cref="StepAsync"/> from one logical thread at a time.</exception>
    /// <exception cref="ObjectDisposedException">The kernel was disposed.</exception>
    /// <exception cref="MachineRunStoreException">A commit was refused; the host logs it, calls <see cref="Wake"/> and steps again after <see cref="MachineKernelOptions.RetryInterval"/>.</exception>
    public async Task<MachineRunStep> StepAsync(CancellationToken hostStop)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(phase == Phase.Disposed, this);
            if (phase != Phase.Active)
                throw new InvalidOperationException("The kernel is not active: activate it and call StepAsync only while it answers Step, Continue or StartStepping, and not after it ended, lost the run or stopped.");
            if (stepRunning)
                throw new InvalidOperationException("A step is running. Call StepAsync from one logical thread at a time, and again only after the last call returned.");
            stepRunning = true;
            passNeeded = false;
            releasedRevision = null;
        }

        MachineRunStep result;
        try
        {
            result = await StepCoreAsync(hostStop).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (hostStop.IsCancellationRequested)
        {
            Close();
            result = new MachineRunStep.Stopped(Undelivered(), CancelPending(), Released);
        }
        catch
        {
            lock (gate)
            {
                stepRunning = false;
                chainActive = false;
            }

            throw;
        }

        MachineRunStep chained;
        lock (gate)
        {
            stepRunning = false;
            chained = Chained(result);
        }

        return chained with { Failures = TakeFailures(), ReleasedRevision = releasedRevision };
    }

    private MachineRunStep Chained(MachineRunStep result)
    {
        switch (result)
        {
            case MachineRunStep.Continue:
                return result;
            case MachineRunStep.Idle or MachineRunStep.Held when passNeeded:
                return new MachineRunStep.Continue(Released, result.Announce);
            default:
                chainActive = false;
                return result;
        }
    }

    private MachineRunStep Continue() => new MachineRunStep.Continue(Released);

    private async Task<MachineRunStep> StepCoreAsync(CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var now = Now();
        if (retryNotBefore is { } due && now >= due)
            retryNotBefore = null;
        if (await LostToAStoredChangeAsync(stop).ConfigureAwait(false) is { } lost)
            return lost;
        if (CancelRequested && image!.Ending is null)
            return Concluded(await CommitInputAsync(new MachineCancel(), stop).ConfigureAwait(false));
        if (retryNotBefore is null && HeadDelivery() is { } delivery && !WaitIsDue(now))
            return await DeliverAsync(delivery, now, stop).ConfigureAwait(false);
        return await DecideAsync(now, stop).ConfigureAwait(false);
    }

    private async Task<MachineRunStep?> LostToAStoredChangeAsync(CancellationToken stop)
    {
        var newerPark = HoldsADeliveryForANewerPark();
        if (!newerPark && !commitUnanswered)
            return null;
        var snapshot = await services.Store.FindAsync(executionId, stop).ConfigureAwait(false);
        if (!newerPark && snapshot?.Row.Revision == row!.Revision)
        {
            commitUnanswered = false;
            return null;
        }

        Close();
        return new MachineRunStep.Lost(snapshot?.Row, Undelivered(), CancelPending(), Released);
    }

    private bool IsPaused()
    {
        lock (gate)
            return debug is { Status: MachineDebugStatus.Paused };
    }

    private MachineAction DecideCurrent(DateTimeOffset now) => MachineCore.Decide(program, policy, image!, now, checkedAt);

    private bool WaitIsDue(DateTimeOffset now)
    {
        try
        {
            return DecideCurrent(now) is ResumeLeaf;
        }
        catch (Exception ex) when (ex is MachineStepException or RunImageException)
        {
            return false;
        }
    }

    private MachineRunStep Concluded(CommitResult result) => result.Kind switch
    {
        CommitKind.Committed when result.Row is { State: MachineRunState.Finished } finished => new MachineRunStep.Ended(finished, Released),
        CommitKind.Committed => Continue(),
        CommitKind.PlaceTaken => throw new InvalidOperationException("A place-taken answer is handled where the wake is committed."),
        _ => new MachineRunStep.Lost(result.Row, Undelivered(), CancelPending(), Released),
    };

    private async Task<MachineRunStep> AfterWakeCommitAsync(CommitResult result, DateTimeOffset now, CancellationToken stop) =>
        result.Kind == CommitKind.PlaceTaken ? await IdleAsync(null, now, stop).ConfigureAwait(false) : Concluded(result);

    private async Task<MachineRunStep> DecideAsync(DateTimeOffset now, CancellationToken stop)
    {
        MachineAction action;
        try
        {
            action = DecideCurrent(now);
        }
        catch (MachineStepException ex) when (MachineRunEndings.RefusesTheImage(ex))
        {
            return Concluded(await EndByNameAsync(MachineRunEndings.Named(ex.Code, ex.Message), stop).ConfigureAwait(false));
        }
        catch (RunImageException ex)
        {
            return Concluded(await EndByNameAsync(MachineRunEndings.Named(ex.Code, ex.Message), stop).ConfigureAwait(false));
        }

        if (action is not (InvokeLeaf or ResumeLeaf) && HeadDelivery() is null)
            unavailableSince = null;
        if (retryNotBefore is not null && AsksTheLeafHost(action))
            return await IdleAsync(null, now, stop).ConfigureAwait(false);
        if (action is InvokeLeaf or ResumeLeaf)
        {
            var (node, blockTypeId) = action is InvokeLeaf toInvoke ? (toInvoke.Node, toInvoke.BlockTypeId) : (((ResumeLeaf)action).Node, ((ResumeLeaf)action).BlockTypeId);
            if (await EligibleAsync(node, blockTypeId, now, stop).ConfigureAwait(false) is { } refused)
                return refused;
        }

        switch (GateOf(action, now))
        {
            case MachineDebugGate.Paused paused:
                await ArmCurrentAsync(MachineRunTargets.Of(image!), null, paused.Pause.WakeAt, now, stop).ConfigureAwait(false);
                if (paused.IsNew)
                    lock (gate)
                        debug = debug is { Status: MachineDebugStatus.Running } running
                            ? running with { Status = MachineDebugStatus.Paused, SingleStep = false, Pause = paused.Pause }
                            : debug;
                return new MachineRunStep.Held(paused.Pause, Released, paused.IsNew ? paused.Pause : null);
            case MachineDebugGate.Abandoned:
                return Continue();
        }

        switch (action)
        {
            case Finished:
                return Concluded(await CommitEndedAsync(now, stop).ConfigureAwait(false));
            case Advance sleepEnd when WalksOnFromASleep(sleepEnd):
                return await EndSleepAsync(sleepEnd, now, stop).ConfigureAwait(false);
            case Advance advance:
                return Concluded(await CommitInputAsync(advance.Input, stop).ConfigureAwait(false));
            case InvokeLeaf invoke:
                return await InvokeAsync(invoke, stop).ConfigureAwait(false);
            case ResumeLeaf resume:
                return await ResumeAsync(resume, now, stop).ConfigureAwait(false);
            case Wait wait:
                return await IdleAsync(wait.WakeAt, now, stop).ConfigureAwait(false);
            default:
                throw new InvalidOperationException($"The core answered a {action.GetType().Name}, which the kernel does not know how to carry out.");
        }
    }

    private bool AsksTheLeafHost(MachineAction action) => action is InvokeLeaf or ResumeLeaf || action is Advance advance && WalksOnFromASleep(advance);

    private bool WalksOnFromASleep(Advance advance) => image!.Pending is RunImageWaiting && advance.Input is not RunDeadlineReached;

    private MachineDebugGate? GateOf(MachineAction action, DateTimeOffset now)
    {
        lock (gate)
        {
            if (debug is not { } state)
                return null;
            var verdict = MachineDebugger.Gate(program, image!, action, state, debugOptions, now);
            debug = verdict switch
            {
                MachineDebugGate.Proceed proceed => proceed.State,
                MachineDebugGate.Paused paused => paused.IsNew ? state : paused.State,
                MachineDebugGate.Abandoned abandoned => abandoned.State,
                _ => throw new InvalidOperationException("The debugger answered a verdict the kernel does not know."),
            };
            if (verdict is MachineDebugGate.Abandoned)
                cancelAcknowledged = true;
            return verdict;
        }
    }

    private async Task<CommitResult> CommitEndedAsync(DateTimeOffset now, CancellationToken stop)
    {
        var step = new MachineStep(image!, []);
        return await CommitStepAsync(step, now, stop).ConfigureAwait(false);
    }

    private async Task<MachineRunStep> IdleAsync(DateTimeOffset? decided, DateTimeOffset now, CancellationToken stop)
    {
        var current = image!;
        var at = decided ?? DecidedWake(current, MachineRunTargets.Of(current), now, false, checkedAt);
        var keepAlive = HeadDelivery() is not null || IsPaused() || unavailableSince is not null;
        await ArmCurrentAsync(MachineRunTargets.Of(current), at, null, now, stop).ConfigureAwait(false);
        return new MachineRunStep.Idle(Released, keepAlive);
    }

    private async Task<MachineRunStep?> EligibleAsync(MachineNodePath? node, string blockTypeId, DateTimeOffset now, CancellationToken stop)
    {
        var eligibility = await services.Eligibility.CheckAsync(blockTypeId, stop).ConfigureAwait(false);
        switch (eligibility)
        {
            case MachineEligibility.Eligible:
                unavailableSince = null;
                return CancelRequested ? Continue() : null;
            case MachineEligibility.HostIneligible:
                lock (gate)
                {
                    if (cancelAcknowledged)
                        return Continue();
                    MoveTo(Phase.Closed);
                    chainActive = false;
                    return new MachineRunStep.Migrate(Undelivered(), Released);
                }
            case MachineEligibility.BlockUnavailable:
                if (unavailableNode != node)
                    unavailableSince = null;
                unavailableNode = node;
                unavailableSince ??= now;
                if (now - unavailableSince >= options.BlockUnavailableGiveUp)
                    return Concluded(await EndByNameAsync(MachineRunEndings.Named(MachineRules.BlockNotRegistered,
                        $"The block '{blockTypeId}' has been unavailable on this host since {unavailableSince:O}, longer than the {options.BlockUnavailableGiveUp} the kernel waits. Register the block or restore its pool, and start the run again."), stop).ConfigureAwait(false));
                retryNotBefore = now + options.RetryInterval;
                return await IdleAsync(null, now, stop).ConfigureAwait(false);
            default:
                throw new InvalidOperationException("The eligibility check answered a verdict the kernel does not know.");
        }
    }
}
