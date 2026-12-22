#pragma warning disable RWMACHINE001

using Microsoft.EntityFrameworkCore;
using ReeveWorkflow.Core.Hosting;

namespace ReeveWorkflow.EntityFrameworkCore;

public sealed partial class EfMachineRunStore
{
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

    private static async Task<MachineRunDecision> DecideInAsync(
        WorkflowDbContext db, Guid executionId, DateTimeOffset now, Func<MachineRunSnapshot, MachineRunHistory> opening, CancellationToken cancellationToken)
    {
        var workflowId = await db.Set<MachineRunEntity>().AsNoTracking()
            .Where(run => run.ExecutionId == executionId).Select(run => (Guid?)run.WorkflowId)
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (workflowId is not { } workflow)
            return new MachineRunDecision.Missing();

        await MachineRunLocks.LockBudgetAsync(db, workflow, cancellationToken).ConfigureAwait(false);
        if (await MachineRunLocks.LockRunAsync(db, executionId, cancellationToken).ConfigureAwait(false) is not { } run)
            return new MachineRunDecision.Missing();
        if (run.State != MachineRunState.Admitted)
            return new MachineRunDecision.AlreadyDecided(run.ToRow());

        var settings = await SettingsAsync(db, workflow, cancellationToken).ConfigureAwait(false);
        var others = await OthersAsync(db, workflow, executionId, cancellationToken).ConfigureAwait(false);
        var decision = MachineRunBudget.Decide(settings, run.ToBudgetRow(), others);
        var result = await ApplyAsync(db, run, decision, now, opening, cancellationToken).ConfigureAwait(false);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    private static async Task<MachineRunDecision> ApplyAsync(
        WorkflowDbContext db, MachineRunEntity run, MachineRunBudgetDecision decision, DateTimeOffset now,
        Func<MachineRunSnapshot, MachineRunHistory> opening, CancellationToken cancellationToken)
    {
        switch (decision)
        {
            case MachineRunBudgetDecision.Grant grant:
                var standAside = await StandAsideAsync(db, grant.StandAside, cancellationToken).ConfigureAwait(false);
                await GrantAsync(db, run, now, opening, cancellationToken).ConfigureAwait(false);
                return new MachineRunDecision.Granted(run.ToRow(), standAside);
            case MachineRunBudgetDecision.Queue:
                run.State = MachineRunState.Queued;
                Touch(run, now);
                return new MachineRunDecision.Queued(run.ToRow());
            case MachineRunBudgetDecision.PendRestart pend:
                var superseded = await StandAsideAsync(db, pend.StandAside, cancellationToken).ConfigureAwait(false);
                run.State = MachineRunState.RestartPending;
                Touch(run, now);
                return new MachineRunDecision.RestartPending(run.ToRow(), pend.Superseding, superseded);
            case MachineRunBudgetDecision.Refuse refuse:
                var last = run.ToRow();
                db.Remove(run);
                return new MachineRunDecision.Refused(last, refuse.Refusal, refuse.Reason);
            default:
                throw new ArgumentOutOfRangeException(nameof(decision), decision, "The budget answered with a decision the store does not know.");
        }
    }

    private static async Task<MachineRunPromotion> PromoteInAsync(
        WorkflowDbContext db, Guid workflowId, DateTimeOffset now, Func<MachineRunSnapshot, MachineRunHistory> opening, CancellationToken cancellationToken)
    {
        if (!await db.Workflows.AnyAsync(workflow => workflow.Id == workflowId, cancellationToken).ConfigureAwait(false))
            return new MachineRunPromotion([], []);

        await MachineRunLocks.LockBudgetAsync(db, workflowId, cancellationToken).ConfigureAwait(false);
        var settings = await SettingsAsync(db, workflowId, cancellationToken).ConfigureAwait(false);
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
        run.GrantedAt = now.ToUniversalTime();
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
