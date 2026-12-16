using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Expressions;

namespace ReeveWorkflow.Core.Execution;

/// <summary>One run, start to finish: admission, the record it opens, the retry loop around the graph walk,
/// and every way it can end. What the host still owns is where those rows go, not when they are written.</summary>
/// <remarks>It takes the <see cref="WorkflowCompilationService"/> admission compiles a start through.</remarks>
public sealed partial class WorkflowRunner(
    IWorkflowRunScopeFactory scopeFactory,
    WorkflowGraphExecutor graphExecutor,
    IWorkflowBlocks blocks,
    WorkflowCompilationService compiler,
    IWorkflowExecutionGate executionGate,
    IWorkflowMetrics metrics,
    ILogger logger,
    WorkflowRunnerOptions options,
    IWorkflowRunStateStore? stateStore = null,
    IWorkflowSuspensionStore? suspensions = null,
    IWorkflowDebugSessions? debugSessions = null,
    IWorkflowFireDedup? fireDedup = null,
    IWorkflowRunCoordinatorPool? coordinators = null,
    WorkflowActivitySource? activitySource = null,
    IWorkflowStartAdmission? startAdmission = null,
    IWorkflowNodeValidator? nodeValidator = null,
    IWorkflowStartArgumentValidator? argumentValidator = null)
{
    private readonly WorkflowActivitySource activitySource = activitySource ?? WorkflowActivitySource.Default;
    private readonly WorkflowGraphExecutor graphExecutor = graphExecutor;
    private readonly IWorkflowMetrics metrics = metrics;
    private readonly ILogger logger = logger;
    private readonly WorkflowRunnerOptions options = options;
    private readonly IWorkflowRunStateStore? stateStore = stateStore;
    private readonly IWorkflowSuspensionStore? suspensions = suspensions;
    private readonly IWorkflowDebugSessions? debugSessions = debugSessions;

    /// <summary>Runs a workflow and answers what it produced. A run that was never admitted answers with
    /// nothing, which reads the same as a run that produced nothing — see <see cref="ExecuteWithOutcomeAsync"/>.</summary>
    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(Guid workflowId,
        WorkflowFire? fire,
        IReadOnlyDictionary<string, object?>? inputParameters,
        Guid? parentExecutionId = null,
        int? iterationIndex = null,
        string? callStackJson = null,
        CancellationToken cancellationToken = default) =>
        (await ExecuteWithOutcomeAsync(
            workflowId, fire, inputParameters, parentExecutionId, iterationIndex, callStackJson, cancellationToken)
            .ConfigureAwait(false)).Outputs;

    /// <summary>The same run, with whether it started at all. Admission refuses for reasons that are not
    /// failures — safe mode, a peer holding the one permit, a fire already claimed — and a caller that must
    /// know the difference (recovery, which would otherwise record a refusal as a finished run) asks here.</summary>
    public async Task<WorkflowRunOutcome> ExecuteWithOutcomeAsync(Guid workflowId,
        WorkflowFire? fire,
        IReadOnlyDictionary<string, object?>? inputParameters,
        Guid? parentExecutionId = null,
        int? iterationIndex = null,
        string? callStackJson = null,
        CancellationToken cancellationToken = default)
    {
        var result = await RunAsync(
            workflowId, fire, inputParameters, parentExecutionId, iterationIndex, callStackJson, cancellationToken)
            .ConfigureAwait(false);
        if (result.Error is { } error)
            ExceptionDispatchInfo.Capture(error).Throw();
        return result.Outcome;
    }

    internal async Task<WorkflowRunResult> RunAsync(Guid workflowId,
        WorkflowFire? fire,
        IReadOnlyDictionary<string, object?>? inputParameters,
        Guid? parentExecutionId = null,
        int? iterationIndex = null,
        string? callStackJson = null,
        CancellationToken cancellationToken = default)
    {
        var pin = WorkflowRunPinScope.Consume();
        var observation = WorkflowRunObservationScope.Consume();
        var admissionSignal = new AdmissionSignal(observation?.OnAdmissionDecided, workflowId, logger);

        try
        {
            var result = await RunCoreAsync(workflowId, fire, inputParameters, parentExecutionId, iterationIndex,
                callStackJson, pin, observation, admissionSignal, cancellationToken).ConfigureAwait(false);
            admissionSignal.Threw(result.Error);
            return result;
        }
        catch (Exception ex)
        {
            admissionSignal.Threw(ex);
            throw;
        }
        finally
        {
            admissionSignal.Threw(null);
        }
    }

    private async Task<WorkflowRunResult> RunCoreAsync(Guid workflowId,
        WorkflowFire? fire,
        IReadOnlyDictionary<string, object?>? inputParameters,
        Guid? parentExecutionId,
        int? iterationIndex,
        string? callStackJson,
        WorkflowRunPin? pin,
        WorkflowRunObservation? observation,
        AdmissionSignal admissionSignal,
        CancellationToken cancellationToken)
    {
        var reportTo = WorkflowSubRunOutcomeScope.Take();

        var automationId = fire?.AutomationId;
        var triggerId = fire?.TriggerId;
        var callDepth = pin?.CallDepth ?? 0;

        if (executionGate.IsExecutionSuspended)
        {
            logger.ExecutionSkippedBecauseOfSafeMode(workflowId);
            admissionSignal.Refused(WorkflowAdmissionOutcomes.Skipped, "execution_suspended");
            reportTo?.ReportRefused(RefusalText(WorkflowAdmissionOutcomes.Skipped, "execution_suspended"));
            return WorkflowRunResult.Refused;
        }

        using var workflowActivity = StartActivity(workflowId, automationId, triggerId, parentExecutionId);

        var firedAt = fire?.FiredAtUtc ?? DateTimeOffset.UtcNow;
        var triggerEnvelope = EnvelopeOf(firedAt, triggerId, fire?.Payload, null);

        using var scope = scopeFactory.CreateScope();

        var parkedSleeps = options.ParkSleepWhenAtLeast is not null && suspensions is IWorkflowParkedSleepStore table
            ? new LiveParkedSleeps(table, stateStore, logger)
            : null;

        var admission = await BuildAdmission(scope).AdmitAsync(
            new WorkflowAdmissionRequest(workflowId)
            {
                TriggerId = triggerId,
                AutomationId = automationId,
                FireDedupKey = fire?.DedupKey,
                PinnedVersionId = pin?.VersionId,
                PinnedVersions = pin?.Manifest,
                CallDepth = callDepth,
                IsMultiReplica = options.IsMultiReplica,
                StartKind = options.ReplaysAdmittedRun ? null : KindOfStart(fire, parentExecutionId),
                ParentExecutionId = parentExecutionId,
                Arguments = inputParameters,
                TriggerPayload = triggerEnvelope?.Payload
            },
            CoordinatorFor,
            parkedSleeps,
            admissionSignal.Queued,
            cancellationToken).ConfigureAwait(false);

        if (!admission.IsAdmitted)
        {
            admissionSignal.Refused(admission.Outcome, admission.Reason);
            reportTo?.ReportRefused(RefusalText(admission.Outcome, admission.Reason));
            return WorkflowRunResult.Refused;
        }

        admissionSignal.Admitted(admission.Outcome);

        var seed = admission.Started?.Values ?? inputParameters;
        if (admission.Started is not null)
            triggerEnvelope = EnvelopeOf(firedAt, triggerId, admission.Started.TriggerPayload, admission.Started.TriggerTerms);

        using var pinScope = WorkflowVersionPinScope.Push(admission.PinManifest!);
        using var callDepthScope = WorkflowCallDepthScope.Push(callDepth);

        return await new AdmittedRun(this)
        {
            Scope = scope,
            Admission = admission,
            WorkflowId = workflowId,
            AutomationId = automationId,
            TriggerId = triggerId,
            ParentExecutionId = parentExecutionId,
            IterationIndex = iterationIndex,
            CallStackJson = callStackJson,
            Seed = seed,
            TriggerEnvelope = triggerEnvelope,
            ParkedSleeps = parkedSleeps,
            DebugMode = observation?.RecordLogEntries ?? false,
            DebugSessionId = observation?.DebugSessionId,
            ReportTo = reportTo,
            WorkflowActivity = workflowActivity,
            CancellationToken = cancellationToken
        }.ExecuteAsync().ConfigureAwait(false);
    }

    private Activity? StartActivity(Guid workflowId, Guid? automationId, Guid? triggerId, Guid? parentExecutionId)
    {
        var workflowActivity = activitySource.StartActivity("workflow.execute", ActivityKind.Internal);
        workflowActivity?.SetTag("workflow.id", workflowId.ToString());
        if (automationId.HasValue)
            workflowActivity?.SetTag("automation.id", automationId.Value.ToString());
        if (triggerId.HasValue)
            workflowActivity?.SetTag("trigger.id", triggerId.Value.ToString());
        if (parentExecutionId.HasValue)
            workflowActivity?.SetTag("workflow.parent_execution.id", parentExecutionId.Value.ToString());
        return workflowActivity;
    }

    private static TriggerEnvelope? EnvelopeOf(
        DateTimeOffset firedAt, Guid? triggerId, IReadOnlyDictionary<string, object?>? payload,
        IReadOnlyDictionary<string, Abstractions.ClosedPortType>? terms)
    {
        var hasPayload = payload is { Count: > 0 };
        if (!triggerId.HasValue && !hasPayload)
            return null;

        return new TriggerEnvelope(firedAt, hasPayload
            ? new Dictionary<string, object?>(payload!, StringComparer.Ordinal)
            : TriggerEnvelope.EmptyPayload) { Terms = terms };
    }

    private async Task<WorkflowRunEnding> CarryOutAsync(
        WorkflowRunEnding ending, IWorkflowRunScope scope, WorkflowExecutionLog executionLog, Guid? stateExecutionId,
        Guid executionId, bool recordLogEntries, List<WorkflowExecutionLogEntry> logEntries,
        List<WorkflowExecutionStep> executionSteps)
    {
        ending = await WorkflowRunEndings.EndRowAsync(ending, stateStore, stateExecutionId, executionLog.WorkflowId, options.ReplicaId, logger)
            .ConfigureAwait(false);

        if (ending.ClosesWaits)
            await WorkflowRunEndings.CloseWaitsAsync(suspensions, executionId, logger).ConfigureAwait(false);

        if (ending.Phase == WorkflowRunPhase.Finished)
        {
            if (ending.Error is null)
                return ending;

            logger.LogError(ending.Error,
                "workflow {WorkflowId} execution {ExecutionId} finished, but what it did could not all be recorded.",
                executionLog.WorkflowId, executionId);
            if (executionLog.Status == WorkflowExecutionStatus.Running)
                executionLog.Complete(WorkflowExecutionStatus.Succeeded, DateTimeOffset.UtcNow);
            await WorkflowRunEndings.QuietlyAsync(
                () => scope.Journal.SaveRunAsync(CancellationToken.None), logger, "save the journal entry of", executionId)
                .ConfigureAwait(false);
            return ending;
        }

        if (await WorkflowRunEndings.EntryGoesOnAsync(ending, stateStore, stateExecutionId, executionLog.Id, logger)
                .ConfigureAwait(false))
        {
            if (ending.Phase == WorkflowRunPhase.HandedOver && ending.JournalMessage is { } handedOver)
                executionLog.NoteHandedOver(handedOver);
        }
        else
        {
            executionLog.Complete(ending.JournalStatus, DateTimeOffset.UtcNow, ending.JournalMessage);
        }

        await WorkflowRunEndings.QuietlyAsync(
            () => SaveRunDetailsAsync(scope, recordLogEntries, logEntries, executionSteps, executionId, CancellationToken.None),
            logger, "save the ending of", executionId).ConfigureAwait(false);
        return ending;
    }

    private async Task AbandonAttemptAsync(
        IWorkflowRunScope scope, WorkflowExecutionLog executionLog, Guid? stateExecutionId, Exception thrown)
    {
        var cancelled = thrown is OperationCanceledException;
        var message = Cut(thrown.Message);
        if (stateStore is not null && stateExecutionId is { } rowId)
        {
            await WorkflowRunEndings.QuietlyAsync(() => stateStore.CompleteIfOwnedAsync(rowId, options.ReplicaId,
                    cancelled ? WorkflowRunStateStatus.Cancelled : WorkflowRunStateStatus.Failed, message, CancellationToken.None),
                logger, "end the state row of", executionLog.Id).ConfigureAwait(false);
        }

        executionLog.Complete(
            cancelled ? WorkflowExecutionStatus.Cancelled : WorkflowExecutionStatus.Failed, DateTimeOffset.UtcNow, message);
        await WorkflowRunEndings.QuietlyAsync(() => scope.Journal.SaveRunAsync(CancellationToken.None),
            logger, "close the entry of", executionLog.Id).ConfigureAwait(false);

        static string Cut(string value) => value.Length > 400 ? value[..400] : value;
    }

    private static string RefusalText(string outcome, string? reason) =>
        reason is null ? outcome : $"{outcome} ({reason})";

    private static WorkflowStartKind KindOfStart(WorkflowFire? fire, Guid? parentExecutionId) =>
        parentExecutionId is not null ? WorkflowStartKind.SubWorkflow
        : fire is not null ? WorkflowStartKind.Trigger
        : WorkflowStartKind.Manual;

    private WorkflowRunAdmission BuildAdmission(IWorkflowRunScope scope) =>
        new(scope.Store, blocks, compiler, scope.Journal, executionGate, scope.Authorization, scope.Audit, metrics, logger,
            fireDedup, new WorkflowAdmissionOptions
            {
                FireDedupWindowSeconds = options.FireDedupWindow.TotalSeconds
            }, startAdmission, nodeValidator, argumentValidator);

    private WorkflowRunCoordinator CoordinatorFor(Workflow workflow) =>
        coordinators is null
            ? new WorkflowRunCoordinator(
                workflow.Id, workflow.Mode, workflow.MaxConcurrentRuns, workflow.MaxQueuedRuns,
                workflow.OverflowBehavior, metrics)
            : coordinators.For(workflow);

    private async Task CancelParkedSleepersAsync(
        LiveParkedSleeps parkedSleeps, Guid workflowId, CancellationToken cancellationToken)
    {
        IReadOnlyList<WorkflowParkedSleep> sleepers;
        try
        {
            sleepers = await parkedSleeps.ListParkedSleepsAsync(workflowId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex,
                "Workflow {WorkflowId}: could not read the runs parked on a sleep before a Restart. They were not "
                + "cancelled, and may run the rest of their graph after this run when they wake.",
                workflowId);
            return;
        }

        if (sleepers.Count == 0)
            return;

        const string Superseded = "Superseded by a newer run in Restart mode while parked on a sleep.";
        var ended = 0;
        foreach (var sleeper in sleepers)
        {
            try
            {
                var now = DateTimeOffset.UtcNow;
                var stateExecutionId = WorkflowDurableSleep.StateExecutionIdOf(sleeper.StatePayloadJson);

                var stateEnded = stateExecutionId is { } rowId && stateStore is not null
                    && await stateStore.CompleteAsync(rowId, WorkflowRunStateStatus.Cancelled, null, CancellationToken.None)
                        .ConfigureAwait(false);

                using var scope = scopeFactory.CreateScope();
                var log = await scope.Journal.LoadRunAsync(sleeper.ExecutionLogId, CancellationToken.None)
                    .ConfigureAwait(false);
                var journalEnded = log?.Status == WorkflowExecutionStatus.Running;

                if (stateEnded || (stateExecutionId is null && journalEnded))
                {
                    graphExecutor.NotifyParkedNodeEnded(workflowId, sleeper.ExecutionLogId, sleeper.BlockId, sleeper.SuspendedAtUtc,
                        "Cancelled: " + Superseded);
                    metrics.RecordSuspensionResolved(nameof(WorkflowSuspensionKind.Sleep), WorkflowRunStatusLabels.Cancelled,
                        (now - sleeper.SuspendedAtUtc).TotalSeconds);
                }

                if (journalEnded)
                {
                    log!.Complete(WorkflowExecutionStatus.Cancelled, now, Superseded);
                    await scope.Journal.SaveRunAsync(CancellationToken.None).ConfigureAwait(false);
                }

                await parkedSleeps.CancelParkedSleepAsync(sleeper.SuspensionId, CancellationToken.None).ConfigureAwait(false);
                ended++;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "Workflow {WorkflowId}: parked run {ExecutionLogId} could not be fully cancelled before a Restart; "
                    + "whatever of it was ended stays ended, and a wake that finds its run over does not resume it.",
                    workflowId, sleeper.ExecutionLogId);
            }
        }

        logger.RestartEndedParkedSleepers(workflowId, ended, sleepers.Count);
    }

    private static Task SaveRunDetailsAsync(
        IWorkflowRunScope scope, bool recordLogEntries,
        List<WorkflowExecutionLogEntry> logEntries, List<WorkflowExecutionStep> executionSteps,
        Guid? executionId, CancellationToken cancellationToken) =>
        scope.Journal.SaveRunDetailsAsync(executionId, recordLogEntries, logEntries, executionSteps, cancellationToken);

    private static string? SerializeRawResult(IReadOnlyDictionary<string, object?> resultOutputs, CompiledWalk compiled)
    {
        try { return PersistedValueCodec.WriteAnswer(resultOutputs, compiled.Canvas.OutputTypes); }
        catch (Exception ex) when (ExpressionJsonValue.Unwritable(ex)) { return null; }
    }

}

/// <summary>Hands out one coordinator per workflow and keeps it. Two coordinators over one workflow would
/// each believe they held its whole budget, so this is a host singleton, not a per-run object.</summary>
public interface IWorkflowRunCoordinatorPool
{
    /// <summary>The coordinator for this workflow, created on first use and re-read when its budget changes.</summary>
    WorkflowRunCoordinator For(Workflow workflow);
}

/// <summary>What one call to the runner did: whether the run started, and what it produced if it did.</summary>
/// <remarks>The distinction only a caller outside the run loop needs. Admission refuses without failing, and a
/// refusal that reads as an empty result is how recovery recorded a run it never dispatched as finished.</remarks>
public sealed record WorkflowRunOutcome(bool Started, IReadOnlyDictionary<string, object?> Outputs)
{
    /// <summary>Admission said no. Nothing ran, nothing failed, and the run is still owed.</summary>
    /// <remarks>Read-only rather than an empty dictionary: this instance is shared by every refused run in the
    /// process, and a caller that treated the outputs as its own to write into would reach all of them.</remarks>
    public static WorkflowRunOutcome Refused { get; } =
        new(false, System.Collections.ObjectModel.ReadOnlyDictionary<string, object?>.Empty);

    /// <summary>The run started and reached an end — successful, suspended or failed.</summary>
    public static WorkflowRunOutcome Ran(IReadOnlyDictionary<string, object?> outputs) => new(true, outputs);
}

internal sealed record WorkflowRunResult(
    WorkflowRunOutcome Outcome, WorkflowRunPhase Phase, Exception? Error, bool RowLeftRunning = false)
{
    public static WorkflowRunResult Refused { get; } = new(WorkflowRunOutcome.Refused, WorkflowRunPhase.Stopped, null);
}

/// <summary>What a run needs to know about the host it is running on.</summary>
public sealed record WorkflowRunnerOptions
{
    /// <summary>Signals the local waker after this runner parks a run.</summary>
    public WorkflowSuspensionParkSignal? ParkSignal { get; init; }

    /// <summary>Set for the replay of a run an earlier admission let start: its start is not asked of the host
    /// again.</summary>
    public bool ReplaysAdmittedRun { get; init; }

    /// <summary>How much of a run's steps to record.</summary>
    public WorkflowTraceMode TraceMode { get; init; }

    /// <summary>The cap on one serialised value in a persisted payload, past which it is replaced by a note
    /// saying so. A workflow's outputs are not bounded by anything else.</summary>
    public int MaxPayloadValueBytes { get; init; }

    /// <summary>Which replica this is, so a row records an owner.</summary>
    public string? ReplicaId { get; init; }

    /// <summary>Whether there are peers. On one replica the fire-dedup round trip buys nothing, because
    /// there is no fan-out to collapse.</summary>
    public bool IsMultiReplica { get; init; }

    /// <summary>The threshold at which a root run's sleep parks as a suspension row rather than waiting in this
    /// process. Null parks nothing. See <see cref="WorkflowEngineSettings.ParkSleepWhenAtLeast"/>.</summary>
    public TimeSpan? ParkSleepWhenAtLeast { get; init; }

    /// <summary>How long one physical trigger event stays claimed. Long enough that every replica's copy of
    /// it arrives inside the window, short enough that a genuine repeat is not swallowed.</summary>
    public TimeSpan FireDedupWindow { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Whether a run its host stops is left for a peer rather than ended. See
    /// <see cref="WorkflowEngineSettings.HandOverRunsOnStop"/>.</summary>
    public bool HandOverOnStop { get; init; }

    /// <summary>Whether a recovery sweep re-enters an abandoned run from its checkpoint. See
    /// <see cref="WorkflowEngineSettings.RecoveryReentersRuns"/>.</summary>
    public bool RecoveryReentersRuns { get; init; }

    /// <summary>Fires when the host begins to stop. See <see cref="WorkflowEngineSeams.HostStopping"/>.</summary>
    public CancellationToken HostStopping { get; init; }

    /// <summary>How often a live run renews its claim. Null, or no <see cref="RunRecoveryStore"/>, renews nothing.</summary>
    public TimeSpan? HeartbeatInterval { get; init; }

    /// <summary>Where the heartbeat renews the row, on the clock the recovery sweep reads.</summary>
    public IWorkflowRunRecoveryStore? RunRecoveryStore { get; init; }

    /// <summary>The clock the heartbeat waits on between beats. Null is the system clock.</summary>
    public TimeProvider? TimeProvider { get; init; }

    /// <summary>How often a run writes its row where its workflow says nothing. See
    /// <see cref="WorkflowEngineSettings.RunStateWriteMode"/>.</summary>
    public RunStateWriteMode EngineWriteMode { get; init; } = RunStateWriteMode.EveryBlock;

    /// <summary>See <see cref="WorkflowEngineSettings.RecoveryAbandonedAfter"/>.</summary>
    public TimeSpan RecoveryAbandonedAfter { get; init; } = TimeSpan.FromMinutes(1);
}

internal sealed class AdmissionSignal(Action<WorkflowAdmissionDecision>? callback, Guid workflowId, ILogger logger)
{
    private int heard;

    public void Queued() =>
        Hear(new WorkflowAdmissionDecision(workflowId, WorkflowAdmissionDecisionKind.Queued)
        {
            Outcome = WorkflowAdmissionOutcomes.Queued
        });

    public void Admitted(string outcome) =>
        Hear(new WorkflowAdmissionDecision(workflowId, WorkflowAdmissionDecisionKind.Admitted) { Outcome = outcome });

    public void Refused(string outcome, string? reason) =>
        Hear(new WorkflowAdmissionDecision(workflowId, WorkflowAdmissionDecisionKind.Refused)
        {
            Outcome = outcome, Reason = reason
        });

    public void Threw(Exception? exception)
    {
        if (callback is null || heard != 0)
            return;

        Hear(exception is WorkflowConcurrencyException
            ? new WorkflowAdmissionDecision(workflowId, WorkflowAdmissionDecisionKind.Refused)
            {
                Outcome = WorkflowAdmissionOutcomes.Errored, Exception = exception
            }
            : new WorkflowAdmissionDecision(workflowId, WorkflowAdmissionDecisionKind.Failed) { Exception = exception });
    }

    private void Hear(WorkflowAdmissionDecision decision)
    {
        if (callback is null || Interlocked.Exchange(ref heard, 1) != 0)
            return;

        try
        {
            callback(decision);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Workflow {WorkflowId}: the admission-decided callback threw; the run is unaffected.",
                workflowId);
        }
    }
}
