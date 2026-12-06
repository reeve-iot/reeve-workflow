using Microsoft.Extensions.Logging;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Core.Execution;

internal static partial class ExecutionLog
{
    [LoggerMessage(Level = LogLevel.Information,
        Message = "Replaying workflow {WorkflowId} from abandoned run {ExecutionId}.")]
    internal static partial void ReplayingAbandonedRun(this ILogger logger, Guid workflowId, Guid executionId);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Resuming workflow {WorkflowId} from abandoned run {ExecutionId}.")]
    internal static partial void ResumingAbandonedRun(this ILogger logger, Guid workflowId, Guid executionId);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Workflow {WorkflowId} execution skipped because execution is suspended.")]
    internal static partial void ExecutionSkippedBecauseSuspended(this ILogger logger, Guid workflowId);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Workflow {WorkflowId} run not started: mode={Mode} outcome={Outcome} reason={Reason}")]
    internal static partial void RunNotStarted(
        this ILogger logger, Guid workflowId, WorkflowMode mode, string outcome, string? reason);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Workflow {WorkflowId} start ({Kind}) refused by the host: {Code}.")]
    internal static partial void StartRefusedByHost(
        this ILogger logger, Guid workflowId, WorkflowStartKind kind, string? code);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Workflow {WorkflowId} run refused; its row for this key is another start's, on this replica or another (keyFingerprint={FireKeyFingerprint}).")]
    internal static partial void RunRefusedRowIsAnotherStarts(
        this ILogger logger, Guid workflowId, string fireKeyFingerprint);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Workflow {WorkflowId} fire collapsed by fire-dedup (keyFingerprint={FireKeyFingerprint}); a sibling replica is running this physical event.")]
    internal static partial void FireCollapsedByFireDedup(
        this ILogger logger, Guid workflowId, string fireKeyFingerprint);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "Workflow {WorkflowId}: a Restart keepalive ended with an error.")]
    internal static partial void RestartKeepaliveEndedWithError(
        this ILogger logger, Exception exception, Guid workflowId);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "Workflow {WorkflowId}: a Restart generation nobody waited for was not issued.")]
    internal static partial void RestartGenerationNotIssued(
        this ILogger logger, Exception? exception, Guid workflowId);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "Workflow {WorkflowId}: the Restart watch could not read the generations.")]
    internal static partial void RestartWatchCouldNotReadGenerations(
        this ILogger logger, Exception exception, Guid workflowId);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Workflow {WorkflowId}: stopped a Restart run of generation {Generation}; a newer trigger is waiting or started.")]
    internal static partial void RestartRunStopped(this ILogger logger, Guid workflowId, long generation);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Workflow {WorkflowId}: cancelled {Count} local run(s) on a peer's Restart-supersession signal.")]
    internal static partial void LocalRunsCancelledOnPeerRestart(this ILogger logger, Guid workflowId, int count);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "Ending run state row {StateExecutionId} as {Status} failed; writing it again.")]
    internal static partial void EndingRunStateRowFailed(
        this ILogger logger, Exception exception, Guid stateExecutionId, WorkflowRunStateStatus status);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Run state row {StateExecutionId} was not ended {Phase}: it is no longer this replica's, so the run is the peer's.")]
    internal static partial void RunStateRowNotEnded(
        this ILogger logger, Guid stateExecutionId, WorkflowRunPhase phase);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "Run state row {StateExecutionId} could not be read back after its ending.")]
    internal static partial void RunStateRowCouldNotBeReadBack(
        this ILogger logger, Exception exception, Guid stateExecutionId);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "workflow {WorkflowId} execution {ExecutionId} suspended at block {BlockId} kind={Kind} timeout={TimeoutAtUtc}.")]
    internal static partial void RunSuspendedAtBlock(
        this ILogger logger, Guid workflowId, Guid executionId, string blockId, WorkflowSuspensionKind kind,
        DateTimeOffset timeoutAtUtc);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Claimed {Count} run(s) nobody was running.")]
    internal static partial void ClaimedAbandonedRuns(this ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Run {ExecutionId} was dispatched by run {ParentExecutionId} and cannot be re-entered, so it "
        + "is ended here rather than replayed from the start.")]
    internal static partial void DispatchedRunEndedHere(this ILogger logger, Guid executionId, Guid parentExecutionId);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Abandoned run {ExecutionId} of workflow {WorkflowId} was not admitted; it stays claimed and returns to a later sweep.")]
    internal static partial void AbandonedRunNotAdmitted(this ILogger logger, Guid executionId, Guid workflowId);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "The replay of run {ExecutionId} was stopped before its end; the row returns to a later sweep.")]
    internal static partial void ReplayStoppedBeforeItsEnd(this ILogger logger, Guid executionId);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Released run {ExecutionId} for a peer: this replica is stopping.")]
    internal static partial void RunReleasedForPeer(this ILogger logger, Guid executionId);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Run {ExecutionId} was not re-entered ({Outcome}); it is left as it is.")]
    internal static partial void RunNotReentered(this ILogger logger, Guid executionId, WorkflowResumeOutcome outcome);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Run {ExecutionId} was not ended as {Status} after its replay: it is no longer this sweep's.")]
    internal static partial void RunNotEndedAfterReplay(
        this ILogger logger, Guid executionId, WorkflowRunStateStatus status);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "execution {ExecutionLogId} left parked because safe mode is active.")]
    internal static partial void ExecutionLeftParkedBySafeMode(this ILogger logger, Guid executionLogId);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "execution {ExecutionLogId} left for a later sweep because safe mode is active.")]
    internal static partial void ExecutionLeftForLaterSweepBySafeMode(this ILogger logger, Guid executionLogId);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "execution {ExecutionLogId} was not re-entered because the host is stopping; it stays parked.")]
    internal static partial void ExecutionNotReenteredHostStopping(this ILogger logger, Guid executionLogId);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "re-entering workflow {WorkflowId} execution {ExecutionLogId} "
        + "at block {BlockId} suspension {SuspensionId} kind={Kind}.")]
    internal static partial void ReenteringWorkflow(
        this ILogger logger, Guid workflowId, Guid executionLogId, string blockId, Guid suspensionId,
        WorkflowSuspensionKind? kind);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "execution {ExecutionLogId} is {Status} rather than running; its wait is not resumed.")]
    internal static partial void ExecutionNotRunning(
        this ILogger logger, Guid executionLogId, WorkflowExecutionStatus status);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "execution {ExecutionLogId} left parked: workflow {WorkflowId} has no free place in its {Mode} budget.")]
    internal static partial void ExecutionLeftParkedWithoutFreePlace(
        this ILogger logger, Guid executionLogId, Guid workflowId, WorkflowMode mode);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "workflow {WorkflowId} re-suspended at block {BlockId} after resume.")]
    internal static partial void WorkflowResuspendedAfterResume(this ILogger logger, Guid workflowId, string blockId);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "execution {ExecutionLogId} is not resumed yet: its state row is still Running at wait {Wait} in the name "
        + "of {Owner}, a park landing or a resume starting.")]
    internal static partial void ExecutionNotResumedYetRowStillRunning(
        this ILogger logger, Guid executionLogId, string wait, string owner);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "execution {ExecutionLogId} is not resumed: its state row ended {Status}, so its entry and its waits are closed.")]
    internal static partial void ExecutionNotResumedRowEnded(
        this ILogger logger, Guid executionLogId, WorkflowRunStateStatus status);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "execution {ExecutionLogId} is not resumed: its state row is {Status} at {Block} in the name of {Owner}, not "
        + "parked at {Wait}.")]
    internal static partial void ExecutionNotResumedRowNotParkedAtWait(
        this ILogger logger, Guid executionLogId, WorkflowRunStateStatus status, string block, string owner, string wait);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "execution {ExecutionLogId} was superseded by a newer Restart run while its sleep was being taken; it is not resumed.")]
    internal static partial void ExecutionSupersededByRestart(this ILogger logger, Guid executionLogId);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "execution {ExecutionLogId} stays parked: its state row is still parked on this take{Why}.")]
    internal static partial void ExecutionStaysParkedOnThisTake(this ILogger logger, Guid executionLogId, string why);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "execution {ExecutionLogId} is not resumed: its state row is {Status} in the name of {Owner}, so "
        + "somebody else has the run.")]
    internal static partial void ExecutionNotResumedRunIsSomebodyElses(
        this ILogger logger, Guid executionLogId, WorkflowRunStateStatus status, string owner);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "execution {ExecutionLogId} is not re-entered: its state row is no longer this replica's at {Block}.")]
    internal static partial void ExecutionNotReenteredRowIsNoLongerThisReplicas(
        this ILogger logger, Guid executionLogId, string block);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Workflow {WorkflowId} execution skipped because safe mode is active.")]
    internal static partial void ExecutionSkippedBecauseOfSafeMode(this ILogger logger, Guid workflowId);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Workflow {WorkflowId}: a Restart ended {Count} of {Total} run(s) parked on a sleep.")]
    internal static partial void RestartEndedParkedSleepers(this ILogger logger, Guid workflowId, int count, int total);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Execution {ExecutionId} was cancelled in the store while sleeping; abandoning the wait.")]
    internal static partial void SleepCancelledInStore(this ILogger logger, Guid executionId);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "The sleep heartbeat for execution {ExecutionId} lost its swap — the row is no longer Sleeping and ours; the sleep stops here.")]
    internal static partial void SleepHeartbeatLostItsSwap(this ILogger logger, Guid executionId);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "A trigger wake for execution {ExecutionLogId} names no suspension and {Because}, so it is dropped rather "
        + "than held for whichever wait that run parks on next; a host that wants it held names the suspension.")]
    internal static partial void TriggerWakeWithoutSuspensionDropped(
        this ILogger logger, Guid? executionLogId, string because);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "A trigger wake for execution {ExecutionLogId} names no suspension and {Because}, so it is dropped rather "
        + "than held for whichever wait that run parks on next; a host that wants it held names the suspension.")]
    internal static partial void TriggerWakeWithoutSuspensionDroppedAfterFault(
        this ILogger logger, Exception exception, Guid? executionLogId, string because);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "A wake for suspension {SuspensionId} / execution {ExecutionLogId} waited {HoldWakesFor} without its "
        + "row becoming takeable and is dropped; the page is what looks at that row now.")]
    internal static partial void HeldWakeDropped(
        this ILogger logger, Guid? suspensionId, Guid? executionLogId, TimeSpan holdWakesFor);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "Parked run {ExecutionLogId} was taken and looks never re-entered; this replica offers it a resume.")]
    internal static partial void AbandonedTakeOfferedAResume(this ILogger logger, Guid executionLogId);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "The state payload of wait {SuspensionId} could not be read.")]
    internal static partial void StatePayloadCouldNotBeRead(this ILogger logger, Exception exception, Guid suspensionId);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "The suspension waker could not look for parked {Kind} rows it leaves out.")]
    internal static partial void WakerCouldNotLookForUnreadKind(
        this ILogger logger, Exception exception, WorkflowSuspensionKind kind);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "Parked run {ExecutionLogId} was put back; a later pass tries it again.")]
    internal static partial void ParkedRunPutBack(this ILogger logger, Guid executionLogId);
}
