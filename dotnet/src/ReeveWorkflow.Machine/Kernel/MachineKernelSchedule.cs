namespace ReeveWorkflow.Machine.Kernel;

internal sealed class MachineKernelSchedule(IMachineWakeScheduler scheduler)
{
    private readonly Lock sync = new();
    private bool? backstop;
    private bool wakeKnown;
    private MachineWake? wake;
    private long epoch;

    public void Forget()
    {
        lock (sync)
        {
            backstop = null;
            wakeKnown = false;
            wake = null;
            epoch++;
        }
    }

    public async ValueTask ArmAsync(bool wantBackstop, MachineWake? wantWake, CancellationToken cancellationToken)
    {
        if (wantBackstop && Backstop() != true)
        {
            var seen = Epoch();
            await scheduler.SetBackstopAsync(true, cancellationToken).ConfigureAwait(false);
            RecordBackstop(true, seen);
        }

        if (wantWake is not null && !IsArmed(wantWake))
            await SetWakeAsync(wantWake, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisarmAsync(bool wantBackstop, MachineWake? wantWake, CancellationToken cancellationToken)
    {
        if (!wantBackstop && Backstop() != false)
        {
            var seen = Epoch();
            await scheduler.SetBackstopAsync(false, cancellationToken).ConfigureAwait(false);
            RecordBackstop(false, seen);
        }

        if (wantWake is null && !IsArmed(null))
            await SetWakeAsync(null, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask SetWakeAsync(MachineWake? next, CancellationToken cancellationToken)
    {
        var seen = Epoch();
        await scheduler.SetWakeAsync(next, cancellationToken).ConfigureAwait(false);
        lock (sync)
        {
            if (epoch != seen)
                return;
            wake = next;
            wakeKnown = true;
        }
    }

    private bool? Backstop()
    {
        lock (sync)
            return backstop;
    }

    private long Epoch()
    {
        lock (sync)
            return epoch;
    }

    private bool IsArmed(MachineWake? wanted)
    {
        lock (sync)
            return wakeKnown && wake == wanted;
    }

    private void RecordBackstop(bool armed, long seen)
    {
        lock (sync)
        {
            if (epoch == seen)
                backstop = armed;
        }
    }
}
