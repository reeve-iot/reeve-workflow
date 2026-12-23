using ReeveWorkflow.Core.Hosting;
using MachineCancel = ReeveWorkflow.Machine.Cancel;

namespace ReeveWorkflow.Machine.Kernel;

public sealed partial class MachineRunKernel
{
    private async Task<MachineRunStep> InvokeAsync(InvokeLeaf invoke, DateTimeOffset now, CancellationToken stop)
    {
        var started = await CommitInputAsync(new LeafStarted(invoke.Node), stop).ConfigureAwait(false);
        if (started.Kind != CommitKind.Committed || started.Row is { State: MachineRunState.Finished })
            return Concluded(started);
        if (CancelRequested)
            return Continue();

        var answer = await RunLeafAsync(invoke, stop).ConfigureAwait(false);
        stop.ThrowIfCancellationRequested();
        var answered = Now();
        var applied = MachineCore.Apply(program, policy, image!, answer, answered);
        if (CancelRequested && (answer is LeafTimedOut || answer is LeafFailed && EndsOrRestartsTheRun(applied.Image)))
        {
            answer = new MachineCancel();
            applied = MachineCore.Apply(program, policy, image!, answer, answered);
        }

        return Concluded(await CommitStepAsync(applied, answered, stop).ConfigureAwait(false));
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
            return () => input ?? throw new MachineKernelException(MachineKernelRules.WakeNotAnswered,
                $"The leaf host answered nothing for the wake of '{resume.Node}', which is due ({resume.Due}). A leaf runner answers an input for a wake that is due; fix the host's IMachineLeafHost.ResumeAsync.");
        }, now, stop);

    private Task<MachineRunStep> EndSleepAsync(Advance sleepEnd, DateTimeOffset now, CancellationToken stop) =>
        WakeByHostAsync(async token =>
        {
            await services.Leaves.BeforeSleepEndsAsync(program, image!, token).ConfigureAwait(false);
            return () => sleepEnd.Input;
        }, now, stop);

    private async Task<MachineRunStep> WakeByHostAsync(Func<CancellationToken, Task<Func<MachineInput>>> askHost, DateTimeOffset now, CancellationToken stop)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(runToken, stop);
        Func<MachineInput> answered;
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
        return await AfterWakeCommitAsync(await CommitInputAsync(input, stop).ConfigureAwait(false), now, stop).ConfigureAwait(false);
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
