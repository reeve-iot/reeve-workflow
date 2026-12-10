using System.Diagnostics;
using Polly;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;
using WorkflowResilience = (int? TimeoutSeconds, bool RetryEnabled, int RetryCount, double RetryBackoffSeconds, int? RetryCountIgnored, int EffectiveRetries);

namespace ReeveWorkflow.Core.Execution;

internal sealed class WorkflowNodeRun(
    WorkflowGraphWalk walk, CompiledNode node, IWorkflowBlockFactory factory, WorkflowNodeInputs inputs)
{
    private WorkflowGraphExecutor Executor => walk.Executor;

    private WorkflowWalkScope Scope => walk.Scope;

    public CompiledNode Node { get; } = node;

    public IWorkflowBlockFactory Factory { get; } = factory;

    public WorkflowNodeInputs Inputs { get; } = inputs;

    public WorkflowRunWrites? RunWrites { get; set; }

    public DateTimeOffset StartedAt { get; private set; }

    public IReadOnlyDictionary<string, object?> ObservedInputs { get; private set; } = inputs.Bound;

    public Activity? Activity { get; private set; }

    public long MillisecondsUntil(DateTimeOffset endedAt) => (long)(endedAt - StartedAt).TotalMilliseconds;

    public Activity? StartActivity()
    {
        Activity = Executor.ActivitySource.StartActivity("workflow.block.execute", ActivityKind.Internal);
        Activity?.SetTag("workflow.id", Scope.WorkflowId.ToString());
        Activity?.SetTag("workflow.execution.id", Scope.ExecutionId.ToString());
        Activity?.SetTag("workflow.node.id", Node.NodeId);
        Activity?.SetTag("workflow.node.block_type_id", Node.Shape.BlockTypeId);
        Activity?.SetTag("workflow.block.display_name", Factory.DisplayName);
        Activity?.SetTag("workflow.depth", Scope.Depth);
        return Activity;
    }

    public void Start()
    {
        StartedAt = DateTimeOffset.UtcNow;
        ObservedInputs = WorkflowGraphExecutor.MaskedInputs(Scope.Services, Node, Inputs.Bound);
        WorkflowGraphExecutor.FireAndForget(Executor.NodeObserver.NotifyNodeStartedAsync(
            Scope.WorkflowId, Scope.ExecutionId, Node.NodeId, ObservedInputs, CancellationToken.None), Executor.Loggers.Notifier);
    }

    public void NotifyCompleted(IReadOnlyDictionary<string, object?> outputs, long durationMs) =>
        WorkflowGraphExecutor.FireAndForget(Executor.NodeObserver.NotifyNodeCompletedAsync(
            Scope.WorkflowId, Scope.ExecutionId, Node.NodeId, ObservedInputs, outputs, durationMs, CancellationToken.None),
            Executor.Loggers.Notifier);

    public void NotifyFailed(string errorMessage, long durationMs) =>
        WorkflowGraphExecutor.FireAndForget(Executor.NodeObserver.NotifyNodeFailedAsync(
            Scope.WorkflowId, Scope.ExecutionId, Node.NodeId, ObservedInputs, errorMessage, durationMs, CancellationToken.None),
            Executor.Loggers.Notifier);

    public void Keep(IReadOnlyDictionary<string, object?> outputs)
    {
        walk.ExecutedOutputs[Node.NodeId] = outputs;
        if (Scope.IsRoot)
            RunWrites?.OutputFragments.Record(Node.NodeId, outputs, Node, Executor.Options.MaxCheckpointBytes);
    }

    public async Task ExecuteAsync(WorkflowResilience resilience, DateTimeOffset? resumedWakeUpAt)
    {
        if (Inputs.Refusal is not null)
            throw Inputs.Refusal;

        var plugin = Factory.Create();
        var sandbox = Executor.Sandbox is null
            ? null
            : await Executor.Sandbox.SandboxAsync(Factory, Scope.Services, Scope.CancellationToken).ConfigureAwait(false);

        var outputs = await OutputsOfAsync(plugin, sandbox, resilience, resumedWakeUpAt).ConfigureAwait(false);
        RefuseUnspentContinuation();
        outputs = ValueGate.Outputs(Node, WithPassthrough(outputs));
        WorkflowOutputSize.EnsureWithin(Node.NodeId, outputs, Executor.Options.MaxNodeOutputBytes);
        Keep(outputs);
        Activity?.SetTag("workflow.outputs.count", outputs.Count);

        if (Scope.DebugMode)
            walk.Journal.Log(Node, LogEntryLevel.Debug, $"Block '{Factory.DisplayName}' completed with {outputs.Count} outputs.");

        var endedAt = DateTimeOffset.UtcNow;
        var durationMs = MillisecondsUntil(endedAt);
        NotifyCompleted(outputs, durationMs);
        walk.Journal.Step(this, endedAt, durationMs, WorkflowExecutionStepStatus.Succeeded, outputs);
    }

    private async Task<IReadOnlyDictionary<string, object?>> OutputsOfAsync(
        IWorkflowBlockPlugin plugin, WorkflowBlockSandbox? sandbox, WorkflowResilience resilience, DateTimeOffset? resumedWakeUpAt)
    {
        var pipeline = Executor.PipelineFor(resilience.EffectiveRetries, resilience.RetryBackoffSeconds, resilience.TimeoutSeconds);
        if (Executor.SleepRunner is { } sleepRunner && Executor.Options.DurableSleepBlockTypeIds.Contains(Node.Shape.BlockTypeId))
        {
            return await sleepRunner.ExecuteAsync(
                Inputs.Bound, Node.NodeId, Scope.StateExecutionId, resumedWakeUpAt, Scope.CancellationToken).ConfigureAwait(false);
        }

        var resilienceContext = ResilienceContextPool.Shared.Get(Scope.CancellationToken);
        resilienceContext.Properties.Set(WorkflowGraphExecutor.RetrySinkKey, new WorkflowGraphExecutor.RetrySink(
            Scope.LogEntries, Scope.ExecutionId, Node.NodeId, Node.Shape.BlockTypeId, Factory.DisplayName, resilience.RetryCount,
            Scope.DebugMode, Scope.IterationIndex, Scope.CallStackJson, Executor.Options.MaxRecordedSteps));
        try
        {
            return await pipeline.ExecuteAsync(
                async (ctx) => await plugin.ExecuteAsync(Inputs.Bound, NewContext(sandbox), ctx.CancellationToken).ConfigureAwait(false),
                resilienceContext).ConfigureAwait(false);
        }
        catch (WorkflowSuspendException park)
            when (park.SuspendResult.Kind is WorkflowSuspensionKind.WaitTemplate or WorkflowSuspensionKind.Predicate)
        {
            throw WorkflowParkCheck.Checked(Node, plugin, park);
        }
        finally
        {
            ResilienceContextPool.Shared.Return(resilienceContext);
        }
    }

    private WorkflowBlockContext NewContext(WorkflowBlockSandbox? sandbox)
    {
        if (WorkflowRunContinuationScope.Current is { } position
            && position.ExecutionId == Scope.ExecutionId && position.NodeId == Node.NodeId)
        {
            position.Consumed = false;
        }

        var subCanvasExecutor = SubCanvasExecutor(sandbox);
        var expressions = walk.Expressions.For(Node, Inputs.HelperValues, walk.ExecutedOutputs);
        var secrets = Inputs.Wired is null
            ? null
            : BlockSecrets.For(Scope.Services, Node, Scope.Compiled.Canvas.CanvasPath, Scope.WorkflowId, Inputs.Bound,
                Inputs.Wired, Inputs.Secret);

        return new WorkflowBlockContext
        {
            ExecutionId = Scope.ExecutionId,
            UserId = Scope.UserId,
            Logger = new WorkflowBlockLogger(Executor.Loggers.Block, Scope.ExecutionId, Node.NodeId),
            Services = sandbox?.BlockServices ?? Scope.Services,
            HostServices = sandbox?.HostServices,
            SubCanvasExecutor = subCanvasExecutor,
            NodeId = Node.NodeId,
            Types = Node.Types,
            OutputTypes = Node.OutputTypes,
            DeclaredOutputs = [.. Node.OutputPorts.Select(p => p.Name)],
            Expressions = sandbox is not null ? sandbox.WrapExpressions(expressions) : expressions,
            Secrets = secrets ?? WorkflowBlockContext.Unrevealed,
        };
    }

    private ISubCanvasExecutor? SubCanvasExecutor(WorkflowBlockSandbox? sandbox)
    {
        if (Factory.SubCanvasNames.Count == 0)
            return null;

        ISubCanvasExecutor inlineExecutor = new InlineSubCanvasExecutor(
            Executor, Node, Scope.WorkflowId, Scope.ExecutionId, Scope.UserId, Scope.Services, Scope.LogEntries,
            Scope.ExecutionSteps, Scope.TraceMode, Scope.DebugMode, Scope.IterationIndex, Scope.CallStackJson, Scope.Depth,
            Scope.VisitedNodeIds, Scope.IsInsideTryCatch, Scope.DebugHook, Scope.DebugCounter, Scope.StateExecutionId,
            Scope.MayParkSleep) { Compiled = Scope.Compiled };
        return sandbox is not null ? sandbox.WrapSubCanvasExecutor(inlineExecutor) : inlineExecutor;
    }

    private void RefuseUnspentContinuation()
    {
        if (WorkflowRunContinuationScope.Current is { Consumed: false } unspent
            && unspent.ExecutionId == Scope.ExecutionId && unspent.NodeId == Node.NodeId)
        {
            throw new WorkflowContinuationDivergedException(Node.NodeId,
                $"fewer calls than the checkpoint records, stopping before it reached '{unspent.Frames[0].SubCanvas}' "
                + $"at '{unspent.Frames[0].NodeInFlight}'");
        }
    }

    private IReadOnlyDictionary<string, object?> WithPassthrough(IReadOnlyDictionary<string, object?> outputs)
    {
        if (Node.Passthrough is not { Count: > 0 })
            return outputs;

        var mergedOutputs = new Dictionary<string, object?>(outputs);
        foreach (var name in Node.Passthrough)
        {
            if (Inputs.Bound.TryGetValue(name, out var value) && !mergedOutputs.ContainsKey(name))
                mergedOutputs[name] = value;
        }

        return mergedOutputs;
    }
}
