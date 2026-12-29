namespace ReeveWorkflow.Machine.Kernel;

internal sealed class MachineKernelSchedule(IMachineWakeScheduler scheduler)
{
    private readonly Lock sync = new();
    private bool? backstop;
    private bool wakeKnown;
    private MachineWake? wake;

    public void AssumeNothingArmed()
    {
        lock (sync)
        {
            backstop = false;
            wake = null;
            wakeKnown = true;
        }
    }

    public async ValueTask ArmAsync(bool wantBackstop, MachineWake? wantWake, CancellationToken cancellationToken, bool resetWake = false)
    {
        if (wantBackstop && Backstop() != true)
        {
            await scheduler.SetBackstopAsync(true, cancellationToken).ConfigureAwait(false);
            lock (sync)
                backstop = true;
        }

        if (wantWake is not null && (resetWake || !IsArmed(wantWake)))
            await SetWakeAsync(wantWake, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisarmAsync(bool wantBackstop, MachineWake? wantWake, CancellationToken cancellationToken)
    {
        if (!wantBackstop && Backstop() != false)
        {
            await scheduler.SetBackstopAsync(false, cancellationToken).ConfigureAwait(false);
            lock (sync)
                backstop = false;
        }

        if (wantWake is null && !IsArmed(null))
            await SetWakeAsync(null, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask SetWakeAsync(MachineWake? next, CancellationToken cancellationToken)
    {
        await scheduler.SetWakeAsync(next, cancellationToken).ConfigureAwait(false);
        lock (sync)
        {
            wake = next;
            wakeKnown = true;
        }
    }

    private bool? Backstop()
    {
        lock (sync)
            return backstop;
    }

    private bool IsArmed(MachineWake? wanted)
    {
        lock (sync)
            return wakeKnown && wake == wanted;
    }
}
