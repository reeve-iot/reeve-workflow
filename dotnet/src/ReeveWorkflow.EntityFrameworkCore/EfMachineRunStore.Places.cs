using Microsoft.EntityFrameworkCore;
using ReeveWorkflow.Core.Hosting;

namespace ReeveWorkflow.EntityFrameworkCore;

public sealed partial class EfMachineRunStore
{
    /// <inheritdoc />
    public async Task<MachineRunDecision> StartAsync(
        MachineRunAdmission admission, DateTimeOffset now, Func<MachineRunSnapshot, MachineRunHistory> opening, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(opening);
        var decision = await StoredAsync(admission, () => InTransactionAsync(
            db => StartInAsync(db, admission, now, opening, cancellationToken), cancellationToken, fault => Unconfirmed(admission, fault)), cancellationToken).ConfigureAwait(false);
        if (decision is not MachineRunDecision.Refused)
            metrics?.RecordRunImageSize(admission.Image.LongLength);
        return decision;
    }

    /// <inheritdoc />
    public async Task<MachineRunDecision> DecideAsync(
        Guid executionId, DateTimeOffset now, Func<MachineRunSnapshot, MachineRunHistory> opening, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(opening);
        return await InTransactionAsync(db => DecideInAsync(db, executionId, now, opening, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<MachineRunPromotion> PromoteAsync(
        Guid workflowId, DateTimeOffset now, Func<MachineRunSnapshot, MachineRunHistory> opening, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(opening);
        return await InTransactionAsync(db => PromoteInAsync(db, workflowId, now, opening, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    private static async Task<MachineRunDecision> StartInAsync(
        WorkflowDbContext db, MachineRunAdmission admission, DateTimeOffset now, Func<MachineRunSnapshot, MachineRunHistory> opening, CancellationToken cancellationToken)
    {
        if (await MachineRunLocks.LockBudgetAsync(db, admission.WorkflowId, cancellationToken).ConfigureAwait(false) is not { } settings)
            throw WorkflowMissing(admission);
        var others = await OthersAsync(db, admission.WorkflowId, admission.ExecutionId, cancellationToken).ConfigureAwait(false);
        var run = Undecided(admission);
        var decision = MachineRunBudget.Decide(settings, run.ToBudgetRow() with { AdmissionOrder = long.MaxValue }, others);
        if (decision is MachineRunBudgetDecision.Refuse refuse)
            return await IsStoredAsync(db, admission.ExecutionId, cancellationToken).ConfigureAwait(false)
                ? throw RunExists(admission)
                : new MachineRunDecision.Refused(run.ToRow(), refuse.Refusal, refuse.Reason);
        AddWithPins(db, run, admission);
        return await ApplyAsync(db, run, decision, now, opening, cancellationToken).ConfigureAwait(false);
    }

    private static MachineRunStoreException Unconfirmed(MachineRunAdmission admission, Exception fault) =>
        new(MachineRunStoreRules.StartUnconfirmed,
            $"The commit that starts run {admission.ExecutionId} of workflow {admission.WorkflowId} was sent and its answer was lost. The run is either stored and decided, and the next reconcile drives it, "
            + "or it is not there. Look it up with FindAsync before starting it again.", fault);

    private static async Task<MachineRunDecision> DecideInAsync(
        WorkflowDbContext db, Guid executionId, DateTimeOffset now, Func<MachineRunSnapshot, MachineRunHistory> opening, CancellationToken cancellationToken)
    {
        if (await RowAsync(db, executionId, cancellationToken).ConfigureAwait(false) is not { WorkflowId: var workflowId }
            || await MachineRunLocks.LockBudgetAsync(db, workflowId, cancellationToken).ConfigureAwait(false) is not { } settings
            || await MachineRunLocks.LockRunAsync(db, executionId, cancellationToken).ConfigureAwait(false) is not { } run)
            return new MachineRunDecision.Missing();
        if (run.State != MachineRunState.Admitted)
            return new MachineRunDecision.AlreadyDecided(run.ToRow());

        var others = await OthersAsync(db, workflowId, executionId, cancellationToken).ConfigureAwait(false);
        return await ApplyAsync(db, run, MachineRunBudget.Decide(settings, run.ToBudgetRow(), others), now, opening, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<MachineRunDecision> ApplyAsync(
        WorkflowDbContext db, MachineRunEntity run, MachineRunBudgetDecision decision, DateTimeOffset now,
        Func<MachineRunSnapshot, MachineRunHistory> opening, CancellationToken cancellationToken)
    {
        Func<MachineRunDecision> answer;
        switch (decision)
        {
            case MachineRunBudgetDecision.Grant grant:
                var displaced = await StandAsideAsync(db, grant.StandAside, cancellationToken).ConfigureAwait(false);
                await GrantAsync(db, run, now, opening, cancellationToken).ConfigureAwait(false);
                answer = () => new MachineRunDecision.Granted(run.ToRow(), displaced);
                break;
            case MachineRunBudgetDecision.Queue:
                run.State = MachineRunState.Queued;
                Touch(run, now);
                answer = () => new MachineRunDecision.Queued(run.ToRow());
                break;
            case MachineRunBudgetDecision.PendRestart pend:
                var superseded = await StandAsideAsync(db, pend.StandAside, cancellationToken).ConfigureAwait(false);
                run.State = MachineRunState.RestartPending;
                Touch(run, now);
                answer = () => new MachineRunDecision.RestartPending(run.ToRow(), pend.Superseding, superseded);
                break;
            case MachineRunBudgetDecision.Refuse refuse:
                var last = run.ToRow();
                db.Remove(run);
                answer = () => new MachineRunDecision.Refused(last, refuse.Refusal, refuse.Reason);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(decision), decision, "The budget answered with a decision the store does not know.");
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return answer();
    }

    private static async Task<MachineRunPromotion> PromoteInAsync(
        WorkflowDbContext db, Guid workflowId, DateTimeOffset now, Func<MachineRunSnapshot, MachineRunHistory> opening, CancellationToken cancellationToken)
    {
        if (await MachineRunLocks.LockBudgetAsync(db, workflowId, cancellationToken).ConfigureAwait(false) is not { } settings)
            return new MachineRunPromotion([], []);

        var candidates = await MachineRunLocks.LockPendingAsync(db, workflowId, cancellationToken).ConfigureAwait(false);
        var holders = await HoldersAsync(db, workflowId, cancellationToken).ConfigureAwait(false);
        var decision = MachineRunBudget.Promote(settings, [.. candidates.Select(candidate => candidate.ToBudgetRow()), .. holders]);

        var standAside = candidates.Where(candidate => decision.StandAside.Contains(candidate.ExecutionId)).ToList();
        var standAsideRows = standAside.Select(candidate => candidate.ToRow()).ToList();
        db.RemoveRange(standAside);
        var granted = new List<MachineRunGranted>();
        foreach (var run in candidates.Where(candidate => decision.Grant.Contains(candidate.ExecutionId)))
        {
            var from = run.State;
            await GrantAsync(db, run, now, opening, cancellationToken).ConfigureAwait(false);
            granted.Add(new MachineRunGranted(run.ToRow(), from));
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new MachineRunPromotion(granted, standAsideRows);
    }

    private static async Task GrantAsync(
        WorkflowDbContext db, MachineRunEntity run, DateTimeOffset now, Func<MachineRunSnapshot, MachineRunHistory> opening, CancellationToken cancellationToken)
    {
        run.State = MachineRunState.Running;
        run.GrantedAt = Stored(now);
        Touch(run, now);
        var history = opening(run.ToSnapshot());
        RefuseOpening(run.ExecutionId, history);
        await WorkflowHistoryWriter.StageAsync(db, history.Batch, cancellationToken).ConfigureAwait(false);
        run.HistoryCursor = history.CursorJson;
    }

    private static void RefuseOpening(Guid executionId, MachineRunHistory history)
    {
        if (history.Batch.RunId != executionId)
            throw new MachineRunStoreException(MachineRunStoreRules.HistoryRunMismatch,
                $"The opening for run {executionId} returned a history batch for run {history.Batch.RunId}. Build the batch from the snapshot the store passed in.");
        if (history.Batch.Opened is null)
            throw new MachineRunStoreException(MachineRunStoreRules.OpeningNotOpened,
                $"The opening for run {executionId} returned a batch that opens no history row, and the run was just granted. The first batch of a run carries its row.");
    }

    private static async Task<List<MachineRunRow>> StandAsideAsync(WorkflowDbContext db, IReadOnlyList<Guid> ids, CancellationToken cancellationToken)
    {
        var locked = (await MachineRunLocks.LockRunsAsync(db, ids, cancellationToken).ConfigureAwait(false))
            .Where(run => run.State == MachineRunState.RestartPending).ToList();
        var rows = locked.Select(run => run.ToRow()).ToList();
        db.RemoveRange(locked);
        return rows;
    }

    private static async Task<List<MachineRunBudgetRow>> HoldersAsync(WorkflowDbContext db, Guid workflowId, CancellationToken cancellationToken) =>
        await db.Set<MachineRunEntity>().AsNoTracking()
            .Where(run => run.WorkflowId == workflowId
                && (run.State == MachineRunState.Running || (run.State == MachineRunState.Parked && run.ParkedKind == MachineRunParkedKind.Sleep)))
            .Select(run => new MachineRunBudgetRow(run.ExecutionId, run.State, run.ParkedKind, run.AdmissionOrder))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
}
