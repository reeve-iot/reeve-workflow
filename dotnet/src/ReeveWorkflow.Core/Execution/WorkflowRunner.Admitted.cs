using System.Diagnostics;
using Microsoft.Extensions.Logging;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Core.Execution;

public sealed partial class WorkflowRunner
{
    private sealed class AdmittedRun(WorkflowRunner owner)
    {
        private readonly Stopwatch sw = Stopwatch.StartNew();
        private WorkflowRetryPolicy? retryPolicy;
        private int? timeoutSeconds;
        private int maxAttempts;
        private CancellationToken leaseToken = CancellationToken.None;
        private string metricsResult = WorkflowRunStatusLabels.Failed;
        private WorkflowSuspensionKind? parkedKind;
        private bool mayParkSleep;
        private IReadOnlyDictionary<string, object?> resultOutputs = new Dictionary<string, object?>();

        public required IWorkflowRunScope Scope { get; init; }

        public required WorkflowAdmissionResult Admission { get; init; }

        public required Guid WorkflowId { get; init; }

        public Guid? AutomationId { get; init; }

        public Guid? TriggerId { get; init; }

        public Guid? ParentExecutionId { get; init; }

        public int? IterationIndex { get; init; }

        public string? CallStackJson { get; init; }

        public IReadOnlyDictionary<string, object?>? Seed { get; init; }

        public TriggerEnvelope? TriggerEnvelope { get; init; }

        public LiveParkedSleeps? ParkedSleeps { get; init; }

        public bool DebugMode { get; init; }

        public Guid? DebugSessionId { get; init; }

        public WorkflowSubRunOutcome? ReportTo { get; init; }

        public Activity? WorkflowActivity { get; init; }

        public required CancellationToken CancellationToken { get; init; }

        private Workflow Workflow => Admission.Workflow!;

        private WorkflowVersion EffectiveVersion => Admission.EffectiveVersion!;

        private WorkflowRunLease Lease => Admission.Decision!.Lease!;

        private bool HandsOver => owner.options.HandOverOnStop && ParentExecutionId is null;

        public async Task<WorkflowRunResult> ExecuteAsync()
        {
            retryPolicy = WorkflowRunAttempt.ParseRetryPolicy(
                Workflow.RetryPolicyJson, WorkflowGraphHelpers.JsonOptions, owner.logger);

            using var checkpointPolicyScope = WorkflowCheckpointPolicyScope.Push(WorkflowCheckpointPolicy.For(
                Workflow.CheckpointPolicyJson, owner.options.EngineWriteMode, owner.options.HeartbeatInterval,
                owner.options.RecoveryAbandonedAfter, WorkflowGraphHelpers.JsonOptions, owner.logger));
            timeoutSeconds = Workflow.ExecutionTimeoutSeconds;
            maxAttempts = WorkflowRunAttempt.AttemptsAllowed(retryPolicy);

            try
            {
                leaseToken = Lease.Token;

                await CancelParkedSleepersOfRestartAsync().ConfigureAwait(false);
                return await AttemptsAsync().ConfigureAwait(false);
            }
            finally
            {
                await EndRunAsync().ConfigureAwait(false);
            }
        }

        private async Task CancelParkedSleepersOfRestartAsync()
        {
            if (ParkedSleeps is null || Admission.Decision!.Mode != WorkflowMode.Restart)
                return;

            try
            {
                await owner.CancelParkedSleepersAsync(ParkedSleeps, WorkflowId, CancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (CancellationToken.IsCancellationRequested)
            {
                metricsResult = WorkflowRunStatusLabels.Cancelled;
                throw;
            }
        }

        private async Task EndRunAsync()
        {
            sw.Stop();

            try
            {
                if (parkedKind is { } kind)
                    owner.metrics.RecordSuspensionStarted(kind.ToString());
                else
                    owner.metrics.RecordExecutionCompleted(metricsResult, sw.Elapsed.TotalSeconds);
            }
            catch (Exception metricEx)
            {
                owner.logger.LogWarning(metricEx, "Workflow {WorkflowId}: the ending of a run could not be counted.", WorkflowId);
            }
            WorkflowActivity?.SetTag("workflow.result", metricsResult);
            if (metricsResult != WorkflowRunStatusLabels.Succeeded)
                WorkflowActivity?.SetStatus(ActivityStatusCode.Error, metricsResult);

            await Lease.DisposeAsync().ConfigureAwait(false);
        }

        private async Task<WorkflowRunResult> AttemptsAsync()
        {
            var attemptNumber = 0;
            while (true)
            {
                attemptNumber++;
                var attempt = new RunAttempt(attemptNumber);
                await OpenAttemptAsync(attempt).ConfigureAwait(false);
                PrepareAttempt(attempt);

                WorkflowRunEnding? ending = null;
                try
                {
                    var executedOutputs = ReadyWalk(attempt);
                    BeginRunWrites(attempt, executedOutputs);
                    await CompleteWalkAsync(attempt, executedOutputs).ConfigureAwait(false);
                    ending = WorkflowRunEnding.Decide(ExitOf(attempt, null));
                }
                catch (SuspendedWorkflowException suspEx)
                {
                    ending = await ParkOrEndAsync(attempt, suspEx).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    ending = WorkflowRunEnding.Decide(ExitOf(attempt, ex));
                }
                finally
                {
                    ending = await FinishAttemptAsync(attempt, ending).ConfigureAwait(false);
                }

                if (await ResultOfAttemptAsync(attempt, ending).ConfigureAwait(false) is { } result)
                    return result;
            }
        }

        private async Task OpenAttemptAsync(RunAttempt attempt)
        {
            attempt.ExecutionLog = new WorkflowExecutionLog(
                attempt.ExecutionId, AutomationId, WorkflowId, EffectiveVersion.Id, TriggerId,
                WorkflowExecutionStatus.Running, DateTimeOffset.UtcNow, attempt.Number);

            await Scope.Journal.OpenRunAsync(attempt.ExecutionLog, CancellationToken).ConfigureAwait(false);

            try
            {
                await BeginRowAndDebugAsync(attempt).ConfigureAwait(false);
            }
            catch (Exception beginEx)
            {
                await AbandonBeganAttemptAsync(attempt, beginEx).ConfigureAwait(false);
                throw;
            }
        }

        private async Task BeginRowAndDebugAsync(RunAttempt attempt)
        {
            if (owner.stateStore != null)
            {
                attempt.StateExecutionId = await owner.stateStore.BeginAsync(new WorkflowRunStateBegin
                {
                    WorkflowId = WorkflowId,
                    WorkflowVersion = EffectiveVersion.VersionNumber,
                    VariablesJson = WorkflowVariablesEncoder.Encode(Seed),
                    TriggerSource = TriggerSource(),
                    OwnedByReplicaId = owner.options.ReplicaId,
                    PinnedVersionsJson = Admission.PinManifestJson,
                    ParentExecutionId = ParentExecutionId
                }, CancellationToken).ConfigureAwait(false);
            }

            if (attempt.Number == 1 && DebugSessionId.HasValue && owner.debugSessions is not null)
            {
                attempt.DebugBound = true;
                await owner.debugSessions.BindToRunAsync(DebugSessionId.Value, attempt.ExecutionId, CancellationToken)
                    .ConfigureAwait(false);

                await owner.debugSessions.MarkRunningAsync(DebugSessionId.Value, CancellationToken)
                    .ConfigureAwait(false);
            }
        }

        private string TriggerSource()
        {
            if (TriggerId.HasValue)
                return $"trigger:{TriggerId}";

            return AutomationId.HasValue ? $"automation:{AutomationId}" : "manual";
        }

        private async Task AbandonBeganAttemptAsync(RunAttempt attempt, Exception beginEx)
        {
            await owner.AbandonAttemptAsync(Scope, attempt.ExecutionLog, attempt.StateExecutionId, beginEx).ConfigureAwait(false);
            if (!attempt.DebugBound)
                return;

            try
            {
                await ReleaseDebugHookAsync(attempt.ExecutionId, beginEx is OperationCanceledException
                    ? WorkflowRunStatusLabels.Cancelled : WorkflowRunStatusLabels.Failed).ConfigureAwait(false);
            }
            catch (Exception releaseEx)
            {
                owner.logger.LogWarning(releaseEx, "Failed to release the debug hook of execution {ExecutionId}.", attempt.ExecutionId);
            }
        }

        private async Task ReleaseDebugHookAsync(Guid runExecutionId, string runStatus) =>
            await (owner.debugSessions?.ReleaseHookAsync(runExecutionId, runStatus, CancellationToken.None)
                ?? Task.CompletedTask).ConfigureAwait(false);

        private void PrepareAttempt(RunAttempt attempt)
        {
            attempt.DebugHook = owner.debugSessions?.HookFor(attempt.ExecutionId);
            attempt.DebugCounter = attempt.DebugHook is not null ? new DebugPausedCounter() : null;
            attempt.KillToken = attempt.DebugHook?.KillToken ?? CancellationToken.None;
            if (attempt.DebugHook is not null)
            {
                WorkflowActivity?.SetTag("workflow.debug.session_id", "bound");
            }

            attempt.Heartbeat = WorkflowRunHeartbeat.Start(
                owner.options.HeartbeatInterval, owner.options.RunRecoveryStore, owner.stateStore, attempt.StateExecutionId,
                owner.options.ReplicaId, Admission.Decision!.Lease, owner.logger, owner.options.TimeProvider);
        }

        private Dictionary<string, IReadOnlyDictionary<string, object?>>? ReadyWalk(RunAttempt attempt)
        {
            var definition = ReadDefinition();
            if (definition.Nodes.Count != 0)
                return PrepareWalk(attempt, definition);

            attempt.WalkDone = true;
            attempt.ExecutionLog.Complete(WorkflowExecutionStatus.Succeeded, DateTimeOffset.UtcNow);
            return null;
        }

        private async Task CompleteWalkAsync(
            RunAttempt attempt, Dictionary<string, IReadOnlyDictionary<string, object?>>? executedOutputs)
        {
            if (executedOutputs is not null)
                await WalkAndCompleteAsync(attempt, executedOutputs).ConfigureAwait(false);

            await SaveRunDetailsAsync(Scope, DebugMode, attempt.LogEntries, attempt.ExecutionSteps, attempt.ExecutionId, CancellationToken.None)
                .ConfigureAwait(false);
        }

        private WorkflowDefinition ReadDefinition()
        {
            WorkflowDefinition? definition;
            try
            {
                var cached = WorkflowVersionDataCache.Get(EffectiveVersion);
                if (cached.ParseFailure is { } parseFailure)
                    throw parseFailure.CreateException();
                definition = cached.Definition;
            }
            catch (System.Text.Json.JsonException jsonEx)
            {
                throw new InvalidWorkflowDefinitionException("the stored definition is not a valid workflow graph", jsonEx);
            }
            return definition
                ?? throw new InvalidWorkflowDefinitionException("the stored definition is the JSON literal null, not a workflow graph");
        }

        private Dictionary<string, IReadOnlyDictionary<string, object?>> PrepareWalk(RunAttempt attempt, WorkflowDefinition definition)
        {
            var heartbeatToken = attempt.Heartbeat?.Token ?? CancellationToken.None;
            if (timeoutSeconds.HasValue && timeoutSeconds.Value > 0)
            {
                attempt.TimeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds.Value), owner.options.TimeProvider ?? TimeProvider.System);
                attempt.Cts = CancellationTokenSource.CreateLinkedTokenSource(
                    leaseToken, attempt.TimeoutCts.Token, heartbeatToken, attempt.KillToken);
            }
            else
            {
                attempt.Cts = CancellationTokenSource.CreateLinkedTokenSource(
                    leaseToken, heartbeatToken, attempt.KillToken);
            }

            var executedOutputs = new Dictionary<string, IReadOnlyDictionary<string, object?>>();
            var seedInputs = Seed ?? new Dictionary<string, object?>();
            foreach (var node in definition.Nodes.Where(n => n.BlockTypeId == WorkflowGraphHelpers.WorkflowInputBlockTypeId))
            {
                executedOutputs[node.Id] = seedInputs;
            }

            mayParkSleep = ParkedSleeps is not null && owner.stateStore is not null && ParentExecutionId is null
                && WorkflowDurableSleep.ParksIn(Workflow.Mode) && !DebugMode
                && !WorkflowDurableSleep.HoldsRunStateInProcess(timeoutSeconds, maxAttempts);
            return executedOutputs;
        }

        private void BeginRunWrites(
            RunAttempt attempt, Dictionary<string, IReadOnlyDictionary<string, object?>>? executedOutputs)
        {
            if (executedOutputs is not null && attempt.StateExecutionId is { } writesFor)
                WorkflowRunWrites.Begin(writesFor,
                    recoverable: owner.options.RecoveryReentersRuns && ParentExecutionId is null,
                    caller: CancellationToken);
        }

        private async Task WalkAndCompleteAsync(
            RunAttempt attempt, Dictionary<string, IReadOnlyDictionary<string, object?>> executedOutputs)
        {
            var compiled = CompiledWalk.Root(Admission.Program!);
            var allOutputs = await WalkAsync(attempt, executedOutputs, compiled).ConfigureAwait(false);

            resultOutputs = WorkflowExecutionHelpers.BuildResultOutputs(allOutputs, compiled);
            attempt.WalkDone = true;

            attempt.ExecutionLog.Complete(WorkflowExecutionStatus.Succeeded, DateTimeOffset.UtcNow,
                outputsJson: PayloadSanitizer.SerializeAndSanitize(resultOutputs, owner.options.MaxPayloadValueBytes));
            if (ParentExecutionId is not null)
                attempt.ExecutionLog.RecordResultForParent(SerializeRawResult(resultOutputs, compiled));
        }

        private async Task<Dictionary<string, IReadOnlyDictionary<string, object?>>> WalkAsync(
            RunAttempt attempt, Dictionary<string, IReadOnlyDictionary<string, object?>> executedOutputs, CompiledWalk compiled)
        {
            while (true)
            {
                try
                {
                    return await owner.graphExecutor.ExecuteGraphAsync(
                        executedOutputs, WorkflowId, attempt.ExecutionId, Workflow.CreatedByUserId,
                        Scope.Services, attempt.LogEntries, attempt.ExecutionSteps, owner.options.TraceMode, DebugMode,
                        IterationIndex, CallStackJson, 0, [], false,
                        Seed, TriggerId, TriggerEnvelope, attempt.Cts!.Token, compiled,
                        debugHook: attempt.DebugHook, debugCounter: attempt.DebugCounter,
                        stateExecutionId: attempt.StateExecutionId,
                        mayParkSleep: mayParkSleep,
                        parameterSignature: WorkflowExecutionHelpers.RootSignature(EffectiveVersion.InputParametersJson))
                        .ConfigureAwait(false);
                }
                catch (SuspendedWorkflowException sleepEx) when (
                    sleepEx.SuspendResult.Kind == WorkflowSuspensionKind.Sleep && mayParkSleep && owner.suspensions is not null)
                {
                    var pre = await WorkflowDurableSleep.PreParkAsync(new WorkflowDurableSleep.PreParkRequest
                    {
                        Suspensions = owner.suspensions,
                        ParkedSleeps = ParkedSleeps,
                        StateStore = owner.stateStore!,
                        Heartbeat = attempt.Heartbeat,
                        Sleep = sleepEx,
                        WorkflowId = WorkflowId,
                        ExecutionLogId = attempt.ExecutionId,
                        StateExecutionId = attempt.StateExecutionId,
                        ReplicaId = owner.options.ReplicaId,
                        ExecutionSteps = attempt.ExecutionSteps
                    }, owner.logger).ConfigureAwait(false);

                    if (!pre.SleepHere)
                    {
                        attempt.PersistedSleep = pre.Persisted;
                        throw;
                    }

                    mayParkSleep = false;
                }
            }
        }

        private async Task<WorkflowRunEnding?> ParkOrEndAsync(RunAttempt attempt, SuspendedWorkflowException suspEx)
        {
            try
            {
                await SaveRunDetailsAsync(Scope, DebugMode, attempt.LogEntries, attempt.ExecutionSteps, attempt.ExecutionId, CancellationToken.None)
                    .ConfigureAwait(false);

                var park = await WorkflowRunParking.ParkAsync(new WorkflowRunParking.Request
                {
                    Persisted = attempt.PersistedSleep,
                    RowAlreadyParked = attempt.PersistedSleep is not null,
                    StateStore = owner.stateStore,
                    Suspensions = owner.suspensions,
                    ParkSignal = owner.options.ParkSignal,
                    Heartbeat = attempt.Heartbeat,
                    ReplicaId = owner.options.ReplicaId,
                    StateExecutionId = attempt.StateExecutionId,
                    ParentExecutionId = ParentExecutionId,
                    ExecutionLogId = attempt.ExecutionId,
                    WorkflowId = WorkflowId,
                    Suspended = suspEx,
                    VariablesJson = "{}"
                }, owner.logger).ConfigureAwait(false);

                if (!park.Parked)
                    return WorkflowRunEnding.Decide(ExitOf(attempt, park.Refusal));

                parkedKind = suspEx.SuspendResult.Kind;
                metricsResult = WorkflowRunStatusLabels.Succeeded;
                return null;
            }
            catch (Exception parkEx)
            {
                return WorkflowRunEnding.Decide(ExitOf(attempt, parkEx));
            }
        }

        private async Task<WorkflowRunEnding?> FinishAttemptAsync(RunAttempt attempt, WorkflowRunEnding? ending)
        {
            try
            {
                if (attempt.Heartbeat is not null)
                    await attempt.Heartbeat.StopAsync().ConfigureAwait(false);
                attempt.Cts?.Dispose();
                attempt.TimeoutCts?.Dispose();
                if (ending is null)
                    return null;

                ending = await owner.CarryOutAsync(ending, Scope, attempt.ExecutionLog, attempt.StateExecutionId, attempt.ExecutionId,
                    DebugMode, attempt.LogEntries, attempt.ExecutionSteps).ConfigureAwait(false);
                metricsResult = ending.MetricsLabel;
                return ending;
            }
            finally
            {
                await ReleaseAttemptHoldsAsync(attempt).ConfigureAwait(false);
            }
        }

        private async Task ReleaseAttemptHoldsAsync(RunAttempt attempt)
        {
            if (attempt.Heartbeat is not null)
                await attempt.Heartbeat.DisposeAsync().ConfigureAwait(false);
            if (attempt.DebugHook is not null)
            {
                WorkflowActivity?.SetTag("workflow.debug.paused_count", attempt.DebugCounter?.Value ?? 0);
                await ReleaseDebugHookAsync(attempt.ExecutionId, metricsResult).ConfigureAwait(false);
            }
        }

        private WorkflowRunExit ExitOf(RunAttempt attempt, Exception? thrown) => new()
        {
            WorkflowId = WorkflowId,
            RunRow = attempt.StateExecutionId,
            Thrown = thrown,
            WalkDone = attempt.WalkDone,
            RowLostByBeat = attempt.Heartbeat?.RowLoss,
            BudgetLostByBeat = attempt.Heartbeat?.BudgetLost == true,
            DebugKilled = attempt.KillToken.IsCancellationRequested,
            CallerCancelled = CancellationToken.IsCancellationRequested,
            HostStopping = owner.options.HostStopping.IsCancellationRequested,
            LeaseCancelled = leaseToken.IsCancellationRequested,
            TimeoutFired = attempt.TimeoutCts?.IsCancellationRequested == true,
            TimeoutSeconds = timeoutSeconds,
            Mode = Lease.Mode,
            MayHandOver = HandsOver && attempt.StateExecutionId.HasValue,
            AttemptNumber = attempt.Number,
            MaxAttempts = maxAttempts
        };

        private async Task<WorkflowRunResult?> ResultOfAttemptAsync(RunAttempt attempt, WorkflowRunEnding? ending)
        {
            if (ending is null)
            {
                ReportTo?.Report(parked: true, attempt.ExecutionId);
                return new WorkflowRunResult(WorkflowRunOutcome.Ran(resultOutputs), WorkflowRunPhase.Parked, null);
            }

            if (!ending.TryAgain)
            {
                ReportTo?.Report(parked: false, attempt.ExecutionId);
                return new WorkflowRunResult(
                    WorkflowRunOutcome.Ran(resultOutputs), ending.Phase, ending.Error, ending.RowWriteFailed);
            }

            return await RetryOrStopAsync(attempt, ending).ConfigureAwait(false);
        }

        private async Task<bool> BackoffCutShortByCallerAsync(int delayMs)
        {
            try
            {
                using var backoff = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken, leaseToken);
                await Task.Delay(delayMs, backoff.Token).ConfigureAwait(false);
                return false;
            }
            catch (OperationCanceledException) when (CancellationToken.IsCancellationRequested)
            {
                return true;
            }
            catch (OperationCanceledException) when (leaseToken.IsCancellationRequested)
            {
                return false;
            }
        }

        private async Task<WorkflowRunResult?> RetryOrStopAsync(RunAttempt attempt, WorkflowRunEnding ending)
        {
            var delayMs = WorkflowRunAttempt.BackoffDelayMs(retryPolicy, attempt.Number + 1);
            if (delayMs > 0 && await BackoffCutShortByCallerAsync(delayMs).ConfigureAwait(false))
                return new WorkflowRunResult(WorkflowRunOutcome.Ran(resultOutputs), ending.Phase, ending.Error);

            if (!leaseToken.IsCancellationRequested)
                return null;

            var leaseEnding = WorkflowRunEnding.Decide(new WorkflowRunExit
            {
                WorkflowId = WorkflowId,
                LeaseCancelled = true,
                Mode = Lease.Mode,
                AttemptNumber = attempt.Number,
                MaxAttempts = maxAttempts
            });
            metricsResult = leaseEnding.MetricsLabel;
            return new WorkflowRunResult(WorkflowRunOutcome.Ran(resultOutputs), leaseEnding.Phase, leaseEnding.Error);
        }
    }

    private sealed class RunAttempt(int number)
    {
        public int Number { get; } = number;

        public Guid ExecutionId { get; } = Guid.NewGuid();

        public Guid? StateExecutionId { get; set; }

        public WorkflowSuspension? PersistedSleep { get; set; }

        public WorkflowExecutionLog ExecutionLog { get; set; } = null!;

        public bool DebugBound { get; set; }

        public IWorkflowDebugHook? DebugHook { get; set; }

        public DebugPausedCounter? DebugCounter { get; set; }

        public CancellationToken KillToken { get; set; }

        public List<WorkflowExecutionLogEntry> LogEntries { get; } = [];

        public List<WorkflowExecutionStep> ExecutionSteps { get; } = [];

        public bool WalkDone { get; set; }

        public CancellationTokenSource? TimeoutCts { get; set; }

        public CancellationTokenSource? Cts { get; set; }

        public WorkflowRunHeartbeat? Heartbeat { get; set; }
    }
}
