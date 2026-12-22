#pragma warning disable RWMACHINE001

using ReeveWorkflow.Core.Compilation;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Core.Execution;

internal sealed class WorkflowResumeRun(
    WorkflowResumeSeams seams, WorkflowResumeEntry ctx, StrongBox<bool> taken, CancellationToken cancellationToken)
{
    private static readonly JsonSerializerOptions JsonOptions = WorkflowGraphHelpers.JsonOptions;

    private readonly ILogger logger = seams.Logger;
    private WorkflowResumeState state = null!;

    public async Task<WorkflowResumeOutcome> RunAsync()
    {
        logger.ReenteringWorkflow(ctx.WorkflowId, ctx.ExecutionLogId, ctx.BlockId, ctx.SuspensionId, ctx.Kind);

        using var scope = seams.ScopeFactory.CreateScope();
        state = new WorkflowResumeState(ctx, scope);

        if (await LoadAsync().ConfigureAwait(false) is { } notLoaded)
            return notLoaded;
        if (await ReadPayloadAsync().ConfigureAwait(false) is { } unreadable)
            return unreadable;
        if (await ReadDefinitionAsync().ConfigureAwait(false) is { } undefined)
            return undefined;
        if (state.Definition.Nodes.Count == 0)
            return await CompleteEmptyAsync().ConfigureAwait(false);

        state.ResumedFor = System.Diagnostics.Stopwatch.StartNew();

        var resumeManifest = WorkflowResumeDecisions.ResolveResumeManifest(
            state.Payload.PinnedVersionsJson, ctx.WorkflowId, state.PinnedVersion.Id, JsonOptions);
        using var resumePinScope = WorkflowVersionPinScope.Push(resumeManifest);
        if (await CompileAsync(resumeManifest).ConfigureAwait(false) is { } uncompilable)
            return uncompilable;
        if (await PermitScriptingAsync().ConfigureAwait(false) is { } denied)
            return denied;

        state.RootWalk = CompiledWalk.Root(state.Program);
        if (await ReadValuesAsync().ConfigureAwait(false) is { } unreadableValues)
            return unreadableValues;
        if (await ResolveWaitAnswerAsync().ConfigureAwait(false) is { } unanswered)
            return unanswered;
        if (await ApplyResumedOutputsAsync().ConfigureAwait(false) is { } unapplied)
            return unapplied;

        SeedInputs();

        using var callDepthScope = WorkflowCallDepthScope.Push(state.CallDepth);
        if (await CheckBeforeTakingAsync().ConfigureAwait(false) is { } refused)
            return refused;

        return await new WorkflowResumeSegment(seams, state, taken, cancellationToken).RunAsync().ConfigureAwait(false);
    }

    private async Task<WorkflowResumeOutcome?> LoadAsync()
    {
        var workflow = await state.Scope.Store.LoadAsync(ctx.WorkflowId, cancellationToken).ConfigureAwait(false);

        if (workflow?.CurrentVersion == null)
        {
            logger.LogError(
                "workflow {WorkflowId} or its current version not found; cannot resume execution {ExecutionLogId}.",
                ctx.WorkflowId, ctx.ExecutionLogId);
            return await AbandonAsync($"Workflow {ctx.WorkflowId} or current version not found during resume.")
                .ConfigureAwait(false);
        }

        state.Workflow = workflow;

        var executionLog = await state.Scope.Journal
            .LoadRunAsync(ctx.ExecutionLogId, cancellationToken).ConfigureAwait(false);

        if (executionLog == null)
            return await AbandonOrphanedRowAsync().ConfigureAwait(false);

        state.ExecutionLog = executionLog;

        if (executionLog.Status != WorkflowExecutionStatus.Running)
            return await AbandonEndedEntryAsync(executionLog.Status).ConfigureAwait(false);

        var pinnedVersion = await state.Scope.Store
            .LoadVersionAsync(executionLog.WorkflowVersionId, cancellationToken).ConfigureAwait(false);
        if (pinnedVersion == null)
        {
            logger.LogError(
                "Version pinning: pinned version {VersionId} for workflow {WorkflowId} not found; cannot resume {ExecutionLogId}.",
                executionLog.WorkflowVersionId, ctx.WorkflowId, ctx.ExecutionLogId);
            return await AbandonAsync($"{WorkflowAbandonmentReasons.PinnedVersionUnavailable}: {executionLog.WorkflowVersionId}")
                .ConfigureAwait(false);
        }

        state.PinnedVersion = pinnedVersion;
        return null;
    }

    private async Task<WorkflowResumeOutcome> AbandonOrphanedRowAsync()
    {
        logger.LogError(
            "execution log {ExecutionLogId} not found; cannot resume.",
            ctx.ExecutionLogId);
        if (ctx.Row is { } orphan && seams.StateStore is { } stateStore)
            await WorkflowRunEndings.QuietlyAsync(() => stateStore.CompleteIfOwnedAsync(orphan.ExecutionId,
                    seams.Options.ReplicaId, WorkflowRunStateStatus.Failed, WorkflowRunResumer.JournalEntryMissingReason, CancellationToken.None),
                logger, "end the state row of", ctx.ExecutionLogId).ConfigureAwait(false);
        return WorkflowResumeOutcome.Abandoned;
    }

    private async Task<WorkflowResumeOutcome> AbandonEndedEntryAsync(WorkflowExecutionStatus status)
    {
        logger.ExecutionNotRunning(ctx.ExecutionLogId, status);

        if (await TerminalizeAsync(WorkflowDurableSleep.StateExecutionIdOf(ctx.StatePayloadJson),
                WorkflowRunStateStatus.Cancelled, null).ConfigureAwait(false)
            && ctx.Kind == WorkflowSuspensionKind.Sleep)
        {
            seams.GraphExecutor.NotifyParkedNodeEnded(ctx.WorkflowId, ctx.ExecutionLogId, ctx.BlockId, ctx.SuspendedAtUtc,
                $"Cancelled: the run became {status} while it was parked on a sleep.");
            seams.Metrics.RecordSuspensionResolved(ctx.Wait!.Kind.ToString(), WorkflowRunStatusLabels.Cancelled,
                (DateTimeOffset.UtcNow - ctx.SuspendedAtUtc).TotalSeconds);
        }

        return WorkflowResumeOutcome.Abandoned;
    }

    private async Task<WorkflowResumeOutcome?> ReadPayloadAsync()
    {
        try
        {
            var payload = JsonSerializer.Deserialize(ctx.StatePayloadJson, CoreJson.Info<WorkflowSuspensionStatePayload>())
                ?? throw new InvalidOperationException("State payload deserialized to null.");
            state.Payload = payload;
            state.StateExecutionId = payload.ExecutionStateId;
            state.InputNodeId = payload.InputNodeId;
            state.CallDepth = payload.CallDepth;
            state.Continuation = WorkflowRunCheckpoint.Continuation(payload);
            state.ContinuationRoot = payload.NodeInFlight ?? ctx.BlockId;
            state.ResumeVariablesJson = string.IsNullOrWhiteSpace(payload.VariablesJson) ? "{}" : payload.VariablesJson;
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "failed to deserialize state payload for execution {ExecutionLogId}.",
                ctx.ExecutionLogId);
            return await AbandonAsync($"State payload deserialization failed: {ex.Message}").ConfigureAwait(false);
        }

        state.StartedARun = ctx.Kind == WorkflowSuspensionKind.SubWorkflow;
        state.SubRunAnswer = state.StartedARun ? WorkflowSubRunOutcomes.Read(ctx.BlockId, ctx.OutcomeJson) : null;

        if (state.StartedARun && state.SubRunAnswer is null)
        {
            const string why = "The run was parked on a run it started and the answer of that run will not read, "
                + "so there is nothing to put in front of the block.";
            logger.LogError("{Why} Execution log {ExecutionLogId}, block {BlockId}.", why, ctx.ExecutionLogId, ctx.BlockId);
            return await AbandonAsync(why).ConfigureAwait(false);
        }

        return null;
    }

    private async Task<WorkflowResumeOutcome?> ReadDefinitionAsync()
    {
        WorkflowDefinition? definition = null;
        JsonException? unreadable = null;
        try
        {
            var cached = WorkflowVersionDataCache.Get(state.PinnedVersion);
            if (cached.ParseFailure is { } parseFailure)
                throw parseFailure.CreateException();
            definition = cached.Definition;
        }
        catch (JsonException ex)
        {
            unreadable = ex;
        }

        if (definition is null)
        {
            logger.LogError(unreadable,
                "pinned version {VersionId} could not be read; cannot resume execution {ExecutionLogId}.",
                state.PinnedVersion.Id, ctx.ExecutionLogId);
            return await AbandonAsync($"{WorkflowAbandonmentReasons.PinnedVersionUnreadable}: {state.PinnedVersion.Id}")
                .ConfigureAwait(false);
        }

        state.Definition = definition;
        return null;
    }

    private async Task<WorkflowResumeOutcome> CompleteEmptyAsync()
    {
        logger.LogWarning(
            "workflow {WorkflowId} version has no nodes; completing execution {ExecutionLogId}.",
            ctx.WorkflowId, ctx.ExecutionLogId);
        state.ExecutionLog.Complete(WorkflowExecutionStatus.Succeeded, DateTimeOffset.UtcNow);
        await state.Scope.Journal.SaveRunAsync(CancellationToken.None).ConfigureAwait(false);
        await TerminalizeAsync(state.StateExecutionId, WorkflowRunStateStatus.Completed, null).ConfigureAwait(false);
        return WorkflowResumeOutcome.Resumed;
    }

    private async Task<WorkflowResumeOutcome?> CompileAsync(IReadOnlyDictionary<Guid, Guid> resumeManifest)
    {
        var (verdict, program) = await seams.Compiler
            .EnsureProgramAsync(state.PinnedVersion, resumeManifest, cancellationToken).ConfigureAwait(false);
        if (program is null)
        {
            logger.LogError(
                "pinned version {VersionId} no longer compiles; cannot resume execution {ExecutionLogId}.",
                state.PinnedVersion.Id, ctx.ExecutionLogId);
            return await AbandonAsync(
                $"{WorkflowAbandonmentReasons.PinnedVersionUncompilable}: {state.PinnedVersion.Id}: {string.Join(", ", verdict.Diagnostics.Select(d => d.RuleId).Distinct())}")
                .ConfigureAwait(false);
        }

        state.Program = program;
        return null;
    }

    private async Task<WorkflowResumeOutcome?> PermitScriptingAsync()
    {
        if (await WorkflowScriptingGate.PermitsAsync(seams.Compiler.Blocks, state.Scope.Authorization, state.Scope.Audit, logger,
                state.Workflow, state.PinnedVersion, WorkflowScriptingGate.AtResume, ctx.ExecutionLogId, cancellationToken)
            .ConfigureAwait(false))
        {
            return null;
        }

        logger.LogWarning(
            "execution {ExecutionLogId} of workflow {WorkflowId} is not re-entered: its version holds a privileged block "
            + "and the owner no longer holds the scripting capability.",
            ctx.ExecutionLogId, ctx.WorkflowId);
        return await AbandonAsync($"{WorkflowAbandonmentReasons.ScriptingDenied}: {state.PinnedVersion.Id}").ConfigureAwait(false);
    }

    private async Task<WorkflowResumeOutcome?> ReadValuesAsync()
    {
        try
        {
            var payload = state.Payload;
            var rootWalk = state.RootWalk;
            state.ExecutedOutputs = PersistedValueCodec.ReadNodeOutputs(payload.PreviousOutputsJson, rootWalk.Canvas, "outputs");
            (state.TriggerIdForRun, state.TriggerEnvelopeForRun) = PersistedValueCodec.ReadTriggerEnvelope(
                payload.TriggerEnvelopeJson, WorkflowStartArguments.PayloadTerms(seams.Compiler.Options));
            PersistedValueCodec.ReadPosition(state.Continuation, payload.ContinuationJson, rootWalk, state.ContinuationRoot!);
            ReadChildAnswer();
            return null;
        }
        catch (PersistedPayloadException ex)
        {
            logger.LogError(ex, "A persisted value of execution {ExecutionLogId} does not read back; the run is abandoned.",
                ctx.ExecutionLogId);
            return await AbandonAsync($"{WorkflowAbandonmentReasons.ResumeValueInvalid}: {ex.Message}").ConfigureAwait(false);
        }
    }

    private void ReadChildAnswer()
    {
        if (state.SubRunAnswer is not { Succeeded: true } answer)
            return;

        var node = ResumedNode()
            ?? throw new PersistedPayloadException("child", ctx.BlockId, null, "the pinned program has no such node");
        PersistedValueCodec.ReadChildAnswer(
            answer.OutputsJson ?? throw new PersistedPayloadException("child", ctx.BlockId, null, "the child's result is missing"),
            node.OutputTypes, ctx.BlockId);
    }

    private async Task<WorkflowResumeOutcome?> ResolveWaitAnswerAsync()
    {
        try
        {
            var answer = state.StartedARun || ctx.Wait is null ? null : WaitAnswer.Read(ctx.OutcomeJson);
            if (answer is { Unevaluable: { } because })
            {
                logger.LogError("The waker could not evaluate execution {ExecutionLogId}'s wait ({Reason}); the run is abandoned.",
                    ctx.ExecutionLogId, because);
                return await AbandonAsync($"{because}: the waker's answer for node '{ctx.BlockId}'").ConfigureAwait(false);
            }

            state.AuditOutputs = answer?.Audited;
            state.ResumedFailure = answer?.Fault;
            var byBlock = await BlockOutputsOfAnswerAsync(answer).ConfigureAwait(false);
            state.BlockOutputs = OutputsOfResumedBlock(byBlock);
            return null;
        }
        catch (WorkflowResumedFaultException ex)
        {
            logger.LogWarning(ex, "The block of execution {ExecutionLogId}'s resumed node failed to build its outputs; the node fails.",
                ctx.ExecutionLogId);
            state.BlockOutputs = null;
            state.ResumedFailure = ex;
            return null;
        }
        catch (Exception ex) when (ex is JsonException or PersistedValueReadException or PersistedPayloadException)
        {
            logger.LogError(ex, "The outcome of execution {ExecutionLogId}'s wait does not read; the run is abandoned.", ctx.ExecutionLogId);
            return await AbandonAsync(
                $"{WorkflowAbandonmentReasons.ResumeValueInvalid}: outcome, node '{ctx.BlockId}': {ex.Message}").ConfigureAwait(false);
        }
    }

    private IReadOnlyDictionary<string, object?>? OutputsOfResumedBlock(IReadOnlyDictionary<string, object?>? byBlock)
    {
        if (state.StartedARun || ctx.Wait is not { } wait || state.ResumedFailure is not null)
            return null;
        if (byBlock is not null)
            return byBlock;

        return ctx.Kind == WorkflowSuspensionKind.Sleep
            ? WorkflowDurableSleep.ResumedOutputs(ctx.OutcomeJson)
            : WorkflowExecutionHelpers.BuildResumeBlockOutput(wait);
    }

    private async Task<IReadOnlyDictionary<string, object?>?> BlockOutputsOfAnswerAsync(WaitAnswer? answer)
    {
        var satisfiedOrTimedOut = answer is not null && state.ResumedFailure is null
            && answer.Audited.GetValueOrDefault(WorkflowResumeDecisions.OutcomeKey) is WorkflowWaitOutcomes.Satisfied or WorkflowWaitOutcomes.TimedOut;
        if (!satisfiedOrTimedOut)
            return null;

        return await BlockResumedOutputsAsync().ConfigureAwait(false);
    }

    private async Task<IReadOnlyDictionary<string, object?>?> BlockResumedOutputsAsync()
    {
        if (ResumedNode() is not { } node)
            return null;
        return await seams.GraphExecutor.ResumedOutputsAsync(
            node, ctx.OutcomeJson, ctx.ExecutionLogId, state.Workflow.CreatedByUserId, state.Scope.Services, () =>
            {
                var (_, outputs, parameters) = ParkedScope.Of(
                    state.RootWalk, state.ExecutedOutputs, state.Continuation, state.ContinuationRoot ?? ctx.BlockId, ctx.BlockId,
                    state.InputNodeId);
                return (outputs, parameters);
            }, state.TriggerIdForRun, state.TriggerEnvelopeForRun, cancellationToken).ConfigureAwait(false);
    }

    private CompiledNode? ResumedNode() =>
        CompiledWalk.LevelOf(state.RootWalk, state.Continuation, state.ContinuationRoot)?.Node(ctx.BlockId);

    private async Task<WorkflowResumeOutcome?> ApplyResumedOutputsAsync()
    {
        if (state.BlockOutputs is null)
            return null;

        var resumedNode = ResumedNode();
        if (resumedNode is not null)
            GateResumedOutputs(resumedNode);

        if (state.ResumedFailure is not null)
        {
            state.BlockOutputs = null;
            return null;
        }

        if (state.Continuation.Count == 0)
        {
            state.ExecutedOutputs[ctx.BlockId] = state.BlockOutputs;
            return null;
        }

        if (resumedNode is null)
        {
            logger.LogError("The level execution {ExecutionLogId} was parked on has no node '{BlockId}'; the run is abandoned.",
                ctx.ExecutionLogId, ctx.BlockId);
            return await AbandonAsync(
                $"{WorkflowAbandonmentReasons.ResumeValueInvalid}: frame, node '{ctx.BlockId}': the pinned program has no such node")
                .ConfigureAwait(false);
        }

        state.Continuation = WorkflowContinuation.WithResumedNode(state.Continuation, resumedNode, state.BlockOutputs);
        return null;
    }

    private void GateResumedOutputs(CompiledNode resumedNode)
    {
        try
        {
            state.BlockOutputs = ValueGate.Outputs(resumedNode, state.BlockOutputs!);
        }
        catch (WorkflowOutputTypeMismatchException ex)
        {
            logger.LogWarning(ex, "The resumed outputs of execution {ExecutionLogId} are off their terms; the node fails.",
                ctx.ExecutionLogId);
            state.ResumedFailure = ex;
        }
    }

    private void SeedInputs()
    {
        state.InputParameters = WorkflowExecutionHelpers.RunParametersOf(
            state.ExecutedOutputs, state.InputNodeId ?? WorkflowGraphExecutor.InputNodeIdOf(state.Definition));
        var resumeSeed = state.InputParameters ?? new Dictionary<string, object?>();
        var unseeded = state.Definition.Nodes
            .Where(n => n.BlockTypeId == WorkflowGraphHelpers.WorkflowInputBlockTypeId && !state.ExecutedOutputs.ContainsKey(n.Id));
        foreach (var node in unseeded)
            state.ExecutedOutputs[node.Id] = resumeSeed;
    }

    private async Task<WorkflowResumeOutcome?> CheckBeforeTakingAsync()
    {
        if (seams.StateStore != null && state.StateExecutionId.HasValue && ctx.Wait is not null
            && await seams.Fences.NotParkedHereAsync(
                    state.StateExecutionId.Value, ctx, state.Scope.Journal, state.ExecutionLog, cancellationToken)
                .ConfigureAwait(false) is { } elsewhere)
        {
            return elsewhere;
        }

        if (await SupersededByRestartAsync().ConfigureAwait(false))
        {
            await AbandonSupersededRunAsync().ConfigureAwait(false);
            return WorkflowResumeOutcome.Abandoned;
        }

        if (ctx.Kind == WorkflowSuspensionKind.Sleep && seams.Coordinators is null
            && WorkflowDurableSleep.ParksIn(state.Workflow.Mode))
        {
            logger.LogError(
                "execution {ExecutionLogId} stays parked: it sleeps in a {Mode} workflow, and this resumer was built "
                + "without the engine's coordinators to take its place from. Pass WorkflowEngine.Coordinators.",
                ctx.ExecutionLogId, state.Workflow.Mode);
            return WorkflowResumeOutcome.Deferred;
        }

        return null;
    }

    private async Task<bool> SupersededByRestartAsync()
    {
        if (ctx.Kind != WorkflowSuspensionKind.Sleep || state.Workflow.Mode != WorkflowMode.Restart
            || seams.Suspensions is not IWorkflowParkedSleepStore restartSleeps)
        {
            return false;
        }

        return await restartSleeps.HasRunStartedSinceAsync(
            ctx.WorkflowId, ctx.ExecutionLogId, ctx.SuspendedAtUtc, cancellationToken).ConfigureAwait(false);
    }

    private async Task AbandonSupersededRunAsync()
    {
        const string Superseded = "Superseded by a newer run in Restart mode while parked on a sleep.";
        logger.ExecutionSupersededByRestart(ctx.ExecutionLogId);

        var stateExecutionId = WorkflowDurableSleep.StateExecutionIdOf(ctx.StatePayloadJson);
        if (await TerminalizeAsync(stateExecutionId, WorkflowRunStateStatus.Cancelled, null).ConfigureAwait(false)
            || stateExecutionId is null)
        {
            seams.GraphExecutor.NotifyParkedNodeEnded(ctx.WorkflowId, ctx.ExecutionLogId, ctx.BlockId, ctx.SuspendedAtUtc,
                "Cancelled: " + Superseded);
            if (ctx.Kind is { } kind)
                seams.Metrics.RecordSuspensionResolved(kind.ToString(), WorkflowRunStatusLabels.Cancelled,
                    (DateTimeOffset.UtcNow - ctx.SuspendedAtUtc).TotalSeconds);
        }

        try
        {
            state.ExecutionLog.Complete(WorkflowExecutionStatus.Cancelled, DateTimeOffset.UtcNow, Superseded);
            await state.Scope.Journal.SaveRunAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "failed to record superseded execution {ExecutionLogId} as cancelled.", ctx.ExecutionLogId);
            return;
        }

        await CancelParkedSleepRowAsync().ConfigureAwait(false);
    }

    private async Task CancelParkedSleepRowAsync()
    {
        if (seams.Suspensions is not IWorkflowParkedSleepStore parkedSleeps)
            return;

        try
        {
            await parkedSleeps.CancelParkedSleepAsync(ctx.SuspensionId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "failed to cancel the sleep row of superseded execution {ExecutionLogId}.", ctx.ExecutionLogId);
        }
    }

    private async Task<bool> TerminalizeAsync(Guid? stateExecutionId, WorkflowRunStateStatus terminalStatus, string? failureReason)
    {
        if (seams.StateStore == null || !stateExecutionId.HasValue)
            return false;

        try
        {
            return await seams.StateStore.CompleteAsync(stateExecutionId.Value, terminalStatus, failureReason, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to end run state row {StateExecutionId} as {Status}.",
                stateExecutionId.Value, terminalStatus);
            return false;
        }
    }

    private async Task<WorkflowResumeOutcome> AbandonAsync(string reason)
    {
        await MarkResumeFailedAsync(reason).ConfigureAwait(false);
        return WorkflowResumeOutcome.Abandoned;
    }

    private async Task MarkResumeFailedAsync(string reason)
    {
        var stateExecutionId = WorkflowDurableSleep.StateExecutionIdOf(ctx.StatePayloadJson);
        if ((await TerminalizeAsync(stateExecutionId, WorkflowRunStateStatus.Failed, WorkflowRunResumer.Truncate(reason, 400))
                .ConfigureAwait(false)
                || stateExecutionId is null)
            && ctx.Kind == WorkflowSuspensionKind.Sleep)
        {
            seams.GraphExecutor.NotifyParkedNodeEnded(ctx.WorkflowId, ctx.ExecutionLogId, ctx.BlockId, ctx.SuspendedAtUtc,
                "Failed: the run could not be resumed after its sleep. " + reason);
            seams.Metrics.RecordSuspensionResolved(ctx.Wait!.Kind.ToString(), WorkflowRunStatusLabels.Failed,
                (DateTimeOffset.UtcNow - ctx.SuspendedAtUtc).TotalSeconds);
        }

        try
        {
            var log = await state.Scope.Journal.LoadRunAsync(ctx.ExecutionLogId, cancellationToken).ConfigureAwait(false);
            if (log == null)
                return;

            log.Complete(WorkflowExecutionStatus.Failed, DateTimeOffset.UtcNow, WorkflowRunResumer.Truncate(reason, 2000));
            await state.Scope.Journal.SaveRunAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to close journal entry {ExecutionLogId} as failed after its resume was refused.", ctx.ExecutionLogId);
        }
    }
}
