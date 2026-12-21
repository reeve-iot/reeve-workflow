using System.Diagnostics.CodeAnalysis;
using ReeveWorkflow.Core.Hosting;

namespace ReeveWorkflow.Machine.Kernel;

/// <summary>What <see cref="MachineWorkflowKernel"/> needs: the store, the clock the rows are stamped with, and the history limits of the options the runs were admitted under.</summary>
/// <param name="Store">The run store.</param>
/// <param name="Clock">The clock; the same one the host's leaf runner reads.</param>
/// <param name="MaxRecordedSteps">The cap on the steps recorded for one run, as <see cref="MachineHistoryOptions.MaxRecordedSteps"/>.</param>
/// <param name="MaxPayloadValueBytes">The cap on one recorded payload value, as <see cref="MachineHistoryOptions.MaxPayloadValueBytes"/>.</param>
[Experimental("RWMACHINE001")]
public sealed record MachineWorkflowKernelServices(IMachineRunStore Store, TimeProvider Clock, int MaxRecordedSteps, int MaxPayloadValueBytes);

/// <summary>What a run of the workflow that <see cref="MachineWorkflowKernel.ReconcileAsync"/> decided is, and why. The host writes the audit and answers the caller of the front door from it.</summary>
[Experimental("RWMACHINE001")]
public abstract record MachineWorkflowAudit
{
    private MachineWorkflowAudit()
    {
    }

    /// <summary>The run was refused its place: <paramref name="Refusal"/> says how, and <paramref name="Reason"/> why.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record Refused(MachineRunRow Row, MachineRunRefusal Refusal, string Reason) : MachineWorkflowAudit;

    /// <summary>The run was running or parked, and gave its place up to a newer one (Single mode).</summary>
    [Experimental("RWMACHINE001")]
    public sealed record StoodAside(MachineRunRow Row) : MachineWorkflowAudit;

    /// <summary>The run waits for a place (Queue mode).</summary>
    [Experimental("RWMACHINE001")]
    public sealed record Queued(MachineRunRow Row) : MachineWorkflowAudit;

    /// <summary>The run waits until the runs in <paramref name="Superseding"/> have finished.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record RestartPending(MachineRunRow Row, IReadOnlyList<Guid> Superseding) : MachineWorkflowAudit;
}

/// <summary>What one <see cref="MachineWorkflowKernel.ReconcileAsync"/> decided, and what the host does about it.</summary>
/// <param name="Run">Rows that hold a place now and need a run activated (or woken, when they are active already).</param>
/// <param name="Cancel">Runs that stood aside: the host cancels them through their activations, which apply <see cref="Cancel"/> and finish them.</param>
/// <param name="Audit">The refusals and waits to record.</param>
/// <param name="Backstop">Some row still waits for a place, so the host keeps a periodic reconcile armed; false lets it disarm.</param>
[Experimental("RWMACHINE001")]
public sealed record MachineWorkflowActions(
    IReadOnlyList<MachineRunRow> Run, IReadOnlyList<Guid> Cancel, IReadOnlyList<MachineWorkflowAudit> Audit, bool Backstop);

/// <summary>What <see cref="MachineWorkflowKernel.CancelAsync"/> did with a cancel request.</summary>
[Experimental("RWMACHINE001")]
public abstract record MachineWorkflowCancel
{
    private MachineWorkflowCancel()
    {
    }

    /// <summary>The run held no place and was finished cancelled in the store.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record Cancelled(MachineRunRow Row) : MachineWorkflowCancel;

    /// <summary>The run holds a place: its activation applies the cancel, so the host forwards it to <see cref="MachineRunKernel.Cancel"/>.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record ForwardToRun(MachineRunRow Row) : MachineWorkflowCancel;

    /// <summary>The run is finished already.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record Finished(MachineRunRow Row) : MachineWorkflowCancel;

    /// <summary>There is no such run.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record Missing : MachineWorkflowCancel;
}

/// <summary>The decisions that belong to one workflow rather than to one run: which waiting runs get a place, and which refuse. It holds no state of its own; every call reads the store, so a host may create it for each call, and the store's transaction is what makes two callers agree.</summary>
[Experimental("RWMACHINE001")]
public sealed class MachineWorkflowKernel(Guid workflowId, MachineWorkflowKernelServices services)
{
    /// <summary>Decides every admitted run of the workflow in admission order, then promotes the queued ones into the places that are free.</summary>
    public async Task<MachineWorkflowActions> ReconcileAsync(CancellationToken cancellationToken)
    {
        var run = new List<MachineRunRow>();
        var cancel = new List<Guid>();
        var audit = new List<MachineWorkflowAudit>();
        var rows = await services.Store.ListUnfinishedAsync(workflowId, cancellationToken).ConfigureAwait(false);
        foreach (var admitted in rows.Where(row => row.State == MachineRunState.Admitted).OrderBy(row => row.AdmissionOrder))
        {
            var decision = await services.Store.DecideAsync(admitted.ExecutionId, services.Clock.GetUtcNow(), Opening, cancellationToken).ConfigureAwait(false);
            Collect(decision, run, cancel, audit);
        }

        var promotion = await services.Store.PromoteAsync(workflowId, services.Clock.GetUtcNow(), Opening, cancellationToken).ConfigureAwait(false);
        run.AddRange(promotion.Granted);
        foreach (var aside in promotion.StoodAside)
            StandAside(aside, cancel, audit);

        var waiting = await services.Store.ListUnfinishedAsync(workflowId, cancellationToken).ConfigureAwait(false);
        var backstop = waiting.Any(row => row.State is MachineRunState.Admitted or MachineRunState.Queued or MachineRunState.RestartPending);
        return new MachineWorkflowActions(run, cancel, audit, backstop);
    }

    /// <summary>Cancels the run <paramref name="executionId"/>: a run without a place finishes cancelled in the store, one with a place is the activation's to cancel.</summary>
    public async Task<MachineWorkflowCancel> CancelAsync(Guid executionId, CancellationToken cancellationToken)
    {
        var cancellation = await services.Store.CancelPendingAsync(executionId, services.Clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        return cancellation switch
        {
            MachineRunCancellation.Cancelled cancelled => new MachineWorkflowCancel.Cancelled(cancelled.Row),
            MachineRunCancellation.NotPending { Row.State: MachineRunState.Finished } finished => new MachineWorkflowCancel.Finished(finished.Row),
            MachineRunCancellation.NotPending notPending => new MachineWorkflowCancel.ForwardToRun(notPending.Row),
            _ => new MachineWorkflowCancel.Missing(),
        };
    }

    private MachineRunHistory Opening(MachineRunSnapshot snapshot) =>
        MachineRunOpenings.Open(snapshot, services.MaxRecordedSteps, services.MaxPayloadValueBytes);

    private static void Collect(MachineRunDecision decision, List<MachineRunRow> run, List<Guid> cancel, List<MachineWorkflowAudit> audit)
    {
        switch (decision)
        {
            case MachineRunDecision.Granted granted:
                run.Add(granted.Row);
                foreach (var aside in granted.StoodAside)
                    StandAside(aside, cancel, audit);
                break;
            case MachineRunDecision.Queued queued:
                audit.Add(new MachineWorkflowAudit.Queued(queued.Row));
                break;
            case MachineRunDecision.RestartPending pending:
                audit.Add(new MachineWorkflowAudit.RestartPending(pending.Row, pending.Superseding));
                foreach (var aside in pending.StoodAside)
                    StandAside(aside, cancel, audit);
                break;
            case MachineRunDecision.Refused refused:
                audit.Add(new MachineWorkflowAudit.Refused(refused.Row, refused.Refusal, refused.Reason));
                break;
            case MachineRunDecision.AlreadyDecided or MachineRunDecision.Missing:
                break;
            default:
                throw new InvalidOperationException("The store answered a decision the kernel does not know.");
        }
    }

    private static void StandAside(MachineRunRow row, List<Guid> cancel, List<MachineWorkflowAudit> audit)
    {
        cancel.Add(row.ExecutionId);
        audit.Add(new MachineWorkflowAudit.StoodAside(row));
    }
}
