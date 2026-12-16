using Microsoft.Extensions.Logging;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Core.Execution;

internal sealed class WorkflowGraphWalk
{
    private const int MaxCallDepth = 10;

    private readonly WorkflowPreBlockWriter preBlock;
    private readonly WorkflowWalkParking parking;

    private WorkflowGraphWalk(
        WorkflowGraphExecutor executor, WorkflowWalkScope scope,
        Dictionary<string, IReadOnlyDictionary<string, object?>> executedOutputs, WorkflowWalkExpressions expressions)
    {
        Executor = executor;
        Scope = scope;
        ExecutedOutputs = executedOutputs;
        Expressions = expressions;
        Journal = new WorkflowWalkJournal(executor, scope);
        preBlock = new WorkflowPreBlockWriter(this);
        parking = new WorkflowWalkParking(this);
    }

    public WorkflowGraphExecutor Executor { get; }

    public WorkflowWalkScope Scope { get; }

    public Dictionary<string, IReadOnlyDictionary<string, object?>> ExecutedOutputs { get; }

    public WorkflowWalkExpressions Expressions { get; }

    public WorkflowWalkJournal Journal { get; }

    public WorkflowWalkSkips Skips { get; } = new();

    public static async Task<Dictionary<string, IReadOnlyDictionary<string, object?>>> RunAsync(
        WorkflowGraphExecutor executor, WorkflowWalkScope scope,
        Dictionary<string, IReadOnlyDictionary<string, object?>> executedOutputs)
    {
        if (scope.Depth > MaxCallDepth)
            throw new InvalidOperationException($"Workflow execution exceeded max depth of {MaxCallDepth}. Possible recursion.");

        var options = executor.Options;
        var homeTimeZone = await WorkflowHomeTimeZone.ResolveAsync(
            options.TimeZone, options.ResolveTimeZone, scope.Services, scope.CancellationToken).ConfigureAwait(false);
        var parameters = WorkflowExecutionHelpers.ParameterScope(scope.InputParameters, scope.ParameterSignature);
        var hostNamespaces = await WorkflowExpressionNamespaces.MergeResolversAsync(
            options.ExpressionNamespaces,
            new ExpressionNamespaceScope(scope.Services, scope.ExecutionId, scope.TriggerId, scope.TriggerEnvelope),
            scope.CancellationToken).ConfigureAwait(false);
        var expressions = new WorkflowWalkExpressions(
            homeTimeZone, parameters, hostNamespaces, ExpressionNamespaceValues.VocabularyOf(scope.Services), executor.Clock);

        var walk = new WorkflowGraphWalk(executor, scope, executedOutputs, expressions);
        foreach (var nodeId in scope.Compiled.Canvas.NodeOrder)
        {
            var node = scope.Compiled.Required(nodeId);
            if (!walk.Enters(node))
                continue;

            var run = await walk.PrepareAsync(node).ConfigureAwait(false);
            run.RunWrites = walk.preBlock.NotePosition(node);
            await walk.preBlock.WriteAsync(node, run.RunWrites).ConfigureAwait(false);
            await walk.ExecuteAsync(run).ConfigureAwait(false);
        }

        return executedOutputs;
    }

    private bool Enters(CompiledNode node)
    {
        if (node.Shape.BlockTypeId is WorkflowGraphHelpers.WorkflowInputBlockTypeId or WorkflowGraphHelpers.WorkflowOutputBlockTypeId)
            return false;

        if (Skips.Contains(node.NodeId))
        {
            Journal.Log(node, LogEntryLevel.Warning, "Node skipped due to upstream error policy.");
            return false;
        }

        return !ExecutedOutputs.ContainsKey(node.NodeId);
    }

    private async Task<WorkflowNodeRun> PrepareAsync(CompiledNode node)
    {
        if (Scope.DebugHook is { } debugHook)
        {
            await WorkflowDebugDispatcher.DispatchNodeAsync(
                debugHook, node.NodeId, ExecutedOutputs, Scope.CancellationToken).ConfigureAwait(false);
            Scope.DebugCounter?.Increment();
        }

        var factory = Executor.Blocks.Find(node.Shape.BlockTypeId);
        if (factory == null)
        {
            Journal.Log(node, LogEntryLevel.Error, $"Block type '{node.Shape.BlockTypeId}' not found.");
            throw new InvalidBlockTypeException(node.Shape.BlockTypeId);
        }

        var inputs = await WorkflowNodeInputs.BindAsync(this, node, factory).ConfigureAwait(false);
        if (Scope.DebugMode)
            Journal.Log(node, LogEntryLevel.Debug, $"Executing block '{factory.DisplayName}'");

        return new WorkflowNodeRun(this, node, factory, inputs);
    }

    private async Task ExecuteAsync(WorkflowNodeRun run)
    {
        var node = run.Node;
        var options = Executor.Options;
        var resilience = WorkflowGraphExecutor.ReadResilience(
            node.Resilience, node.NodeId, run.Factory, options.RetryOnlyIdempotentBlocks, options.DefaultContainerTimeoutSeconds);
        WorkflowGraphExecutor.RefuseAWaitTheWalkCannotApply(
            resilience.EffectiveRetries, resilience.RetryBackoffSeconds, resilience.TimeoutSeconds, node.NodeId);
        if (resilience.RetryCountIgnored is { } ignoredCount)
            SayRetryCountIsNotUsed(node, ignoredCount);

        using var activity = run.StartActivity();
        run.Start();

        var resumedWakeUpAt = options.DurableSleepBlockTypeIds.Contains(node.Shape.BlockTypeId)
            ? WorkflowSleepResumption.Take(Scope.StateExecutionId, node.NodeId)
            : null;
        parking.ParkSleepIfDue(run, resumedWakeUpAt);

        try
        {
            await run.ExecuteAsync(resilience, resumedWakeUpAt).ConfigureAwait(false);
        }
        catch (WorkflowSuspendException suspension)
        {
            throw parking.Parked(run, suspension);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var failure = new WorkflowNodeFailure(this, run, ex);
            if (WorkflowGraphExecutor.EscapesErrorPolicy(ex))
            {
                failure.NotifyFailed();
                throw;
            }

            failure.Apply();
        }
    }

    private void SayRetryCountIsNotUsed(CompiledNode node, int ignoredCount)
    {
        var unused = $"Retry count {ignoredCount} is not used: block '{node.Shape.BlockTypeId}' does not "
            + "declare itself idempotent and this node does not set 'retryEnabled'. Set it to ask for "
            + "those retries.";
        if (Journal.HasLogged(node.NodeId, unused))
            return;

        Journal.Log(node, LogEntryLevel.Warning, unused);
        var definitionLogger = Executor.Loggers.Definition;
        if (definitionLogger.IsEnabled(LogLevel.Warning))
            definitionLogger.LogWarning(
                "Workflow {WorkflowId} node '{NodeId}': retry count {RetryCount} is not used, because "
                + "block '{BlockTypeId}' does not declare itself idempotent and the node does not set "
                + "'retryEnabled'.", Scope.WorkflowId, node.NodeId, ignoredCount, node.Shape.BlockTypeId);
    }
}
