using ReeveWorkflow.Core.Hosting;

namespace ReeveWorkflow.Machine.Kernel;

/// <summary>What <see cref="MachineWorkflowKernel"/> needs: the store and the clock the rows are stamped with.</summary>
/// <param name="Store">The run store.</param>
/// <param name="Clock">The clock; the same one the host's leaf runner reads.</param>
public sealed record MachineWorkflowKernelServices(IMachineRunStore Store, TimeProvider Clock);

/// <summary>What <see cref="MachineWorkflowKernel.StartAsync"/> or <see cref="MachineWorkflowKernel.ReconcileAsync"/> decided about a run of the workflow, and why. The host writes the audit and answers the caller of the front door from it.</summary>
public abstract record MachineWorkflowAudit
{
    private MachineWorkflowAudit()
    {
    }

    /// <summary>The run was refused its place: <paramref name="Refusal"/> says how, and <paramref name="Reason"/> why.</summary>
    public sealed record Refused(MachineRunRow Row, MachineRunRefusal Refusal, string Reason) : MachineWorkflowAudit;

    /// <summary>A Restart start that waited was deleted because a newer one took its place. The row is audit only: it holds no place and nothing runs for it, so the host cancels nothing. <paramref name="Reason"/> says why.</summary>
    public sealed record StoodAside(MachineRunRow Row, string Reason) : MachineWorkflowAudit;

    /// <summary>This call gave the run a place. <paramref name="From"/> is the state it waited in: <see cref="MachineRunState.Admitted"/> for a new start, <see cref="MachineRunState.Queued"/> or <see cref="MachineRunState.RestartPending"/> for a promoted one. A run that was running already is not named.</summary>
    public sealed record Granted(MachineRunRow Row, MachineRunState From) : MachineWorkflowAudit;

    /// <summary>The run waits for a place (Queue mode).</summary>
    public sealed record Queued(MachineRunRow Row) : MachineWorkflowAudit;

    /// <summary>The run waits until the runs in <paramref name="Superseding"/> have finished.</summary>
    public sealed record RestartPending(MachineRunRow Row, IReadOnlyList<Guid> Superseding) : MachineWorkflowAudit;
}

/// <summary>What one <see cref="MachineWorkflowKernel.ReconcileAsync"/> or <see cref="MachineWorkflowKernel.StartAsync"/> decided, and what the host does about it.</summary>
/// <param name="Run">Every row of the workflow that is running now: those granted a place by this call first, then the others in admission order. A start that did not have to wait names only its own run. The host sends Run to every one of them; sending Run to a run that is active already may be a no-op. This is what brings back a run that was lost before its first park, which holds no backstop of its own.</param>
/// <param name="Cancel">Runs that hold a place (running, or parked on a sleep) and were admitted before the newest restart that waits. Every reconcile lists them again while that restart waits, so a cancel that was lost is sent at the next tick. The host forwards each to the run's kernel, activating the run first when it has no kernel, because <see cref="MachineRunKernel.Cancel"/> before an activation answers <see cref="MachineRunSignal.Dropped"/>; the kernels apply the cancel, finish the runs and give the places back. Deleted rows are never here; they are <see cref="MachineWorkflowAudit.StoodAside"/>.</param>
/// <param name="Audit">The grants, refusals, waits and deleted starts to record.</param>
/// <param name="Backstop">Some row of the workflow is admitted, queued, restart-pending or running. The host keeps a periodic reconcile armed from before a run of the workflow is stored and for as long as this is true; false lets it disarm. It is what covers a run before its first park.</param>
public sealed record MachineWorkflowActions(
    IReadOnlyList<MachineRunRow> Run, IReadOnlyList<Guid> Cancel, IReadOnlyList<MachineWorkflowAudit> Audit, bool Backstop)
{
    /// <summary>What deciding a run, or promoting the waiting ones, threw during this call, for the host to log; empty when nothing did. The call goes on, so that the runs that are running are still in <see cref="Run"/>, and the next reconcile decides again what stayed undecided.</summary>
    public IReadOnlyList<Exception> Failures { get; init; } = [];
}

/// <summary>What <see cref="MachineWorkflowKernel.CancelAsync"/> did with a cancel request.</summary>
public abstract record MachineWorkflowCancel
{
    private MachineWorkflowCancel()
    {
    }

    /// <summary>The run held no place and was finished cancelled in the store.</summary>
    public sealed record Cancelled(MachineRunRow Row) : MachineWorkflowCancel;

    /// <summary>The run holds a place: its activation applies the cancel, so the host forwards it to <see cref="MachineRunKernel.Cancel"/>.</summary>
    public sealed record ForwardToRun(MachineRunRow Row) : MachineWorkflowCancel;

    /// <summary>The run is finished already.</summary>
    public sealed record Finished(MachineRunRow Row) : MachineWorkflowCancel;

    /// <summary>There is no such run.</summary>
    public sealed record Missing : MachineWorkflowCancel;
}

/// <summary>The decisions that belong to one workflow rather than to one run: which starts and waiting runs get a place, and which refuse. It holds no state of its own; every call reads the store, so a host may create it for each call, and the store's transaction is what makes two callers agree.</summary>
public sealed class MachineWorkflowKernel(Guid workflowId, MachineWorkflowKernelServices services)
{
    /// <summary>Starts a run that <see cref="MachineRunAdmissions.Of"/> built: stores it and decides its place in one transaction. When it has to wait for a place, the call promotes the waiting runs once and lists the runs, as <see cref="ReconcileAsync"/> does, because a place may have been given back meanwhile.
    /// The host arms the workflow's backstop before the call. The audit names the run as granted, queued, restart-pending or refused; a refused start is stored nowhere. An exception means that nothing was stored, except <see cref="MachineRunStoreRules.StartUnconfirmed"/>; what fails after the run was stored, a cancellation included, is answered in <see cref="MachineWorkflowActions.Failures"/>. <see cref="MachineWorkflowActions.Backstop"/> is true: only a reconcile finds out that nothing is left to cover.</summary>
    /// <exception cref="ArgumentException">The run belongs to another workflow.</exception>
    /// <exception cref="MachineRunStoreException">See <see cref="IMachineRunStore.StartAsync"/>.</exception>
    public async Task<MachineWorkflowActions> StartAsync(MachineRunAdmission admission, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(admission);
        if (admission.WorkflowId != workflowId)
            throw new ArgumentException($"Run {admission.ExecutionId} belongs to workflow {admission.WorkflowId}, and this kernel decides workflow {workflowId}.", nameof(admission));
        var reconciliation = new Reconciliation();
        reconciliation.Collect(admission.ExecutionId,
            await services.Store.StartAsync(admission, services.Clock.GetUtcNow(), Opening, cancellationToken).ConfigureAwait(false));
        IReadOnlyList<MachineRunRow> remaining = [];
        if (reconciliation.ReadAgain)
            await reconciliation.AttemptAsync(async () => remaining = await PromotedAsync(reconciliation, cancellationToken).ConfigureAwait(false), CancellationToken.None).ConfigureAwait(false);
        return reconciliation.Actions(remaining) with { Backstop = true };
    }

    /// <summary>Decides every admitted run of the workflow in admission order, then, if a run waits for a place or the list it read may be out of date, promotes the queued ones into the places that are free and reads the list again. A failure to decide or promote is answered in <see cref="MachineWorkflowActions.Failures"/>; a failure to list the runs throws.</summary>
    public async Task<MachineWorkflowActions> ReconcileAsync(CancellationToken cancellationToken)
    {
        var reconciliation = new Reconciliation();
        var listed = await ListAsync(cancellationToken).ConfigureAwait(false);
        await DecideAsync(listed, reconciliation, cancellationToken).ConfigureAwait(false);
        if (!reconciliation.ReadAgain && !listed.Any(Waits))
            return reconciliation.Actions(reconciliation.Applied(listed));
        return reconciliation.Actions(await PromotedAsync(reconciliation, cancellationToken).ConfigureAwait(false));
    }

    private async Task<IReadOnlyList<MachineRunRow>> PromotedAsync(Reconciliation reconciliation, CancellationToken cancellationToken)
    {
        await PromoteAsync(reconciliation, cancellationToken).ConfigureAwait(false);
        return await ListAsync(cancellationToken).ConfigureAwait(false);
    }

    private Task<IReadOnlyList<MachineRunRow>> ListAsync(CancellationToken cancellationToken) =>
        services.Store.ListUnfinishedAsync(workflowId, cancellationToken);

    private async Task DecideAsync(IReadOnlyList<MachineRunRow> listed, Reconciliation reconciliation, CancellationToken cancellationToken)
    {
        foreach (var admitted in listed.Where(row => row.State == MachineRunState.Admitted).OrderBy(row => row.AdmissionOrder))
        {
            await reconciliation.AttemptAsync(async () => reconciliation.Collect(admitted.ExecutionId,
                await services.Store.DecideAsync(admitted.ExecutionId, services.Clock.GetUtcNow(), Opening, cancellationToken).ConfigureAwait(false)),
                cancellationToken).ConfigureAwait(false);
        }
    }

    private Task PromoteAsync(Reconciliation reconciliation, CancellationToken cancellationToken) =>
        reconciliation.AttemptAsync(async () => reconciliation.Collect(
            await services.Store.PromoteAsync(workflowId, services.Clock.GetUtcNow(), Opening, cancellationToken).ConfigureAwait(false)),
            cancellationToken);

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

    private static bool Waits(MachineRunRow row) => row.State is MachineRunState.Queued or MachineRunState.RestartPending;

    private sealed class Reconciliation
    {
        private readonly List<MachineRunRow> run = [];
        private readonly List<Guid> cancel = [];
        private readonly List<MachineWorkflowAudit> audit = [];
        private readonly List<Exception> failures = [];
        private readonly Dictionary<Guid, MachineRunRow?> decided = [];

        public bool ReadAgain { get; private set; }

        public async Task AttemptAsync(Func<Task> attempt, CancellationToken cancellationToken)
        {
            try
            {
                await attempt().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                failures.Add(ex);
                ReadAgain = true;
            }
        }

        public void Collect(Guid executionId, MachineRunDecision decision)
        {
            switch (decision)
            {
                case MachineRunDecision.Granted granted:
                    decided[executionId] = granted.Row;
                    run.Add(granted.Row);
                    audit.AddRange(granted.StoodAside.Select(StoodAside));
                    audit.Add(new MachineWorkflowAudit.Granted(granted.Row, MachineRunState.Admitted));
                    break;
                case MachineRunDecision.Queued queued:
                    ReadAgain = true;
                    audit.Add(new MachineWorkflowAudit.Queued(queued.Row));
                    break;
                case MachineRunDecision.RestartPending pending:
                    ReadAgain = true;
                    audit.Add(new MachineWorkflowAudit.RestartPending(pending.Row, pending.Superseding));
                    cancel.AddRange(pending.Superseding);
                    audit.AddRange(pending.StoodAside.Select(StoodAside));
                    break;
                case MachineRunDecision.Refused refused:
                    decided[executionId] = null;
                    audit.Add(new MachineWorkflowAudit.Refused(refused.Row, refused.Refusal, refused.Reason));
                    break;
                case MachineRunDecision.AlreadyDecided or MachineRunDecision.Missing:
                    ReadAgain = true;
                    break;
                default:
                    throw new InvalidOperationException("The store answered a decision the kernel does not know.");
            }
        }

        public void Collect(MachineRunPromotion promotion)
        {
            audit.AddRange(promotion.StoodAside.Select(StoodAside));
            foreach (var promoted in promotion.Granted)
            {
                run.Add(promoted.Row);
                audit.Add(new MachineWorkflowAudit.Granted(promoted.Row, promoted.From));
            }
        }

        public IReadOnlyList<MachineRunRow> Applied(IReadOnlyList<MachineRunRow> listed) =>
            [.. listed.Select(row => decided.TryGetValue(row.ExecutionId, out var after) ? after : row).OfType<MachineRunRow>()];

        public MachineWorkflowActions Actions(IReadOnlyList<MachineRunRow> remaining)
        {
            var granted = run.Select(row => row.ExecutionId).ToHashSet();
            run.AddRange(remaining.Where(row => row.State == MachineRunState.Running && !granted.Contains(row.ExecutionId)).OrderBy(row => row.AdmissionOrder));
            if (remaining.Where(row => row.State == MachineRunState.RestartPending).Select(row => (long?)row.AdmissionOrder).Max() is { } newest)
                cancel.AddRange(remaining.Where(row => HoldsPlace(row) && row.AdmissionOrder < newest).Select(row => row.ExecutionId));
            var backstop = remaining.Any(row => row.State is MachineRunState.Admitted or MachineRunState.Queued or MachineRunState.RestartPending or MachineRunState.Running);
            return new MachineWorkflowActions(run, cancel.Distinct().ToList(), audit, backstop) { Failures = failures };
        }

        private static bool HoldsPlace(MachineRunRow row) =>
            row.State == MachineRunState.Running || row is { State: MachineRunState.Parked, ParkedKind: MachineRunParkedKind.Sleep };

        private static MachineWorkflowAudit.StoodAside StoodAside(MachineRunRow row) =>
            new(row, WorkflowSupersessionReasons.NewerTrigger);
    }
}
