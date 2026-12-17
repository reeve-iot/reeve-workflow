using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Core.Execution;

internal sealed class WorkflowResumeSegment(
    WorkflowResumeSeams seams, WorkflowResumeState state, StrongBox<bool> taken, CancellationToken cancellationToken)
{
    private readonly WorkflowResumeEntry ctx = state.Entry;
    private readonly ILogger logger = seams.Logger;
    private readonly WorkflowResumeOptions options = seams.Options;
    private readonly IWorkflowRunStateStore? stateStore = seams.StateStore;
    private readonly IWorkflowSuspensionStore? suspensions = seams.Suspensions;

    private WorkflowRunLease? lease;
    private WorkflowRunHeartbeat? heartbeat;
    private CancellationToken leaseToken;
    private CancellationToken segmentToken;
    private int maxAttempts;
    private int? timeoutSeconds;
    private bool mayParkSleep;
    private string metricsResult = WorkflowRunStatusLabels.Succeeded;
    private WorkflowSuspensionKind? reparkedKind;
    private Exception? lastException;

    public async Task<WorkflowResumeOutcome> RunAsync()
    {
        lease = seams.Coordinators is null
            ? null
            : await TryAcquireForResumeAsync(seams.Coordinators, state.Workflow, cancellationToken).ConfigureAwait(false);
        try
        {
            return await TakeAndWalkAsync().ConfigureAwait(false);
        }
        finally
        {
            await ReleaseAsync().ConfigureAwait(false);
        }
    }

    private static async Task<WorkflowRunLease?> TryAcquireForResumeAsync(
        IWorkflowRunCoordinatorPool pool, Workflow workflow, CancellationToken cancellationToken)
    {
        var coordinator = pool.For(workflow);
        if (!coordinator.TryPinAdmission(out var pin))
        {
            coordinator = pool.For(workflow);
            if (!coordinator.TryPinAdmission(out pin))
                throw new InvalidOperationException("The workflow coordinator was retired during resume.");
        }

        using var pinnedResume = pin;
        return await coordinator.TryAcquireForResumeAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task ReleaseAsync()
    {
        try
        {
            if (heartbeat is not null)
                await heartbeat.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            if (lease is not null)
                await lease.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<WorkflowResumeOutcome> TakeAndWalkAsync()
    {
        leaseToken = lease?.Token ?? CancellationToken.None;

        if (await RefuseTakingAsync().ConfigureAwait(false) is { } refused)
            return refused;

        BeginSleepResumption();

        taken.Value = true;

        await WriteResumeAuditAsync().ConfigureAwait(false);

        heartbeat = WorkflowRunHeartbeat.Start(
            options.HeartbeatInterval, options.RunRecoveryStore, stateStore, state.StateExecutionId, options.ReplicaId,
            lease, logger, options.TimeProvider);
        using var segment = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, leaseToken, heartbeat?.Token ?? CancellationToken.None);
        segmentToken = segment.Token;

        var workflow = state.Workflow;
        var retryPolicy = WorkflowRunAttempt.ParseRetryPolicy(workflow.RetryPolicyJson, WorkflowGraphHelpers.JsonOptions, logger);
        maxAttempts = WorkflowRunAttempt.AttemptsAllowed(retryPolicy);
        timeoutSeconds = workflow.ExecutionTimeoutSeconds;

        using var checkpointPolicyScope = WorkflowCheckpointPolicyScope.Push(WorkflowCheckpointPolicy.For(
            workflow.CheckpointPolicyJson, options.EngineWriteMode, options.HeartbeatInterval,
            options.RecoveryAbandonedAfter, WorkflowGraphHelpers.JsonOptions, logger));

        mayParkSleep = MaySleepParked();

        var attemptNumber = 0;
        while (true)
        {
            attemptNumber++;
            var attempt = new ResumeAttempt(attemptNumber, state.ExecutedOutputs);
            WorkflowRunEnding ending;
            try
            {
                await StartAttemptAsync(attempt, WorkflowRunAttempt.BackoffDelayMs(retryPolicy, attemptNumber)).ConfigureAwait(false);
                RecordResumedSleepNode(attempt);
                ArmWalk();
                var allOutputs = await WalkAsync(attempt).ConfigureAwait(false);
                ending = await CompleteWalkAsync(attempt, allOutputs).ConfigureAwait(false);
            }
            catch (SuspendedWorkflowException suspEx)
            {
                var park = await TryParkAsync(attempt, suspEx).ConfigureAwait(false);
                if (park.Parked)
                    return RecordResuspension(suspEx);

                ending = WorkflowRunEnding.Decide(await ExitOfAttemptAsync(attempt, park.Refusal).ConfigureAwait(false));
            }
            catch (Exception ex)
            {
                ending = WorkflowRunEnding.Decide(await ExitOfAttemptAsync(attempt, ex).ConfigureAwait(false));
            }
            finally
            {
                attempt.Dispose();
            }

            metricsResult = ending.MetricsLabel;
            if (ending.TryAgain)
            {
                await SaveFailedAttemptAsync(attempt, attemptNumber, ending).ConfigureAwait(false);
                continue;
            }

            await ConcludeAsync(attempt, ending).ConfigureAwait(false);
            break;
        }

        return await FinishAsync().ConfigureAwait(false);
    }

    private async Task<WorkflowResumeOutcome?> RefuseTakingAsync()
    {
        if (seams.Coordinators is not null && lease is null)
        {
            logger.ExecutionLeftParkedWithoutFreePlace(ctx.ExecutionLogId, ctx.WorkflowId, state.Workflow.Mode);
            return WorkflowResumeOutcome.Deferred;
        }

        if (stateStore != null && state.StateExecutionId.HasValue
            && await FenceAsync(state.StateExecutionId.Value).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        if (ctx.Row is not null && stateStore != null && state.StateExecutionId.HasValue)
            await WorkflowRunEndings.CloseWaitsAsync(suspensions, ctx.ExecutionLogId, logger).ConfigureAwait(false);

        return null;
    }

    private Task<WorkflowResumeOutcome?> FenceAsync(Guid stateExecutionId) =>
        ctx.Row is { } claimed
            ? seams.Fences.FenceCheckpointAsync(stateExecutionId, ctx, claimed)
            : seams.Fences.FenceAsync(stateExecutionId, ctx, state.ResumeVariablesJson, nested: state.Continuation.Count > 0);

    private void BeginSleepResumption()
    {
        if (ctx.SleepWakesAt is { } wakesAt && state.StateExecutionId is { } asleep)
            WorkflowSleepResumption.Begin(asleep, ctx.BlockId, wakesAt);
    }

    private async Task WriteResumeAuditAsync()
    {
        var resumeAuditKind = ctx.Kind is { } kind
            ? WorkflowResumeDecisions.ResolveResumeAuditKind(
                kind, state.AuditOutputs ?? WorkflowSubRunOutcomes.Audited(state.SubRunAnswer))
            : WorkflowAuditEventKinds.ReenteredByRecovery;

        try
        {
            await state.Scope.Audit.WriteAsync(new WorkflowAuditEvent(
                Kind: resumeAuditKind,
                ActorId: null,
                SubjectId: ctx.ExecutionLogId,
                Data: new
                {
                    suspensionId = ctx.SuspensionId,
                    executionId = ctx.ExecutionLogId,
                    workflowId = ctx.WorkflowId,
                    blockId = ctx.BlockId,
                    resumeReason = resumeAuditKind
                }),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception auditEx)
        {
            logger.LogWarning(auditEx, "failed to write resume audit event.");
        }
    }

    private bool MaySleepParked() =>
        options.ParkSleepWhenAtLeast is not null && suspensions is IWorkflowParkedSleepStore
        && stateStore is not null && state.StateExecutionId.HasValue
        && WorkflowDurableSleep.ParksIn(state.Workflow.Mode)
        && !WorkflowDurableSleep.HoldsRunStateInProcess(timeoutSeconds, maxAttempts);

    private async Task StartAttemptAsync(ResumeAttempt attempt, int delayMs)
    {
        if (delayMs > 0)
            await Task.Delay(delayMs, segmentToken).ConfigureAwait(false);
        if (timeoutSeconds is > 0)
            attempt.TimeoutSource = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds.Value), options.TimeProvider ?? TimeProvider.System);
        attempt.Source = CancellationTokenSource.CreateLinkedTokenSource(
            segmentToken, attempt.TimeoutSource?.Token ?? CancellationToken.None);
    }

    private void RecordResumedSleepNode(ResumeAttempt attempt)
    {
        if (ctx.Kind == WorkflowSuspensionKind.Sleep && state.BlockOutputs is not null
            && state.Definition.Nodes.FirstOrDefault(node => node.Id == ctx.BlockId) is { } sleepNode)
        {
            seams.GraphExecutor.RecordResumedNode(sleepNode, ctx.WorkflowId, ctx.ExecutionLogId, state.BlockOutputs!,
                ctx.SuspendedAtUtc, attempt.LogEntries, attempt.ExecutionSteps, options.TraceMode);
        }
    }

    private void ArmWalk()
    {
        if (state.StateExecutionId is { } writesFor)
            WorkflowRunWrites.Begin(writesFor, recoverable: options.RecoveryReentersRuns,
                rowNamesEntry: ctx.Row is not null || WorkflowRunWrites.Find(writesFor)?.RowNamesEntry == true,
                caller: cancellationToken);

        WorkflowSubRunResumeScope.Swap(
            state.StartedARun ? WorkflowSubRunOutcomes.Read(ctx.BlockId, ctx.OutcomeJson) : null);
        WorkflowResumedFailure.Swap(state.ResumedFailure is null
            ? null
            : new WorkflowResumedFailure.Armed(ctx.ExecutionLogId, ctx.BlockId, state.ResumedFailure));

        WorkflowRunContinuationScope.Swap(state.Continuation.Count == 0 || state.ContinuationRoot is null
            ? null
            : new WorkflowRunContinuationScope.Armed(ctx.ExecutionLogId, state.ContinuationRoot, state.Continuation));
    }

    private async Task<Dictionary<string, IReadOnlyDictionary<string, object?>>> WalkAsync(ResumeAttempt attempt)
    {
        while (true)
        {
            try
            {
                return await seams.GraphExecutor.ExecuteGraphAsync(
                    attempt.Outputs, ctx.WorkflowId, ctx.ExecutionLogId,
                    state.Workflow.CreatedByUserId,
                    state.Scope.Services, attempt.LogEntries, attempt.ExecutionSteps, options.TraceMode,
                    debugMode: false,
                    iterationIndex: null, callStackJson: null, depth: 0,
                    visitedNodeIds: [],
                    isInsideTryCatch: false,
                    inputParametersForRun: state.InputParameters,
                    triggerIdForRun: state.TriggerIdForRun,
                    triggerEnvelopeForRun: state.TriggerEnvelopeForRun,
                    cancellationToken: attempt.Source!.Token,
                    stateExecutionId: state.StateExecutionId,
                    debugHook: null,
                    debugCounter: null,
                    mayParkSleep: mayParkSleep,
                    parameterSignature: WorkflowExecutionHelpers.RootSignature(state.PinnedVersion.InputParametersJson),
                    compiled: state.RootWalk)
                    .ConfigureAwait(false);
            }
            catch (SuspendedWorkflowException sleepEx) when (
                sleepEx.SuspendResult.Kind == WorkflowSuspensionKind.Sleep && mayParkSleep && suspensions is not null)
            {
                var pre = await PreParkAsync(attempt, sleepEx).ConfigureAwait(false);

                if (!pre.SleepHere)
                {
                    attempt.PersistedSleep = pre.Persisted;
                    throw;
                }

                mayParkSleep = false;
            }
        }
    }

    private Task<WorkflowDurableSleep.PreParkResult> PreParkAsync(ResumeAttempt attempt, SuspendedWorkflowException sleepEx) =>
        WorkflowDurableSleep.PreParkAsync(new WorkflowDurableSleep.PreParkRequest
        {
            Suspensions = suspensions!,
            ParkedSleeps = suspensions as IWorkflowParkedSleepStore,
            StateStore = stateStore!,
            Heartbeat = heartbeat,
            Sleep = sleepEx,
            WorkflowId = ctx.WorkflowId,
            ExecutionLogId = ctx.ExecutionLogId,
            StateExecutionId = state.StateExecutionId,
            ReplicaId = options.ReplicaId,
            ExecutionSteps = attempt.ExecutionSteps,
            StateRowTimeout = options.StateRowTimeout
        }, logger);

    private async Task<WorkflowRunEnding> CompleteWalkAsync(
        ResumeAttempt attempt, Dictionary<string, IReadOnlyDictionary<string, object?>> allOutputs)
    {
        var resumeOutputs = WorkflowExecutionHelpers.BuildResultOutputs(allOutputs, state.RootWalk);
        attempt.WalkDone = true;

        state.ExecutionLog.Complete(WorkflowExecutionStatus.Succeeded, DateTimeOffset.UtcNow,
            outputsJson: PayloadSanitizer.SerializeAndSanitize(resumeOutputs, options.MaxPayloadValueBytes));
        if (await ShouldStoreRawResultForParentAsync().ConfigureAwait(false))
            state.ExecutionLog.RecordResultForParent(SerializeRawResult(resumeOutputs));
        await state.Scope.Journal.SaveRunDetailsAsync(
            ctx.ExecutionLogId, recordLogEntries: false, attempt.LogEntries, attempt.ExecutionSteps, CancellationToken.None)
            .ConfigureAwait(false);
        return WorkflowRunEnding.Decide(await ExitOfAttemptAsync(attempt, null).ConfigureAwait(false));
    }

    private async Task<WorkflowRunParking.Result> TryParkAsync(ResumeAttempt attempt, SuspendedWorkflowException suspEx)
    {
        try
        {
            await state.Scope.Journal.SaveRunDetailsAsync(
                ctx.ExecutionLogId, recordLogEntries: false, attempt.LogEntries, attempt.ExecutionSteps, CancellationToken.None)
                .ConfigureAwait(false);

            return await WorkflowRunParking.ParkAsync(new WorkflowRunParking.Request
            {
                Persisted = attempt.PersistedSleep,
                RowAlreadyParked = attempt.PersistedSleep is not null,
                StateStore = stateStore,
                Suspensions = suspensions,
                ParkSignal = options.ParkSignal,
                Heartbeat = heartbeat,
                ReplicaId = options.ReplicaId,
                StateExecutionId = state.StateExecutionId,
                ParentExecutionId = state.Payload.ParentExecutionId,
                ExecutionLogId = ctx.ExecutionLogId,
                WorkflowId = ctx.WorkflowId,
                Suspended = suspEx,
                VariablesJson = state.ResumeVariablesJson
            }, logger).ConfigureAwait(false);
        }
        catch (Exception parkEx)
        {
            return new WorkflowRunParking.Result(false, parkEx);
        }
    }

    private WorkflowResumeOutcome RecordResuspension(SuspendedWorkflowException suspEx)
    {
        logger.WorkflowResuspendedAfterResume(ctx.WorkflowId, suspEx.BlockId);
        reparkedKind = suspEx.SuspendResult.Kind;
        metricsResult = WorkflowRunStatusLabels.Succeeded;
        CountTheSegment();
        return WorkflowResumeOutcome.Resumed;
    }

    private async Task<WorkflowRunExit> ExitOfAttemptAsync(ResumeAttempt attempt, Exception? thrown)
    {
        var callerCancelled = cancellationToken.IsCancellationRequested;
        var hostStopping = options.HostStopping.IsCancellationRequested;
        var budgetLost = heartbeat?.BudgetLost == true;
        var mayHandOver = options.HandOverOnStop && stateStore != null && state.StateExecutionId.HasValue
            && !attempt.WalkDone && ((callerCancelled && hostStopping) || budgetLost)
            && !await DispatchedByAnotherRunAsync(state.StateExecutionId.Value).ConfigureAwait(false);
        return new WorkflowRunExit
        {
            WorkflowId = ctx.WorkflowId,
            RunRow = stateStore is null ? null : state.StateExecutionId,
            Thrown = thrown,
            WalkDone = attempt.WalkDone,
            RowLostByBeat = heartbeat?.RowLoss,
            BudgetLostByBeat = budgetLost,
            CallerCancelled = callerCancelled,
            HostStopping = hostStopping,
            LeaseCancelled = leaseToken.IsCancellationRequested,
            TimeoutFired = attempt.TimeoutSource?.IsCancellationRequested == true,
            TimeoutSeconds = timeoutSeconds,
            Mode = lease?.Mode ?? state.Workflow.Mode,
            MayHandOver = mayHandOver,
            AttemptNumber = attempt.Number,
            MaxAttempts = maxAttempts
        };
    }

    private async Task SaveFailedAttemptAsync(ResumeAttempt attempt, int attemptNumber, WorkflowRunEnding ending)
    {
        await WorkflowRunEndings.QuietlyAsync(() => state.Scope.Journal.SaveRunDetailsAsync(
                ctx.ExecutionLogId, recordLogEntries: false, attempt.LogEntries, attempt.ExecutionSteps, CancellationToken.None),
            logger, "save the failed attempt of", ctx.ExecutionLogId).ConfigureAwait(false);
        logger.LogWarning(ending.Error,
            "resumed segment of execution {ExecutionLogId} failed on attempt {Attempt} of {MaxAttempts}; trying it again.",
            ctx.ExecutionLogId, attemptNumber, maxAttempts);
    }

    private async Task ConcludeAsync(ResumeAttempt attempt, WorkflowRunEnding decided)
    {
        await (heartbeat?.StopAsync() ?? Task.CompletedTask).ConfigureAwait(false);
        var ending = await WorkflowRunEndings.EndRowAsync(decided, stateStore, state.StateExecutionId, ctx.WorkflowId, options.ReplicaId, logger)
            .ConfigureAwait(false);
        metricsResult = ending.MetricsLabel;
        if (ending.ClosesWaits)
            await WorkflowRunEndings.CloseWaitsAsync(suspensions, ctx.ExecutionLogId, logger).ConfigureAwait(false);

        if (ending.Phase == WorkflowRunPhase.Finished)
            RecordFinished(ending);
        else
            await RecordEndedAsync(attempt, ending).ConfigureAwait(false);
    }

    private void RecordFinished(WorkflowRunEnding ending)
    {
        lastException = null;
        if (ending.Error is null)
            return;

        logger.LogError(ending.Error,
            "execution {ExecutionLogId} finished its resumed segment, but what it did could not all be recorded.",
            ctx.ExecutionLogId);
        if (state.ExecutionLog.Status == WorkflowExecutionStatus.Running)
            state.ExecutionLog.Complete(WorkflowExecutionStatus.Succeeded, DateTimeOffset.UtcNow);
    }

    private static Exception? FailureToLog(WorkflowRunEnding ending)
    {
        if (ending.Phase is WorkflowRunPhase.Stopped or WorkflowRunPhase.Cancelled
            or WorkflowRunPhase.HandedOver or WorkflowRunPhase.Superseded)
        {
            return null;
        }

        return ending.Error is WorkflowNodeExecutionException { InnerException: { } cause } ? cause : ending.Error;
    }

    private async Task RecordEndedAsync(ResumeAttempt attempt, WorkflowRunEnding ending)
    {
        lastException = FailureToLog(ending);
        if (await WorkflowRunEndings.EntryGoesOnAsync(ending, stateStore, state.StateExecutionId, ctx.ExecutionLogId, logger)
                .ConfigureAwait(false))
        {
            if (ending.Phase == WorkflowRunPhase.HandedOver && ending.JournalMessage is { } handedOver)
                state.ExecutionLog.NoteHandedOver(handedOver);
        }
        else
        {
            state.ExecutionLog.Complete(ending.JournalStatus, DateTimeOffset.UtcNow, ending.JournalMessage);
        }

        await WorkflowRunEndings.QuietlyAsync(() => state.Scope.Journal.SaveRunDetailsAsync(
                ctx.ExecutionLogId, recordLogEntries: false, attempt.LogEntries, attempt.ExecutionSteps, CancellationToken.None),
            logger, "save the ending of", ctx.ExecutionLogId).ConfigureAwait(false);
    }

    private async Task<WorkflowResumeOutcome> FinishAsync()
    {
        try
        {
            await state.Scope.Journal.SaveRunAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception saveEx)
        {
            logger.LogError(saveEx,
                "failed to save execution log completion for {ExecutionLogId}.",
                ctx.ExecutionLogId);
        }

        CountTheSegment();

        if (lastException != null)
        {
            logger.LogError(lastException,
                "workflow {WorkflowId} execution {ExecutionLogId} failed after resume.",
                ctx.WorkflowId, ctx.ExecutionLogId);
        }

        return WorkflowResumeOutcome.Resumed;
    }

    private void CountTheSegment()
    {
        state.ResumedFor.Stop();
        try
        {
            if (ctx.Kind is { } resolved)
                seams.Metrics.RecordSuspensionResolved(
                    resolved.ToString(), metricsResult, (DateTimeOffset.UtcNow - ctx.SuspendedAtUtc).TotalSeconds);

            if (reparkedKind is { } kind)
                seams.Metrics.RecordSuspensionStarted(kind.ToString());
            else
                seams.Metrics.RecordExecutionCompleted(metricsResult, state.ResumedFor.Elapsed.TotalSeconds);
        }
        catch (Exception metricEx)
        {
            logger.LogWarning(metricEx, "execution {ExecutionLogId}: the ending of a resumed segment could not be counted.",
                ctx.ExecutionLogId);
        }
    }

    private async Task<bool> DispatchedByAnotherRunAsync(Guid stateExecutionId)
    {
        try
        {
            var row = await stateStore!.GetAsync(stateExecutionId, CancellationToken.None).ConfigureAwait(false);
            return row?.ParentExecutionId is not null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Could not read whether run state row {StateExecutionId} was dispatched by another run; it is handed over.",
                stateExecutionId);
            return false;
        }
    }

    private async Task<bool> ShouldStoreRawResultForParentAsync()
    {
        var stateExecutionId = state.StateExecutionId;
        var payloadParentExecutionId = state.Payload.ParentExecutionId;
        if (stateStore is null || stateExecutionId is null)
            return payloadParentExecutionId is not null;

        try
        {
            var row = await stateStore.GetAsync(stateExecutionId.Value, CancellationToken.None).ConfigureAwait(false);
            return row is null ? payloadParentExecutionId is not null : row.ParentExecutionId is not null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Could not read whether run state row {StateExecutionId} was dispatched; preserving its result for the parent.",
                stateExecutionId);
            return true;
        }
    }

    private string? SerializeRawResult(IReadOnlyDictionary<string, object?> resultOutputs)
    {
        try { return PersistedValueCodec.WriteAnswer(resultOutputs, state.RootWalk.Canvas.OutputTypes); }
        catch (Exception ex) when (ExpressionJsonValue.Unwritable(ex)) { return null; }
    }

    private sealed class ResumeAttempt(int number, Dictionary<string, IReadOnlyDictionary<string, object?>> executedOutputs)
        : IDisposable
    {
        public int Number { get; } = number;

        public List<WorkflowExecutionLogEntry> LogEntries { get; } = [];

        public List<WorkflowExecutionStep> ExecutionSteps { get; } = [];

        public Dictionary<string, IReadOnlyDictionary<string, object?>> Outputs { get; } = new(executedOutputs);

        public bool WalkDone { get; set; }

        public WorkflowSuspension? PersistedSleep { get; set; }

        public CancellationTokenSource? TimeoutSource { get; set; }

        public CancellationTokenSource? Source { get; set; }

        public void Dispose()
        {
            Source?.Dispose();
            TimeoutSource?.Dispose();
        }
    }
}
