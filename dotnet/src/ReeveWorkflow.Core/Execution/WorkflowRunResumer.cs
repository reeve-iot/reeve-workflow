using ReeveWorkflow.Core.Compilation;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Core.Execution;

/// <summary>What became of a run something tried to re-enter, for the caller that resolved its wait first
/// and has to decide whether the row it took goes back.</summary>
public enum WorkflowResumeOutcome
{
    /// <summary>The run was taken. Nothing else may enter it, and the wait that resolved stays resolved.</summary>
    Resumed,

    /// <summary>Nothing was done to the run and nothing is wrong with it — safe mode, or a read that did not
    /// answer. Whatever resolved its wait puts it back, and a later pass tries again.</summary>
    Deferred,

    /// <summary>The run cannot be re-entered, and nothing about that will read differently next time — its
    /// version will not parse, or it has already ended. Putting its wait back would take it again for ever.</summary>
    /// <remarks>Recorded as failed wherever there is still a run to record it on.</remarks>
    Abandoned,

    /// <summary>Somebody else has the run: its state row is no longer parked, so another resume or a recovery
    /// has moved it on. Nothing was done to it or written about it, and its wait must not be put back.</summary>
    HeldElsewhere
}

/// <summary>Re-entering a run that a wait resolved. Its own interface so that whatever decided the wait is
/// over — this library's waker, or a host's own event loop — does not have to name the implementation.</summary>
public interface IWorkflowRunResumer
{
    /// <summary>Re-enters the run the context names, from the node after the one it parked on.</summary>
    /// <remarks>A resume that did nothing to the run, a host stopping before it was taken included, answers
    /// <see cref="WorkflowResumeOutcome.Deferred"/>, and <see cref="WorkflowSuspensionWaker"/> puts that wait back. An
    /// exception, a cancellation included, says nothing about whether the run was entered, so the waker leaves that
    /// wait taken.</remarks>
    Task<WorkflowResumeOutcome> ResumeFromSuspensionAsync(ResumeContext ctx, CancellationToken cancellationToken);
}

/// <summary>Re-entering a run that stopped. It restores the outputs live at the moment it suspended, hands
/// the wait block the answer it was waiting for, and walks on from the node after it.</summary>
public sealed class WorkflowRunResumer(
    IWorkflowRunScopeFactory scopeFactory,
    WorkflowGraphExecutor graphExecutor,
    IWorkflowExecutionGate executionGate,
    IWorkflowMetrics metrics,
    ILogger logger,
    WorkflowResumeOptions options,
    WorkflowCompilationService compiler,
    IWorkflowRunStateStore? stateStore = null,
    IWorkflowSuspensionStore? suspensions = null,
    IWorkflowRunCoordinatorPool? coordinators = null) : IWorkflowRunResumer
{
    private readonly WorkflowResumeSeams seams = new(
        scopeFactory, graphExecutor, metrics, logger, options, compiler, stateStore, suspensions, coordinators,
        new WorkflowResumeFences(stateStore, suspensions, options, logger));

    /// <summary>Re-enters the workflow engine for a resolved suspension: deserialises the per-node output map live
    /// at suspension, injects the wait block's synthetic output (outcome/triggerData/lastEvaluation/resumedAt/suspensionId), and resumes ExecuteGraphAsync from the node after it.</summary>
    /// <remarks>The scripting gate admission runs is asked again first: a pinned version holding a privileged block
    /// whose owner no longer holds <see cref="WorkflowCapabilities.Scripting"/> is failed with
    /// <see cref="WorkflowAbandonmentReasons.ScriptingDenied"/> and answers <see cref="WorkflowResumeOutcome.Abandoned"/>.</remarks>
    public async Task<WorkflowResumeOutcome> ResumeFromSuspensionAsync(
        ResumeContext ctx, CancellationToken cancellationToken)
    {
        if (executionGate.IsExecutionSuspended)
        {
            logger.ExecutionLeftParkedBySafeMode(ctx.ExecutionLogId);
            return WorkflowResumeOutcome.Deferred;
        }

        return await EnterAsync(WorkflowResumeEntry.Of(ctx), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>What a claimed row says when the journal entry its checkpoint names is gone (a retention sweep took
    /// it): there is nothing to carry the run on under.</summary>
    public const string JournalEntryMissingReason = WorkflowAbandonmentReasons.JournalEntryMissing;

    /// <summary>Re-enters a run whose replica died, at the root block its checkpoint names, under the journal entry it
    /// was writing. The row must be the caller's already: a recovery sweep's claim is what makes it so.</summary>
    /// <remarks>The scripting gate is asked again here too, as on <see cref="ResumeFromSuspensionAsync"/>.
    /// The block in flight runs again, so the caller has asked whether it may; this only
    /// takes the row from the name the claim left on it at the node it was at, and walks.</remarks>
    public async Task<WorkflowResumeOutcome> ReenterFromCheckpointAsync(
        WorkflowRunStateRow row, WorkflowSuspensionStatePayload checkpoint, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(checkpoint);
        if (checkpoint.NodeInFlight is null || checkpoint.JournalExecutionId is null)
            throw new ArgumentException("A checkpoint names the node in flight and the journal entry.", nameof(checkpoint));

        if (executionGate.IsExecutionSuspended)
        {
            logger.ExecutionLeftForLaterSweepBySafeMode(checkpoint.JournalExecutionId.Value);
            return WorkflowResumeOutcome.Deferred;
        }

        return await EnterAsync(new WorkflowResumeEntry
        {
            WorkflowId = row.WorkflowId,
            ExecutionLogId = checkpoint.JournalExecutionId.Value,
            BlockId = checkpoint.NodeInFlight,
            StatePayloadJson = row.VariablesJson,
            SuspendedAtUtc = row.LastTransitionUtc,
            Row = row,
            SleepWakesAt = row is { Status: WorkflowRunStateStatus.Sleeping, WaitUntilUtc: { } wakesAt }
                && row.CurrentBlockPath == checkpoint.NodeInFlight
                    ? wakesAt
                    : null
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Closes a run's journal entry, when it is still open, as a recovery that will not carry the run on
    /// under it ended it. True when no entry is left open — this call closed it, a peer already ended it, or the
    /// journal does not have it; false when the journal could not be asked or the write did not land.</summary>
    /// <remarks>Public for a host whose own sweep ends rows this package's sweep would have. A replica that gives its row up leaves the entry open for whoever takes the row: this package's sweep closes it or
    /// carries the run on under it, and a host's own sweep, which replays from the start under an entry of its own, has
    /// to close it or the entry stays <c>Running</c> for the life of the database. A host can write this itself against
    /// <see cref="ReeveWorkflow.Core.Hosting.IWorkflowRunJournal"/> — load, <see cref="WorkflowExecutionLog.Complete"/>,
    /// save, in a scope of its own rather than a request's, and the reason cut to the 2 000 characters the column
    /// holds; this is that, plus the guard that an entry a peer already ended is not written over.
    /// <para>The entry a row named is <c>WorkflowRunCheckpoint.Of(row)?.JournalExecutionId</c> — <c>Of</c>, not
    /// <c>Read</c>, because a checkpoint naming another row is not this row's entry to close. Close it after ending the
    /// row, and only when ending it succeeded, or a peer that legitimately took the row loses the entry it is running
    /// under. False is worth acting on: the row is already ended, so no later pass of the host's sweep will see it
    /// again. A cancelled token answers false like any other failure rather than throwing, so a host draining while
    /// its closes are in flight is told what it left open.</para>
    /// <para>Best effort, as the sweep's own use of it always was. The guard reads and then writes, unfenced: an entry
    /// a peer ends in between is written over — nothing about the row is re-checked — so a close raced against a
    /// peer's ending can leave the peer's <c>Succeeded</c> as this reason's <c>Cancelled</c>. The ordering above is
    /// what keeps a host out of that race.</para></remarks>
    /// <exception cref="ArgumentException"><paramref name="reason"/> is null or blank — <see cref="ArgumentNullException"/>
    /// when null; it is what a history reads.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="status"/> is
    /// <see cref="WorkflowExecutionStatus.Running"/>, which is not an ending.</exception>
    public Task<bool> CloseEntryAsync(
        Guid executionLogId, WorkflowExecutionStatus status, string reason,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        if (status == WorkflowExecutionStatus.Running)
            throw new ArgumentOutOfRangeException(
                nameof(status), status, "An entry is closed with an ending. Running would write a completed-at time onto a run still going.");

        return CloseOpenEntryAsync(executionLogId, status, reason, cancellationToken);
    }

    private async Task<bool> CloseOpenEntryAsync(
        Guid executionLogId, WorkflowExecutionStatus status, string reason, CancellationToken cancellationToken)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var log = await scope.Journal.LoadRunAsync(executionLogId, cancellationToken).ConfigureAwait(false);
            if (log is null || log.Status != WorkflowExecutionStatus.Running)
                return true;
            log.Complete(status, DateTimeOffset.UtcNow, Truncate(reason, 2000));
            await scope.Journal.SaveRunAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to close journal entry {ExecutionLogId} as {Status}.", executionLogId, status);
            return false;
        }
    }

    private async Task<WorkflowResumeOutcome> EnterAsync(WorkflowResumeEntry ctx, CancellationToken cancellationToken)
    {
        var taken = new StrongBox<bool>(false);
        try
        {
            return await new WorkflowResumeRun(seams, ctx, taken, cancellationToken).RunAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!taken.Value)
        {
            logger.ExecutionNotReenteredHostStopping(ctx.ExecutionLogId);
            return WorkflowResumeOutcome.Deferred;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !taken.Value)
        {
            logger.LogWarning(ex,
                "execution {ExecutionLogId} could not be read back to resume it; it stays parked.",
                ctx.ExecutionLogId);
            return WorkflowResumeOutcome.Deferred;
        }
    }

    /// <summary>What the journal entry of a run says when a resume found the run's state row already ended.</summary>
    public const string RunStateEndedReason = WorkflowAbandonmentReasons.RunStateEnded;

    internal static string Truncate(string value, int max) => value.Length > max ? value[..max] : value;
}

/// <summary>What a resuming run needs to know about the host it is resuming on.</summary>
public sealed record WorkflowResumeOptions
{
    /// <summary>Signals the local waker after this resumer parks a run.</summary>
    public WorkflowSuspensionParkSignal? ParkSignal { get; init; }
    /// <summary>How much of a run's steps to record.</summary>
    public WorkflowTraceMode TraceMode { get; init; }

    /// <summary>The cap on one serialised value in a persisted payload, past which it is replaced by a note
    /// saying so. A workflow's outputs are not bounded by anything else.</summary>
    public int MaxPayloadValueBytes { get; init; }

    /// <summary>Which replica this is, so a parked row records an owner.</summary>
    public string? ReplicaId { get; init; }

    /// <summary>Whether a resumed segment its host stops is left for a peer rather than ended. See
    /// <see cref="WorkflowEngineSettings.HandOverRunsOnStop"/>.</summary>
    public bool HandOverOnStop { get; init; }

    /// <summary>Whether a recovery sweep re-enters an abandoned run from its checkpoint. See
    /// <see cref="WorkflowEngineSettings.RecoveryReentersRuns"/>.</summary>
    public bool RecoveryReentersRuns { get; init; }

    /// <summary>Fires when the host begins to stop. See <see cref="WorkflowEngineSeams.HostStopping"/>.</summary>
    public CancellationToken HostStopping { get; init; }

    /// <summary>How often a resumed segment renews its claim. Null, or no <see cref="RunRecoveryStore"/>, renews nothing.</summary>
    public TimeSpan? HeartbeatInterval { get; init; }

    /// <summary>How often a resumed segment writes its row where its workflow says nothing. See
    /// <see cref="WorkflowEngineSettings.RunStateWriteMode"/>.</summary>
    public RunStateWriteMode EngineWriteMode { get; init; } = RunStateWriteMode.EveryBlock;

    /// <summary>See <see cref="WorkflowEngineSettings.RecoveryAbandonedAfter"/>.</summary>
    public TimeSpan RecoveryAbandonedAfter { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>Where the heartbeat renews the row, on the clock the recovery sweep reads.</summary>
    public IWorkflowRunRecoveryStore? RunRecoveryStore { get; init; }

    /// <summary>The clock the heartbeat waits on between beats. Null is the system clock.</summary>
    public TimeProvider? TimeProvider { get; init; }

    /// <summary>The threshold at which a resumed segment's own sleep parks rather than waiting in this process.
    /// Null parks nothing. See <see cref="WorkflowEngineSettings.ParkSleepWhenAtLeast"/>.</summary>
    public TimeSpan? ParkSleepWhenAtLeast { get; init; }

    /// <summary>How long one of a sleep park's reads or writes may take before it counts as failed.</summary>
    public TimeSpan StateRowTimeout { get; init; } = TimeSpan.FromSeconds(30);
}
