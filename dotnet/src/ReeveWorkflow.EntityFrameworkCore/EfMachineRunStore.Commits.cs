using Microsoft.EntityFrameworkCore;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.EntityFrameworkCore;

public sealed partial class EfMachineRunStore
{
    /// <inheritdoc />
    public async Task<MachineRunCommitResult> CommitAsync(MachineRunCommit commit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(commit);
        if (!MachineRunTransitions.KeysAreValid(commit.Target))
            throw new MachineRunStoreException(MachineRunStoreRules.WaitKeysInvalid,
                $"The commit for run {commit.ExecutionId} parks it with wait keys that are blank or repeated, a trigger park with no key, or a sleep with a key. "
                + "Collect the keys of the wait the run is in, one per distinct non-blank key, and none for a sleep.");

        if (commit.History is { } history && history.Batch.RunId != commit.ExecutionId)
            throw new MachineRunStoreException(MachineRunStoreRules.HistoryRunMismatch,
                $"The commit for run {commit.ExecutionId} carries a history batch for run {history.Batch.RunId}. Build the batch from the events of the run being committed.");

        var result = await InTransactionAsync(db => CommitInAsync(db, commit, cancellationToken), cancellationToken).ConfigureAwait(false);
        if (result is MachineRunCommitResult.Committed)
            metrics?.RecordRunImageSize(commit.Image.LongLength);
        return result;
    }

    private static async Task<MachineRunCommitResult> CommitInAsync(WorkflowDbContext db, MachineRunCommit commit, CancellationToken cancellationToken)
    {
        if ((commit.Current ?? await RowAsync(db, commit.ExecutionId, cancellationToken).ConfigureAwait(false)) is not { } current)
            return new MachineRunCommitResult.Missing();
        if (current.Revision != commit.ExpectedRevision)
            return new MachineRunCommitResult.Conflict(current);
        RefuseInvalidMove(current, commit);
        if (MachineRunTransitions.IsWake(current.State, current.ParkedKind, commit.Target)
            && !await WakeMayTakeAPlaceAsync(db, current, cancellationToken).ConfigureAwait(false))
            return await PlaceTakenAsync(db, commit, cancellationToken).ConfigureAwait(false);

        var next = Moved(current, commit);
        if (!await WriteRunAsync(db, current, next, commit, cancellationToken).ConfigureAwait(false))
            return await NotWrittenAsync(db, commit, cancellationToken).ConfigureAwait(false);
        await WriteWhatHangsOnTheRunAsync(db, current, next, commit, cancellationToken).ConfigureAwait(false);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new MachineRunCommitResult.Committed(next, MachineRunTransitions.ReleasesPlace(current.State, current.ParkedKind, commit.Target));
    }

    private static Task<MachineRunRow?> RowAsync(WorkflowDbContext db, Guid executionId, CancellationToken cancellationToken) =>
        db.Set<MachineRunEntity>().AsNoTracking().Where(run => run.ExecutionId == executionId).Select(ToRow).SingleOrDefaultAsync(cancellationToken);

    private static void RefuseInvalidMove(MachineRunRow current, MachineRunCommit commit)
    {
        if (!MachineRunTransitions.Allows(current.State, current.ParkedKind, commit.Target))
            throw new MachineRunStoreException(MachineRunStoreRules.TransitionInvalid,
                $"Run {commit.ExecutionId} is {Describe(current)} and the commit moves it to {commit.Target.GetType().Name}, which a run in that state never does. "
                + "The driver committed from a state it has not read: read the run again with FindAsync and decide from what is stored.");
        if (!commit.MayWake && MachineRunTransitions.IsWake(current.State, current.ParkedKind, commit.Target))
            throw new MachineRunStoreException(MachineRunStoreRules.TransitionInvalid,
                $"Run {commit.ExecutionId} is {Describe(current)} and the commit, which says it is no wake, moves it to {commit.Target.GetType().Name}. "
                + "Leave MachineRunCommit.MayWake true unless the run you read is running.");
    }

    private static async Task<bool> WakeMayTakeAPlaceAsync(WorkflowDbContext db, MachineRunRow run, CancellationToken cancellationToken)
    {
        var mode = await db.Workflows.AsNoTracking().Where(workflow => workflow.Id == run.WorkflowId).Select(workflow => (WorkflowMode?)workflow.Mode)
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (mode is { } known && !MachineRunBudget.WakeTakesTheBudgetLock(known))
            return true;
        return await MachineRunLocks.LockBudgetAsync(db, run.WorkflowId, cancellationToken).ConfigureAwait(false) is { } settings
            && MachineRunBudget.WakeMayTakeAPlace(settings, await OthersAsync(db, run.WorkflowId, run.ExecutionId, cancellationToken).ConfigureAwait(false));
    }

    private static async Task<MachineRunCommitResult> PlaceTakenAsync(WorkflowDbContext db, MachineRunCommit commit, CancellationToken cancellationToken) =>
        await RowAsync(db, commit.ExecutionId, cancellationToken).ConfigureAwait(false) switch
        {
            null => new MachineRunCommitResult.Missing(),
            { } stored when stored.Revision != commit.ExpectedRevision => new MachineRunCommitResult.Conflict(stored),
            { } stored => new MachineRunCommitResult.PlaceTaken(stored),
        };

    private static async Task<bool> WriteRunAsync(
        WorkflowDbContext db, MachineRunRow current, MachineRunRow next, MachineRunCommit commit, CancellationToken cancellationToken)
    {
        var run = db.Set<MachineRunEntity>()
            .Where(run => run.ExecutionId == commit.ExecutionId && run.Revision == commit.ExpectedRevision && run.State == current.State);
        if (commit.History is { } history && WorkflowHistoryWriter.WritesToAnOpenRow(history.Batch))
            run = run.Where(run => db.WorkflowExecutionLogs.Any(log => log.Id == run.ExecutionId && log.Status == WorkflowExecutionStatus.Running));
        return await run.ExecuteUpdateAsync(set =>
        {
            set.SetProperty(row => row.State, next.State)
                .SetProperty(row => row.ParkedKind, next.ParkedKind)
                .SetProperty(row => row.Outcome, next.Outcome)
                .SetProperty(row => row.Revision, next.Revision)
                .SetProperty(row => row.WaitSequence, next.WaitSequence)
                .SetProperty(row => row.FinishedAt, next.FinishedAt)
                .SetProperty(row => row.UpdatedAt, next.UpdatedAt)
                .SetProperty(row => row.Image, commit.Image);
            if (commit.History is { CursorJson: var cursor })
                set.SetProperty(row => row.HistoryCursor, cursor);
        }, cancellationToken).ConfigureAwait(false) == 1;
    }

    private static async Task<MachineRunCommitResult> NotWrittenAsync(WorkflowDbContext db, MachineRunCommit commit, CancellationToken cancellationToken)
    {
        if (await RowAsync(db, commit.ExecutionId, cancellationToken).ConfigureAwait(false) is not { } stored)
            return new MachineRunCommitResult.Missing();
        if (stored.Revision == commit.ExpectedRevision && commit.History is not null)
            await WorkflowHistoryWriter.RefuseUnlessRunningAsync(db, commit.ExecutionId, cancellationToken).ConfigureAwait(false);
        return new MachineRunCommitResult.Conflict(stored);
    }

    private static async Task WriteWhatHangsOnTheRunAsync(
        WorkflowDbContext db, MachineRunRow current, MachineRunRow next, MachineRunCommit commit, CancellationToken cancellationToken)
    {
        if (current.State == MachineRunState.Parked && commit.Target is not MachineRunTarget.Parked)
            await db.Set<MachineRunWaitEntity>().Where(wait => wait.ExecutionId == commit.ExecutionId).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        if (commit.Target is MachineRunTarget.Finished)
            await DeletePinsAsync(db, commit.ExecutionId, cancellationToken).ConfigureAwait(false);
        if (Parks(current, commit.Target) is { } parked)
            db.Set<MachineRunWaitEntity>().AddRange(parked.Keys.Select(key => new MachineRunWaitEntity
            {
                ExecutionId = commit.ExecutionId,
                WaitSequence = next.WaitSequence,
                Key = key,
            }));
        if (commit.History is { } history)
            await WorkflowHistoryWriter.StageOnRowKnownToRunAsync(db, history.Batch, cancellationToken).ConfigureAwait(false);
    }

    private static MachineRunTarget.Parked? Parks(MachineRunRow current, MachineRunTarget target) =>
        current.State == MachineRunState.Running ? target as MachineRunTarget.Parked : null;

    private static MachineRunRow Moved(MachineRunRow current, MachineRunCommit commit)
    {
        var now = commit.Now.ToUniversalTime();
        var touched = current with { Revision = current.Revision + 1, UpdatedAt = now };
        return commit.Target switch
        {
            MachineRunTarget.Finished finished => touched with { State = MachineRunState.Finished, ParkedKind = null, Outcome = finished.Outcome, FinishedAt = now },
            MachineRunTarget.Parked parked => touched with
            {
                State = MachineRunState.Parked,
                ParkedKind = parked.Kind,
                WaitSequence = Parks(current, parked) is null ? current.WaitSequence : current.WaitSequence + 1,
            },
            _ => touched with { State = MachineRunState.Running, ParkedKind = null },
        };
    }

    private static string Describe(MachineRunRow run) =>
        run.ParkedKind is { } kind ? $"{run.State}({kind})" : run.State.ToString();
}
