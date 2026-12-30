using Microsoft.EntityFrameworkCore;
using ReeveWorkflow.Core.Hosting;

namespace ReeveWorkflow.EntityFrameworkCore;

public sealed partial class EfMachineRunStore
{
    /// <inheritdoc />
    public Task<MachineRunDecision> StartAsync(
        MachineRunAdmission admission, DateTimeOffset now, Func<MachineRunSnapshot, MachineRunHistory> opening, CancellationToken cancellationToken = default) =>
        StartAsync(admission, now, opening, null, cancellationToken);

    /// <inheritdoc />
    /// <remarks>A start the book grants is one conditional insert, which stores nothing when the workflow's stamp or settings are not the book's. That start, and every other, then replaces the stamp in the same transaction, which locks the workflow's budget row, reads the runs and decides from them.</remarks>
    public async Task<MachineRunDecision> StartAsync(
        MachineRunAdmission admission, DateTimeOffset now, Func<MachineRunSnapshot, MachineRunHistory> opening, MachineWorkflowBook? book, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(opening);
        var decision = await StoredAsync(admission, () => InTransactionAsync(
            db => StartInAsync(db, admission, now, opening, book, cancellationToken), cancellationToken, fault => Unconfirmed(admission, fault)), cancellationToken).ConfigureAwait(false);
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
        WorkflowDbContext db, MachineRunAdmission admission, DateTimeOffset now, Func<MachineRunSnapshot, MachineRunHistory> opening, MachineWorkflowBook? book,
        CancellationToken cancellationToken)
    {
        var run = Undecided(admission);
        if (book is not null && Decide(book, run) is MachineRunBudgetDecision.Grant { StandAside.Count: 0 }
            && await GrantUnderAsync(db, admission, now, opening, book, cancellationToken).ConfigureAwait(false) is { } granted)
            return granted;
        if (await MachineRunBooks.ClaimAsync(db, admission.WorkflowId, cancellationToken).ConfigureAwait(false) is not { } claimed)
            throw WorkflowMissing(admission);
        var decision = Decide(claimed, run);
        if (decision is MachineRunBudgetDecision.Refuse refuse)
            return await IsStoredAsync(db, admission.ExecutionId, cancellationToken).ConfigureAwait(false)
                ? throw RunExists(admission)
                : new MachineRunDecision.Refused(run.ToRow(), refuse.Refusal, refuse.Reason) { Book = claimed };
        db.Add(run);
        return await ApplyAsync(db, run, decision, claimed, now, opening, cancellationToken).ConfigureAwait(false);
    }

    private static MachineRunBudgetDecision Decide(MachineWorkflowBook book, MachineRunEntity run) =>
        MachineRunBudget.Decide(book.Settings, run.ToBudgetRow() with { AdmissionOrder = long.MaxValue }, Others(book, run.ExecutionId));

    private static async Task<MachineRunDecision?> GrantUnderAsync(
        WorkflowDbContext db, MachineRunAdmission admission, DateTimeOffset now, Func<MachineRunSnapshot, MachineRunHistory> opening, MachineWorkflowBook book,
        CancellationToken cancellationToken)
    {
        var run = Undecided(admission);
        var history = Opened(run, now, opening);
        if (!await MachineRunBooks.InsertUnderAsync(db, book, run, cancellationToken).ConfigureAwait(false))
            return null;
        await WorkflowHistoryWriter.StageAsync(db, history.Batch, cancellationToken).ConfigureAwait(false);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        var row = run.ToRow();
        return new MachineRunDecision.Granted(row, []) { Book = book.With(row) };
    }

    private static MachineRunStoreException Unconfirmed(MachineRunAdmission admission, Exception fault) =>
        new(MachineRunStoreRules.StartUnconfirmed,
            $"The commit that starts run {admission.ExecutionId} of workflow {admission.WorkflowId} was sent and its answer was lost. The run is either stored and decided, and the next reconcile drives it, "
            + "or it is not there. Look it up with FindAsync before starting it again.", fault);

    private static async Task<MachineRunDecision> DecideInAsync(
        WorkflowDbContext db, Guid executionId, DateTimeOffset now, Func<MachineRunSnapshot, MachineRunHistory> opening, CancellationToken cancellationToken)
    {
        if (await RowAsync(db, executionId, cancellationToken).ConfigureAwait(false) is not { WorkflowId: var workflowId }
            || await MachineRunBooks.ClaimAsync(db, workflowId, cancellationToken).ConfigureAwait(false) is not { } book
            || await MachineRunLocks.LockRunAsync(db, executionId, cancellationToken).ConfigureAwait(false) is not { } run)
            return new MachineRunDecision.Missing();
        if (run.State != MachineRunState.Admitted)
            return new MachineRunDecision.AlreadyDecided(run.ToRow());

        return await ApplyAsync(db, run, MachineRunBudget.Decide(book.Settings, run.ToBudgetRow(), Others(book, executionId)), book, now, opening, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<MachineRunDecision> ApplyAsync(
        WorkflowDbContext db, MachineRunEntity run, MachineRunBudgetDecision decision, MachineWorkflowBook book, DateTimeOffset now,
        Func<MachineRunSnapshot, MachineRunHistory> opening, CancellationToken cancellationToken)
    {
        Func<MachineRunDecision> answer;
        switch (decision)
        {
            case MachineRunBudgetDecision.Grant grant:
                var displaced = await StandAsideAsync(db, grant.StandAside, cancellationToken).ConfigureAwait(false);
                await GrantAsync(db, run, now, opening, cancellationToken).ConfigureAwait(false);
                answer = () => new MachineRunDecision.Granted(run.ToRow(), displaced) { Book = After(book, displaced).With(run.ToRow()) };
                break;
            case MachineRunBudgetDecision.Queue:
                run.State = MachineRunState.Queued;
                Touch(run, now);
                answer = () => new MachineRunDecision.Queued(run.ToRow()) { Book = book.With(run.ToRow()) };
                break;
            case MachineRunBudgetDecision.PendRestart pend:
                var superseded = await StandAsideAsync(db, pend.StandAside, cancellationToken).ConfigureAwait(false);
                run.State = MachineRunState.RestartPending;
                Touch(run, now);
                answer = () => new MachineRunDecision.RestartPending(run.ToRow(), pend.Superseding, superseded) { Book = After(book, superseded).With(run.ToRow()) };
                break;
            case MachineRunBudgetDecision.Refuse refuse:
                var last = run.ToRow();
                db.Remove(run);
                answer = () => new MachineRunDecision.Refused(last, refuse.Refusal, refuse.Reason) { Book = book.Without(last.ExecutionId, last.Revision) };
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
        if (await MachineRunBooks.ClaimAsync(db, workflowId, cancellationToken).ConfigureAwait(false) is not { } book)
            return new MachineRunPromotion([], []);
        if (!book.AnyWaiting)
            return new MachineRunPromotion([], []) { Book = book };

        var candidates = await MachineRunLocks.LockPendingAsync(db, workflowId, cancellationToken).ConfigureAwait(false);
        var decision = MachineRunBudget.Promote(
            book.Settings, [.. candidates.Select(candidate => candidate.ToBudgetRow()), .. book.Runs.Select(MachineRunBudgetRow.Of).Where(run => run.HoldsPlace)]);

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
        return new MachineRunPromotion(granted, standAsideRows)
        {
            Book = granted.Aggregate(After(book, standAsideRows), (after, run) => after.With(run.Row)),
        };
    }

    private static async Task GrantAsync(
        WorkflowDbContext db, MachineRunEntity run, DateTimeOffset now, Func<MachineRunSnapshot, MachineRunHistory> opening, CancellationToken cancellationToken)
    {
        var history = Opened(run, now, opening);
        await WorkflowHistoryWriter.StageAsync(db, history.Batch, cancellationToken).ConfigureAwait(false);
    }

    private static MachineRunHistory Opened(MachineRunEntity run, DateTimeOffset now, Func<MachineRunSnapshot, MachineRunHistory> opening)
    {
        run.State = MachineRunState.Running;
        run.GrantedAt = Stored(now);
        Touch(run, now);
        var history = opening(run.ToSnapshot());
        RefuseOpening(run.ExecutionId, history);
        run.HistoryCursor = history.CursorJson;
        return history;
    }

    private static MachineWorkflowBook After(MachineWorkflowBook book, IEnumerable<MachineRunRow> gone) =>
        gone.Aggregate(book, (after, run) => after.Without(run.ExecutionId, run.Revision));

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
}
