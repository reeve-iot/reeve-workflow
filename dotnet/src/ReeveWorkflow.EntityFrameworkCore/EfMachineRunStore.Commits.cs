using Microsoft.EntityFrameworkCore;
using ReeveWorkflow.Core.Hosting;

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
        MachineRunBudgetSettings? wake = null;
        if (commit.MayWake)
        {
            var head = await db.Set<MachineRunEntity>().AsNoTracking()
                .Where(run => run.ExecutionId == commit.ExecutionId)
                .Select(ToRow)
                .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (head is null)
                return new MachineRunCommitResult.Missing();
            if (head.Revision != commit.ExpectedRevision)
                return new MachineRunCommitResult.Conflict(head);
            if (MachineRunTransitions.IsWake(head.State, head.ParkedKind, commit.Target))
                wake = await WakeBudgetAsync(db, head.WorkflowId, cancellationToken).ConfigureAwait(false);
        }

        if (await MachineRunLocks.LockRunAsync(db, commit.ExecutionId, cancellationToken).ConfigureAwait(false) is not { } run)
            return new MachineRunCommitResult.Missing();
        if (run.Revision != commit.ExpectedRevision)
            return new MachineRunCommitResult.Conflict(run.ToRow());
        if (!MachineRunTransitions.Allows(run.State, run.ParkedKind, commit.Target))
            throw new MachineRunStoreException(MachineRunStoreRules.TransitionInvalid,
                $"Run {commit.ExecutionId} is {Describe(run)} and the commit moves it to {commit.Target.GetType().Name}, which a run in that state never does. "
                + "The driver committed from a state it has not read: read the run again with FindAsync and decide from what is stored.");
        if (!commit.MayWake && MachineRunTransitions.IsWake(run.State, run.ParkedKind, commit.Target))
            throw new MachineRunStoreException(MachineRunStoreRules.TransitionInvalid,
                $"Run {commit.ExecutionId} is {Describe(run)} and the commit, which says it is no wake, moves it to {commit.Target.GetType().Name}. "
                + "Leave MachineRunCommit.MayWake true unless the run you read is running.");
        if (wake is { } budget && !await WakeMayTakeAPlaceAsync(db, budget, run, cancellationToken).ConfigureAwait(false))
            return new MachineRunCommitResult.PlaceTaken(run.ToRow());

        var released = MachineRunTransitions.ReleasesPlace(run.State, run.ParkedKind, commit.Target);
        await WriteAsync(db, run, commit, cancellationToken).ConfigureAwait(false);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new MachineRunCommitResult.Committed(run.ToRow(), released);
    }

    private static async Task<MachineRunBudgetSettings?> WakeBudgetAsync(WorkflowDbContext db, Guid workflowId, CancellationToken cancellationToken)
    {
        var settings = await SettingsAsync(db, workflowId, cancellationToken).ConfigureAwait(false);
        if (!MachineRunBudget.WakeTakesTheBudgetLock(settings.Mode))
            return null;
        await MachineRunLocks.LockBudgetAsync(db, workflowId, cancellationToken).ConfigureAwait(false);
        return settings;
    }

    private static async Task<bool> WakeMayTakeAPlaceAsync(
        WorkflowDbContext db, MachineRunBudgetSettings settings, MachineRunEntity run, CancellationToken cancellationToken) =>
        MachineRunBudget.WakeMayTakeAPlace(settings, await OthersAsync(db, run.WorkflowId, run.ExecutionId, cancellationToken).ConfigureAwait(false));

    private static async Task WriteAsync(WorkflowDbContext db, MachineRunEntity run, MachineRunCommit commit, CancellationToken cancellationToken)
    {
        var leavesParked = run.State == MachineRunState.Parked && commit.Target is not MachineRunTarget.Parked;
        if (leavesParked)
            await db.Set<MachineRunWaitEntity>().Where(wait => wait.ExecutionId == run.ExecutionId).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);

        if (commit.Target is MachineRunTarget.Finished)
            await DeletePinsAsync(db, run.ExecutionId, cancellationToken).ConfigureAwait(false);

        var parksNow = run.State == MachineRunState.Running && commit.Target is MachineRunTarget.Parked;
        Move(run, commit.Target, commit.Now);
        run.Image = commit.Image;
        if (parksNow && commit.Target is MachineRunTarget.Parked parked)
            IndexWaits(db, run, parked);

        if (commit.History is { } history)
        {
            await WorkflowHistoryWriter.StageAsync(db, history.Batch, cancellationToken).ConfigureAwait(false);
            run.HistoryCursor = history.CursorJson;
        }
    }

    private static void Move(MachineRunEntity run, MachineRunTarget target, DateTimeOffset now)
    {
        switch (target)
        {
            case MachineRunTarget.Finished finished:
                Finish(run, finished.Outcome, now);
                return;
            case MachineRunTarget.Parked parked:
                run.State = MachineRunState.Parked;
                run.ParkedKind = parked.Kind;
                break;
            default:
                run.State = MachineRunState.Running;
                run.ParkedKind = null;
                break;
        }

        Touch(run, now);
    }

    private static void IndexWaits(WorkflowDbContext db, MachineRunEntity run, MachineRunTarget.Parked parked)
    {
        run.WaitSequence++;
        db.Set<MachineRunWaitEntity>().AddRange(parked.Keys.Select(key => new MachineRunWaitEntity
        {
            ExecutionId = run.ExecutionId,
            WaitSequence = run.WaitSequence,
            Key = key,
        }));
    }

    private static string Describe(MachineRunEntity run) =>
        run.ParkedKind is { } kind ? $"{run.State}({kind})" : run.State.ToString();
}
