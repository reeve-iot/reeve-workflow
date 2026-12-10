using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Expressions;

namespace ReeveWorkflow.Core.Execution;

internal sealed class WorkflowNodeInputs
{
    private static readonly IReadOnlyDictionary<HelperPath, object?> NoHelperValues = new Dictionary<HelperPath, object?>();

    private WorkflowNodeInputs(IReadOnlyList<string> secret)
    {
        Secret = secret;
        Wired = secret.Count == 0 ? null : new HashSet<string>(StringComparer.Ordinal);
    }

    public Dictionary<string, object?> Bound { get; private set; } = [];

    public IReadOnlyDictionary<HelperPath, object?> HelperValues { get; private set; } = NoHelperValues;

    public IReadOnlyList<string> Secret { get; }

    public HashSet<string>? Wired { get; }

    public Exception? Refusal { get; private set; }

    public static async Task<WorkflowNodeInputs> BindAsync(
        WorkflowGraphWalk walk, CompiledNode node, IWorkflowBlockFactory factory)
    {
        var resumedFailure = WorkflowResumedFailure.TakeFor(walk.Scope.ExecutionId, node.NodeId);
        var inputs = new WorkflowNodeInputs(BlockSecrets.InputsOf(node));
        inputs.Refusal = await inputs.RefusalOfAsync(walk, node, factory, readsHelpers: resumedFailure is null).ConfigureAwait(false);
        if (resumedFailure is not null)
            inputs.Refusal = resumedFailure;
        return inputs;
    }

    private async Task<Exception?> RefusalOfAsync(
        WorkflowGraphWalk walk, CompiledNode node, IWorkflowBlockFactory factory, bool readsHelpers)
    {
        var refusal = Resolve(walk, node);
        if (refusal is null)
            WorkflowGraphExecutor.MergeCompiledConfigIntoInputs(Bound, node);

        var helperPaths = node.HelperPaths;
        if (refusal is null && readsHelpers && helperPaths.Count > 0)
            refusal = await ReadHelpersAsync(walk, node, helperPaths).ConfigureAwait(false);

        var rawInputNames = WorkflowExecutionHelpers.ExpressionInputNames(factory);
        if (refusal is null && WorkflowExecutionHelpers.HasExpressionInputs(Bound, rawInputNames))
            refusal = Evaluate(walk, node, rawInputNames);

        return refusal
            ?? (Exception?)WorkflowGraphExecutor.RefuseValueOutsideEnum(factory, node, Bound)
            ?? WorkflowGraphExecutor.RefuseAbsentRequiredInput(node, Bound);
    }

    private Exception? Resolve(WorkflowGraphWalk walk, CompiledNode node)
    {
        try
        {
            Bound = WorkflowGraphExecutor.ResolveInputs(node, walk.ExecutedOutputs, Wired);
            return null;
        }
        catch (Exception ex) when (ex is PortConversionException or JsonProjectionException)
        {
            Bound = new Dictionary<string, object?>();
            return ex;
        }
    }

    private async Task<Exception?> ReadHelpersAsync(
        WorkflowGraphWalk walk, CompiledNode node, IReadOnlyCollection<HelperPath> helperPaths)
    {
        try
        {
            HelperValues = await walk.Executor.HelperResolver.ReadAsync(helperPaths, walk.Scope.CancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ExpressionEvaluationException(
                $"Reading helper values for node '{node.NodeId}' failed: {ex.GetType().Name}: {ex.Message}",
                HelperReadPosition(node), ex, null);
        }
    }

    private Exception? Evaluate(WorkflowGraphWalk walk, CompiledNode node, IReadOnlySet<string>? rawInputNames)
    {
        try
        {
            var scope = walk.Expressions.Scope(HelperValues, walk.ExecutedOutputs);
            WorkflowGraphExecutor.EvaluateExpressionInputs(Bound, node, scope, rawInputNames);
            return null;
        }
        catch (Exception ex) when (ex is ExpressionEvaluationException or PortConversionException)
        {
            return ex;
        }
    }

    private static int HelperReadPosition(CompiledNode node)
    {
        foreach (var expression in node.Expressions.Values)
            if (HelperReadPositions(expression.Tree).FirstOrDefault(-1) is var position && position >= 0)
                return position;
        return 0;
    }

    private static IEnumerable<int> HelperReadPositions(TypedExpression tree)
    {
        switch (tree)
        {
            case TypedRead { Namespace: "helper" } read: yield return read.Position; break;
            case TypedConversion conversion:
                foreach (var position in HelperReadPositions(conversion.Operand)) yield return position;
                break;
            case TypedOperation operation:
                foreach (var child in operation.Operands)
                    foreach (var position in HelperReadPositions(child)) yield return position;
                break;
            case TypedProjection projection:
                foreach (var position in HelperReadPositions(projection.Subject)) yield return position;
                break;
        }
    }
}
