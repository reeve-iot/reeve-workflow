using ReeveWorkflow.Core.Hosting;
using MachineCancel = ReeveWorkflow.Machine.Cancel;

namespace ReeveWorkflow.Machine.Kernel;

public sealed partial class MachineRunKernel
{
    private async Task<MachineRunStep> InvokeAsync(InvokeLeaf invoke, CancellationToken stop)
    {
        var commit = firstLeafIsStored
            ? await BeginStoredLeafAsync(invoke, stop).ConfigureAwait(false)
            : await CommitInputAsync(new LeafStarted(invoke.Node), stop).ConfigureAwait(false);
        while (commit.Kind == CommitKind.Committed && commit.Row is not { State: MachineRunState.Finished })
        {
            if (CancelRequested)
                return Continue();

            var (settled, answeredAt) = await SettleLeafAsync(invoke, stop).ConfigureAwait(false);
            if (await FollowingLeafAsync(settled.Image, stop).ConfigureAwait(false) is not { } following)
                return Concluded(await CommitStepAsync(settled, answeredAt, stop).ConfigureAwait(false));

            var startedAt = Now();
            var started = MachineCore.Apply(program, policy, settled.Image, new LeafStarted(following.Node), startedAt);
            var both = new MachineStep(started.Image, [.. settled.Events, .. started.Events]);
            commit = await CommitStepAsync(both, startedAt, stop).ConfigureAwait(false);
            invoke = following;
        }

        return Concluded(commit);
    }

    private async Task<CommitResult> BeginStoredLeafAsync(InvokeLeaf invoke, CancellationToken stop)
    {
        var step = MachineCore.Apply(program, policy, image!, new LeafStarted(invoke.Node), Now());
        MachineRunRow stored;
        lock (gate)
        {
            firstLeafIsStored = false;
            image = step.Image;
            stored = row!;
            Observe(step.Events);
        }

        await HoldAsync(async () => await services.Observer.CommittedAsync(
            new MachineRunCommitted(stored, step.Events, imageBytes.Length, false), stop).ConfigureAwait(false), stop).ConfigureAwait(false);
        return new CommitResult(CommitKind.Committed, stored);
    }

    private async Task<(MachineStep Settled, DateTimeOffset AnsweredAt)> SettleLeafAsync(InvokeLeaf invoke, CancellationToken stop)
    {
        var answer = await RunLeafAsync(invoke, stop).ConfigureAwait(false);
        stop.ThrowIfCancellationRequested();
        var answered = Now();
        var applied = MachineCore.Apply(program, policy, image!, answer, answered);
        if (CancelRequested && (answer is LeafTimedOut || answer is LeafFailed && EndsOrRestartsTheRun(applied.Image)))
            applied = MachineCore.Apply(program, policy, image!, new MachineCancel(), answered);
        return (applied, answered);
    }

    private async Task<InvokeLeaf?> FollowingLeafAsync(RunImage settled, CancellationToken stop)
    {
        if (!MayChain() || DecidedLeaf(settled) is not { } following)
            return null;
        if (!await IsEligibleNowAsync(following.BlockTypeId, stop).ConfigureAwait(false) || !MayChain())
            return null;
        unavailableSince = null;
        return following;
    }

    private async Task<bool> IsEligibleNowAsync(string blockTypeId, CancellationToken stop)
    {
        try
        {
            return await services.Eligibility.CheckAsync(blockTypeId, stop).ConfigureAwait(false) is MachineEligibility.Eligible;
        }
        catch (Exception ex) when (IsHeld(ex, stop))
        {
            CollectFailure(ex);
            return false;
        }
    }

    private InvokeLeaf? DecidedLeaf(RunImage settled)
    {
        try
        {
            return MachineCore.Decide(program, policy, settled, Now()) as InvokeLeaf;
        }
        catch (Exception ex) when (ex is MachineStepException or RunImageException)
        {
            return null;
        }
    }

    private bool MayChain()
    {
        lock (gate)
            return debug is null && !cancelAcknowledged && deliveries.Count == 0 && failures.Count == 0;
    }

    private async Task<MachineInput> RunLeafAsync(InvokeLeaf invoke, CancellationToken stop)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(runToken, stop);
        try
        {
            return await services.Leaves.RunAsync(program, image!, invoke, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested && runToken.IsCancellationRequested)
        {
            return new MachineCancel();
        }
    }

    private static bool EndsOrRestartsTheRun(RunImage settled) =>
        settled.Pending is RunImageRestarting || settled.Ending is { Kind: not RunImageEndingKind.Completed };

    private Task<MachineRunStep> ResumeAsync(ResumeLeaf resume, DateTimeOffset now, CancellationToken stop) =>
        WakeByHostAsync(async token =>
        {
            var input = await services.Leaves.ResumeAsync(program, image!, resume.Due, token).ConfigureAwait(false);
            return () => input is not null || resume.Due == MachineDue.RecheckDue
                ? input
                : throw new MachineKernelException(MachineKernelRules.WakeNotAnswered,
                    $"The leaf host answered nothing for the wake of '{resume.Node}', which is due ({resume.Due}). A leaf runner answers nothing only for a recheck; fix the host's IMachineLeafHost.ResumeAsync.");
        }, now, stop);

    private Task<MachineRunStep> EndSleepAsync(Advance sleepEnd, DateTimeOffset now, CancellationToken stop) =>
        WakeByHostAsync(async token =>
        {
            await services.Leaves.BeforeSleepEndsAsync(program, image!, token).ConfigureAwait(false);
            return () => sleepEnd.Input;
        }, now, stop);

    private async Task<MachineRunStep> WakeByHostAsync(Func<CancellationToken, Task<Func<MachineInput?>>> askHost, DateTimeOffset now, CancellationToken stop)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(runToken, stop);
        var asked = Now();
        Func<MachineInput?> answered;
        try
        {
            answered = await askHost(linked.Token).ConfigureAwait(false);
        }
        catch (MachineStepException ex) when (ex.Code == MachineRules.WakeLookupFailed)
        {
            retryNotBefore = now + options.RetryInterval;
            return await IdleAsync(null, now, stop).ConfigureAwait(false);
        }
        catch (MachineStepException ex)
        {
            return Concluded(await EndByNameAsync(MachineRunEndings.Named(ex.Code, ex.Message), stop).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested && runToken.IsCancellationRequested)
        {
            return Continue();
        }

        stop.ThrowIfCancellationRequested();
        var input = answered();
        if (CancelRequested)
            return Continue();
        if (input is null)
            return await StillWaitingAsync(asked, stop).ConfigureAwait(false);
        return await AfterWakeCommitAsync(await CommitInputAsync(input, stop).ConfigureAwait(false), now, stop).ConfigureAwait(false);
    }

    private async Task<MachineRunStep> StillWaitingAsync(DateTimeOffset asked, CancellationToken stop)
    {
        checkedAt = asked;
        await HoldAsync(async () => await services.Leaves.ReleaseAsync(stop).ConfigureAwait(false), stop).ConfigureAwait(false);
        return Continue();
    }

    private async Task<MachineRunStep> DeliverAsync(MachineRunDelivery delivery, DateTimeOffset now, CancellationToken stop)
    {
        var waiting = (RunImageWaiting)image!.Pending;
        var blockTypeId = program.LeafOf(waiting.Node.ToMachine())!.BlockTypeId;
        if (await EligibleAsync(waiting.Node.ToMachine(), blockTypeId, now, stop).ConfigureAwait(false) is { } refused)
            return refused;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(runToken, stop);
        MachineInput? input;
        try
        {
            input = await services.Leaves.DeliverAsync(
                program, image!, new MachineWakeDelivery(delivery.Key, delivery.Data, delivery.Variables), linked.Token).ConfigureAwait(false);
        }
        catch (MachineStepException ex) when (ex.Code == MachineRules.WakeLookupFailed)
        {
            return await DeliveryLookupFailedAsync(ex, now, stop).ConfigureAwait(false);
        }
        catch (MachineStepException ex)
        {
            return Concluded(await EndByNameAsync(MachineRunEndings.Named(ex.Code, ex.Message), stop).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested && runToken.IsCancellationRequested)
        {
            return Continue();
        }

        lock (gate)
            lookupFailures = 0;
        stop.ThrowIfCancellationRequested();
        if (CancelRequested)
            return Continue();
        if (input is null)
        {
            DequeueDelivery();
            return Continue();
        }

        var committed = await CommitInputAsync(input, stop).ConfigureAwait(false);
        if (committed.Kind == CommitKind.Committed)
            DequeueDelivery();
        return await AfterWakeCommitAsync(committed, now, stop).ConfigureAwait(false);
    }

    private async Task<MachineRunStep> DeliveryLookupFailedAsync(MachineStepException failure, DateTimeOffset now, CancellationToken stop)
    {
        int failures;
        lock (gate)
            failures = ++lookupFailures;
        if (failures > WakeLookupRetries)
            return Concluded(await EndByNameAsync(MachineRunEndings.Named(MachineRules.WakeLookupFailed,
                $"The wake of a delivery failed to look up what it needs {failures} times in a row: {failure.Message}"), stop).ConfigureAwait(false));
        retryNotBefore = now + options.RetryInterval;
        return await IdleAsync(null, now, stop).ConfigureAwait(false);
    }
}
