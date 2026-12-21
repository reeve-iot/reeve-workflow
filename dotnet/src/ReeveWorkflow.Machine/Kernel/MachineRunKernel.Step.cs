using ReeveWorkflow.Core.Hosting;
using MachineCancel = ReeveWorkflow.Machine.Cancel;

namespace ReeveWorkflow.Machine.Kernel;

public sealed partial class MachineRunKernel
{
    /// <summary>Does one unit of work for the run and says what the host does next. The unit is one of: applying the run-level cancel, evaluating the delivery at the head of the queue, or deciding and acting on what <see cref="MachineCore.Decide"/> answers. Every change is committed before the step goes on;
    /// a leaf is started and committed before it runs, and a leaf's result is applied and committed after.</summary>
    /// <param name="hostStop">Cancelled when the host stops. Nothing more is applied then, and the step answers <see cref="MachineRunStep.Stopped"/>.</param>
    /// <exception cref="InvalidOperationException">The kernel is not active, or another step is running: the host calls <see cref="StepAsync"/> from one logical thread at a time.</exception>
    /// <exception cref="MachineRunStoreException">A commit was refused; the kernel arms the retry wake and the host logs it.</exception>
    public async Task<MachineRunStep> StepAsync(CancellationToken hostStop)
    {
        lock (gate)
        {
            if (phase != Phase.Active)
                throw new InvalidOperationException("The kernel is not active: activate it and call StepAsync only while it answers Step, Continue or StartStepping, and not after it ended, lost the run or stopped.");
            if (stepRunning)
                throw new InvalidOperationException("A step is running. Call StepAsync from one logical thread at a time, and again only after the last call returned.");
            stepRunning = true;
            passNeeded = false;
            promote = false;
        }

        MachineRunStep result;
        try
        {
            result = await StepCoreAsync(hostStop).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (hostStop.IsCancellationRequested)
        {
            Close();
            result = new MachineRunStep.Stopped(Undelivered(), promote);
        }
        catch
        {
            lock (gate)
            {
                stepRunning = false;
                chainActive = false;
            }

            await ArmRetryAfterFailureAsync().ConfigureAwait(false);
            throw;
        }

        lock (gate)
        {
            stepRunning = false;
            return Chained(result);
        }
    }

    private MachineRunStep Chained(MachineRunStep result)
    {
        switch (result)
        {
            case MachineRunStep.Continue:
                return result;
            case MachineRunStep.Idle or MachineRunStep.Held when passNeeded:
                pauseUnannounced |= result is MachineRunStep.Held { IsNew: true };
                return new MachineRunStep.Continue(promote);
            default:
                chainActive = false;
                return result;
        }
    }

    private async Task ArmRetryAfterFailureAsync()
    {
        var current = image!;
        var target = MachineRunTargets.Of(current);
        await ArmCurrentAsync(target, Now() + options.RetryInterval, null, CancellationToken.None).ConfigureAwait(false);
    }

    private bool TakeUnannouncedPause()
    {
        lock (gate)
        {
            var unannounced = pauseUnannounced;
            pauseUnannounced = false;
            return unannounced;
        }
    }

    private MachineRunStep Continue() => new MachineRunStep.Continue(promote);

    private async Task<MachineRunStep> StepCoreAsync(CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var now = Now();
        if (retryNotBefore is { } due && now >= due)
            retryNotBefore = null;
        if (runCancel.IsCancellationRequested && image!.Ending is null)
            return Concluded(await CommitInputAsync(new MachineCancel(), stop).ConfigureAwait(false));
        if (retryNotBefore is null && HeadDelivery() is { } delivery)
            return await DeliverAsync(delivery, now, stop).ConfigureAwait(false);
        return await DecideAsync(now, stop).ConfigureAwait(false);
    }

    private MachineRunStep Concluded(CommitResult result) => result.Kind switch
    {
        CommitKind.Committed when result.Row is { State: MachineRunState.Finished } finished => new MachineRunStep.Ended(finished, promote),
        CommitKind.Committed => Continue(),
        CommitKind.PlaceTaken => throw new InvalidOperationException("A place-taken answer is handled where the wake is committed."),
        _ => new MachineRunStep.Lost(result.Row, Undelivered(), promote),
    };

    private async Task<MachineRunStep> AfterWakeCommitAsync(CommitResult result, CancellationToken stop) =>
        result.Kind == CommitKind.PlaceTaken ? await IdleAsync(null, stop).ConfigureAwait(false) : Concluded(result);

    private async Task<MachineRunStep> DecideAsync(DateTimeOffset now, CancellationToken stop)
    {
        MachineAction action;
        try
        {
            action = MachineCore.Decide(program, policy, image!, now);
        }
        catch (MachineStepException ex) when (MachineRunEndings.RefusesTheImage(ex))
        {
            return Concluded(await EndByNameAsync(MachineRunEndings.Named(ex.Code, ex.Message), stop).ConfigureAwait(false));
        }
        catch (RunImageException ex)
        {
            return Concluded(await EndByNameAsync(MachineRunEndings.Named(ex.Code, ex.Message), stop).ConfigureAwait(false));
        }

        switch (GateOf(action, now))
        {
            case MachineDebugGate.Paused paused:
                await ArmCurrentAsync(MachineRunTargets.Of(image!), null, paused.Pause.WakeAt, stop).ConfigureAwait(false);
                return new MachineRunStep.Held(paused.Pause, paused.IsNew || TakeUnannouncedPause(), promote);
            case MachineDebugGate.Abandoned:
                return Concluded(await CommitInputAsync(new MachineCancel(), stop).ConfigureAwait(false));
        }

        switch (action)
        {
            case Finished:
                return Concluded(await CommitEndedAsync(now, stop).ConfigureAwait(false));
            case Advance advance:
                return Concluded(await CommitInputAsync(advance.Input, stop).ConfigureAwait(false));
            case InvokeLeaf invoke:
                return await InvokeAsync(invoke, now, stop).ConfigureAwait(false);
            case ResumeLeaf resume:
                return await ResumeAsync(resume, now, stop).ConfigureAwait(false);
            case Wait wait:
                return await IdleAsync(wait.WakeAt, stop).ConfigureAwait(false);
            default:
                throw new InvalidOperationException($"The core answered a {action.GetType().Name}, which the kernel does not know how to carry out.");
        }
    }

    private MachineDebugGate? GateOf(MachineAction action, DateTimeOffset now)
    {
        lock (gate)
        {
            if (debug is not { } state)
                return null;
            if (action is InvokeLeaf invoke && gated == GateKey.Of(invoke))
                return null;
            var verdict = MachineDebugger.Gate(program, image!, action, state, debugOptions, now);
            debug = verdict switch
            {
                MachineDebugGate.Proceed proceed => proceed.State,
                MachineDebugGate.Paused paused => paused.State,
                MachineDebugGate.Abandoned abandoned => abandoned.State,
                _ => throw new InvalidOperationException("The debugger answered a verdict the kernel does not know."),
            };
            gated = verdict is MachineDebugGate.Proceed && action is InvokeLeaf proceeding ? GateKey.Of(proceeding) : null;
            return verdict;
        }
    }

    private async Task<CommitResult> CommitEndedAsync(DateTimeOffset now, CancellationToken stop)
    {
        var step = new MachineStep(image!, []);
        return await CommitStepAsync(step, now, stop).ConfigureAwait(false);
    }

    private async Task<MachineRunStep> IdleAsync(DateTimeOffset? decided, CancellationToken stop)
    {
        var current = image!;
        var at = decided ?? DecidedWake(current, MachineRunTargets.Of(current), Now(), false);
        lock (gate)
            gated = null;
        await ArmCurrentAsync(MachineRunTargets.Of(current), at, null, stop).ConfigureAwait(false);
        return new MachineRunStep.Idle(promote, HeadDelivery() is not null);
    }

    private async Task<MachineRunStep?> EligibleAsync(string blockTypeId, DateTimeOffset now, CancellationToken stop)
    {
        var eligibility = await services.Eligibility.CheckAsync(blockTypeId, stop).ConfigureAwait(false);
        switch (eligibility)
        {
            case MachineEligibility.Eligible:
                unavailableSince = null;
                return runCancel.IsCancellationRequested ? Continue() : null;
            case MachineEligibility.HostIneligible when runCancel.IsCancellationRequested:
                return Continue();
            case MachineEligibility.HostIneligible:
                Close();
                return new MachineRunStep.Migrate(Undelivered(), promote);
            case MachineEligibility.BlockUnavailable:
                unavailableSince ??= now;
                if (now - unavailableSince >= options.BlockUnavailableGiveUp)
                    return Concluded(await EndByNameAsync(MachineRunEndings.Named(MachineRules.BlockNotRegistered,
                        $"The block '{blockTypeId}' has been unavailable on this host since {unavailableSince:O}, longer than the {options.BlockUnavailableGiveUp} the kernel waits. Register the block or restore its pool, and start the run again."), stop).ConfigureAwait(false));
                retryNotBefore = now + options.RetryInterval;
                return await IdleAsync(null, stop).ConfigureAwait(false);
            default:
                throw new InvalidOperationException("The eligibility check answered a verdict the kernel does not know.");
        }
    }
}
