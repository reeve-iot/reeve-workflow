using ReeveWorkflow.Core.Model;
using Microsoft.Extensions.Logging;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Hosting;

namespace ReeveWorkflow.Core.Execution;

internal sealed class WorkflowResumeFences(
    IWorkflowRunStateStore? stateStore,
    IWorkflowSuspensionStore? suspensions,
    WorkflowResumeOptions options,
    ILogger logger)
{
    private int warnedOfNoFence;

    private enum SwapAnswer
    {
        Moved,
        Refused,
        Lost
    }

    public static bool MayDefer(WorkflowSuspensionKind kind) =>
        kind is not (WorkflowSuspensionKind.WaitForTrigger or WorkflowSuspensionKind.Predicate);

    public async Task<WorkflowResumeOutcome?> NotParkedHereAsync(
        Guid stateExecutionId, WorkflowResumeEntry ctx, IWorkflowRunJournal journal, WorkflowExecutionLog executionLog,
        CancellationToken cancellationToken)
    {
        var mayDefer = MayDefer(ctx.Wait!.Kind);

        WorkflowRunStateRow? row;
        try
        {
            using var read = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            read.CancelAfter(options.StateRowTimeout);
            row = await stateStore!.GetAsync(stateExecutionId, read.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not read run state row {StateExecutionId} before resuming; {Answer}.",
                stateExecutionId, mayDefer ? "this pass tries again later" : "the swap decides");
            return mayDefer ? WorkflowResumeOutcome.Deferred : null;
        }

        return row is null ? null : await JudgeRowAsync(row, ctx, journal, executionLog, mayDefer).ConfigureAwait(false);
    }

    public async Task<WorkflowResumeOutcome?> FenceAsync(
        Guid stateExecutionId, WorkflowResumeEntry ctx, string variablesJson, bool nested)
    {
        var sleep = ctx.Kind == WorkflowSuspensionKind.Sleep;
        var parkToken = sleep || nested
            ? WorkflowDurableSleep.ParkToken(ctx.SuspensionId)
            : null;

        var swap = await SwapAsync(stateExecutionId, ctx, variablesJson, parkToken, sleep).ConfigureAwait(false);
        if (swap == SwapAnswer.Moved)
            return null;

        WorkflowRunStateRow? row;
        try
        {
            using var readBack = new CancellationTokenSource(options.StateRowTimeout);
            row = await stateStore!.GetAsync(stateExecutionId, readBack.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Run state row {StateExecutionId} refused the resume and could not be read back; execution "
                + "{ExecutionLogId} {Answer}.", stateExecutionId, ctx.ExecutionLogId,
                MayDefer(ctx.Wait!.Kind) ? "stays parked for a later pass" : "walks on");
            return MayDefer(ctx.Wait.Kind) ? WorkflowResumeOutcome.Deferred : null;
        }

        return row is null
            ? null
            : await JudgeRefusedSwapAsync(
                row, stateExecutionId, ctx, variablesJson, parkToken, sleep, swap == SwapAnswer.Lost).ConfigureAwait(false);
    }

    public async Task<WorkflowResumeOutcome?> FenceCheckpointAsync(
        Guid stateExecutionId, WorkflowResumeEntry ctx, WorkflowRunStateRow claimed)
    {
        try
        {
            using var fence = new CancellationTokenSource(options.StateRowTimeout);
            var moved = await stateStore!.TransitionAsync(new WorkflowRunStateTransition
            {
                ExecutionId = stateExecutionId,
                FromStatus = claimed.Status,
                ToStatus = WorkflowRunStateStatus.Running,
                CurrentBlockPath = ctx.BlockId,
                VariablesJson = claimed.VariablesJson,
                OwnedByReplicaId = options.ReplicaId,
                ExpectedOwnedByReplicaId = options.ReplicaId,
                ExpectedCurrentBlockPath = claimed.CurrentBlockPath
            }, fence.Token).ConfigureAwait(false);
            if (moved)
                return null;

            logger.ExecutionNotReenteredRowIsNoLongerThisReplicas(ctx.ExecutionLogId, claimed.CurrentBlockPath);
            return WorkflowResumeOutcome.HeldElsewhere;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not take run state row {StateExecutionId} back to re-enter it; a later sweep tries again.",
                stateExecutionId);
            return WorkflowResumeOutcome.Deferred;
        }
    }

    private async Task<WorkflowResumeOutcome?> JudgeRowAsync(
        WorkflowRunStateRow row, WorkflowResumeEntry ctx, IWorkflowRunJournal journal, WorkflowExecutionLog executionLog,
        bool mayDefer)
    {
        if (row.Status == WorkflowRunStateStatus.Suspended && row.CurrentBlockPath == ctx.BlockId)
            return null;

        if (row.Status == WorkflowRunStateStatus.Running && row.CurrentBlockPath == ctx.BlockId)
        {
            logger.ExecutionNotResumedYetRowStillRunning(
                ctx.ExecutionLogId, ctx.BlockId, row.OwnedByReplicaId ?? "no replica");
            return mayDefer ? WorkflowResumeOutcome.Deferred : WorkflowResumeOutcome.HeldElsewhere;
        }

        if (row.Status is WorkflowRunStateStatus.Completed or WorkflowRunStateStatus.Failed or WorkflowRunStateStatus.Cancelled)
            return await CloseEntryOfEndedRowAsync(row, ctx, journal, executionLog).ConfigureAwait(false);

        logger.ExecutionNotResumedRowNotParkedAtWait(
            ctx.ExecutionLogId, row.Status, row.CurrentBlockPath, row.OwnedByReplicaId ?? "no replica", ctx.BlockId);
        return WorkflowResumeOutcome.HeldElsewhere;
    }

    private async Task<WorkflowResumeOutcome?> CloseEntryOfEndedRowAsync(
        WorkflowRunStateRow row, WorkflowResumeEntry ctx, IWorkflowRunJournal journal, WorkflowExecutionLog executionLog)
    {
        logger.ExecutionNotResumedRowEnded(ctx.ExecutionLogId, row.Status);
        await WorkflowRunEndings.CloseWaitsAsync(suspensions, ctx.ExecutionLogId, logger).ConfigureAwait(false);
        if (row.Status == WorkflowRunStateStatus.Completed && row.FailureReason is null)
        {
            executionLog.Complete(WorkflowExecutionStatus.Succeeded, DateTimeOffset.UtcNow);
        }
        else
        {
            executionLog.Complete(
                row.Status == WorkflowRunStateStatus.Failed ? WorkflowExecutionStatus.Failed : WorkflowExecutionStatus.Cancelled,
                DateTimeOffset.UtcNow,
                $"{WorkflowRunResumer.RunStateEndedReason}: the run's state row ended {row.Status} ({row.FailureReason ?? "no reason"}) "
                + "while this entry was still running; the run was replayed under another entry or ended by a recovery.");
        }
        await WorkflowRunEndings.QuietlyAsync(() => journal.SaveRunAsync(CancellationToken.None),
            logger, "close the entry of", ctx.ExecutionLogId).ConfigureAwait(false);
        return WorkflowResumeOutcome.HeldElsewhere;
    }

    private async Task<SwapAnswer> SwapAsync(
        Guid stateExecutionId, WorkflowResumeEntry ctx, string variablesJson, string? parkToken, bool sleep)
    {
        using var fence = new CancellationTokenSource(options.StateRowTimeout);
        var fenceToken = fence.Token;

        try
        {
            var moved = await stateStore!.TransitionAsync(new WorkflowRunStateTransition
            {
                ExecutionId = stateExecutionId,
                FromStatus = WorkflowRunStateStatus.Suspended,
                ToStatus = WorkflowRunStateStatus.Running,
                CurrentBlockPath = ctx.BlockId,
                VariablesJson = variablesJson,
                WaitForEventKey = parkToken is null ? null : WorkflowDurableSleep.TakenToken(ctx.SuspensionId),
                OwnedByReplicaId = options.ReplicaId,
                ExpectedWaitForEventKey = parkToken,
                ExpectedCurrentBlockPath = ctx.BlockId
            }, fenceToken).ConfigureAwait(false);
            return moved ? SwapAnswer.Moved : SwapAnswer.Refused;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Failed to move run state row {StateExecutionId} from Suspended to Running before resuming.",
                stateExecutionId);
            return sleep ? SwapAnswer.Lost : SwapAnswer.Moved;
        }
    }

    private async Task<WorkflowResumeOutcome?> JudgeRefusedSwapAsync(
        WorkflowRunStateRow row, Guid stateExecutionId, WorkflowResumeEntry ctx, string variablesJson, string? parkToken,
        bool sleep, bool swapUnknown)
    {
        if (sleep && (TakenByThisReplica(row, ctx) || LostSwapTookIt(row, ctx, swapUnknown)))
            return null;

        if (sleep && StillParkedOnThisTake(row, ctx, parkToken, swapUnknown))
        {
            logger.ExecutionStaysParkedOnThisTake(
                ctx.ExecutionLogId, swapUnknown ? " and the swap's answer was lost" : string.Empty);
            return WorkflowResumeOutcome.Deferred;
        }

        if (parkToken is not null && row is { Status: WorkflowRunStateStatus.Suspended, WaitForEventKey: null }
            && row.CurrentBlockPath == ctx.BlockId)
        {
            WarnOnceOfNoFence(stateExecutionId);
            return await FenceUnfencedAsync(stateExecutionId, ctx, variablesJson).ConfigureAwait(false);
        }

        logger.ExecutionNotResumedRunIsSomebodyElses(
            ctx.ExecutionLogId, row.Status, row.OwnedByReplicaId ?? "no replica");
        return WorkflowResumeOutcome.HeldElsewhere;
    }

    private bool TakenByThisReplica(WorkflowRunStateRow row, WorkflowResumeEntry ctx) =>
        row is { Status: WorkflowRunStateStatus.Running }
        && row.WaitForEventKey == WorkflowDurableSleep.TakenToken(ctx.SuspensionId)
        && row.OwnedByReplicaId == options.ReplicaId;

    private bool LostSwapTookIt(WorkflowRunStateRow row, WorkflowResumeEntry ctx, bool swapUnknown) =>
        swapUnknown && row is { Status: WorkflowRunStateStatus.Running, WaitForEventKey: null }
        && row.CurrentBlockPath == ctx.BlockId && row.OwnedByReplicaId == options.ReplicaId;

    private static bool StillParkedOnThisTake(
        WorkflowRunStateRow row, WorkflowResumeEntry ctx, string? parkToken, bool swapUnknown) =>
        row is { Status: WorkflowRunStateStatus.Suspended }
        && row.CurrentBlockPath == ctx.BlockId
        && (row.WaitForEventKey == parkToken || swapUnknown && row.WaitForEventKey is null);

    private void WarnOnceOfNoFence(Guid stateExecutionId)
    {
        if (Interlocked.Exchange(ref warnedOfNoFence, 1) != 0)
            return;

        logger.LogWarning(
            "Run state row {StateExecutionId} is parked without its park token — an IWorkflowRunStateStore that does "
            + "not keep WaitForEventKey, or a park written before the release that writes one — so resumes of "
            + "parked sleeps and of waits below the root are fenced by the node alone.", stateExecutionId);
    }

    private async Task<WorkflowResumeOutcome?> FenceUnfencedAsync(
        Guid stateExecutionId, WorkflowResumeEntry ctx, string variablesJson)
    {
        try
        {
            using var fence = new CancellationTokenSource(options.StateRowTimeout);
            var moved = await stateStore!.TransitionAsync(new WorkflowRunStateTransition
            {
                ExecutionId = stateExecutionId,
                FromStatus = WorkflowRunStateStatus.Suspended,
                ToStatus = WorkflowRunStateStatus.Running,
                CurrentBlockPath = ctx.BlockId,
                VariablesJson = variablesJson,
                WaitForEventKey = WorkflowDurableSleep.TakenToken(ctx.SuspensionId),
                OwnedByReplicaId = options.ReplicaId,
                ExpectedCurrentBlockPath = ctx.BlockId
            }, fence.Token).ConfigureAwait(false);

            return moved ? null : WorkflowResumeOutcome.HeldElsewhere;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Failed to move run state row {StateExecutionId} from Suspended to Running before resuming.", stateExecutionId);
            return null;
        }
    }
}
