using System.Diagnostics.CodeAnalysis;
using ReeveWorkflow.Core.Hosting;

namespace ReeveWorkflow.Machine.Kernel;

/// <summary>What <see cref="MachineWorkflowKernel"/> needs: the store and the clock the rows are stamped with.</summary>
/// <param name="Store">The run store.</param>
/// <param name="Clock">The clock; the same one the host's leaf runner reads.</param>
[Experimental("RWMACHINE001")]
public sealed record MachineWorkflowKernelServices(IMachineRunStore Store, TimeProvider Clock);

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

    /// <summary>A Restart start that waited was deleted because a newer one took its place. The row is audit only: it holds no place and nothing runs for it, so the host cancels nothing. <paramref name="Reason"/> says why, with the words the 1.x engine answers for the same outcome.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record StoodAside(MachineRunRow Row, string Reason) : MachineWorkflowAudit;

    /// <summary>This reconcile gave the run a place. <paramref name="From"/> is the state it waited in: <see cref="MachineRunState.Admitted"/> for a new start, <see cref="MachineRunState.Queued"/> or <see cref="MachineRunState.RestartPending"/> for a promoted one. A run that was running already is not named.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record Granted(MachineRunRow Row, MachineRunState From) : MachineWorkflowAudit;

    /// <summary>The run waits for a place (Queue mode).</summary>
    [Experimental("RWMACHINE001")]
    public sealed record Queued(MachineRunRow Row) : MachineWorkflowAudit;

    /// <summary>The run waits until the runs in <paramref name="Superseding"/> have finished.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record RestartPending(MachineRunRow Row, IReadOnlyList<Guid> Superseding) : MachineWorkflowAudit;
}

/// <summary>What one <see cref="MachineWorkflowKernel.ReconcileAsync"/> decided, and what the host does about it.</summary>
/// <param name="Run">Every row of the workflow that is running now: those granted a place by this call first, then the others in admission order. The host activates each; sending Run to a run that is active already must be a no-op, which is what makes a granted run whose activation was lost come back at the next reconcile.</param>
/// <param name="Cancel">Runs that hold a place (running, or parked on a sleep) and were admitted before the newest restart that waits. Every reconcile lists them again while that restart waits, so a cancel that was lost is sent at the next tick. The host forwards each to the run's kernel, activating the run first when it has no kernel, because <see cref="MachineRunKernel.Cancel"/> before an activation answers <see cref="MachineRunSignal.Dropped"/>; the kernels apply the cancel, finish the runs and give the places back. Deleted rows are never here; they are <see cref="MachineWorkflowAudit.StoodAside"/>.</param>
/// <param name="Audit">The grants, refusals, waits and deleted starts to record.</param>
/// <param name="Backstop">Some row of the workflow is admitted, queued, restart-pending or running, so the host keeps a periodic reconcile armed; false lets it disarm. It covers a granted run whose activation was lost.</param>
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
        audit.AddRange(promotion.StoodAside.Select(StoodAside));
        foreach (var promoted in promotion.Granted)
        {
            run.Add(promoted.Row);
            audit.Add(new MachineWorkflowAudit.Granted(promoted.Row, promoted.From));
        }

        var remaining = await services.Store.ListUnfinishedAsync(workflowId, cancellationToken).ConfigureAwait(false);
        var granted = run.Select(row => row.ExecutionId).ToHashSet();
        run.AddRange(remaining.Where(row => row.State == MachineRunState.Running && !granted.Contains(row.ExecutionId)).OrderBy(row => row.AdmissionOrder));
        if (remaining.Where(row => row.State == MachineRunState.RestartPending).Select(row => (long?)row.AdmissionOrder).Max() is { } newest)
            cancel.AddRange(remaining.Where(row => HoldsPlace(row) && row.AdmissionOrder < newest).Select(row => row.ExecutionId));
        var backstop = remaining.Any(row => row.State is MachineRunState.Admitted or MachineRunState.Queued or MachineRunState.RestartPending or MachineRunState.Running);
        return new MachineWorkflowActions(run, cancel.Distinct().ToList(), audit, backstop);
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
        MachineRunOpenings.Open(snapshot);

    private static MachineWorkflowAudit.StoodAside StoodAside(MachineRunRow row) =>
        new(row, WorkflowSupersessionReasons.NewerTrigger);

    private static bool HoldsPlace(MachineRunRow row) =>
        row.State == MachineRunState.Running || row is { State: MachineRunState.Parked, ParkedKind: MachineRunParkedKind.Sleep };

    private static void Collect(MachineRunDecision decision, List<MachineRunRow> run, List<Guid> cancel, List<MachineWorkflowAudit> audit)
    {
        switch (decision)
        {
            case MachineRunDecision.Granted granted:
                run.Add(granted.Row);
                audit.AddRange(granted.StoodAside.Select(StoodAside));
                audit.Add(new MachineWorkflowAudit.Granted(granted.Row, MachineRunState.Admitted));
                break;
            case MachineRunDecision.Queued queued:
                audit.Add(new MachineWorkflowAudit.Queued(queued.Row));
                break;
            case MachineRunDecision.RestartPending pending:
                audit.Add(new MachineWorkflowAudit.RestartPending(pending.Row, pending.Superseding));
                cancel.AddRange(pending.Superseding);
                audit.AddRange(pending.StoodAside.Select(StoodAside));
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
}
