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
        WorkflowGraphWalk walk, CompiledNode node, IWorkflowBlockFactory factory) =>
        await BindAsync(
            node, factory, walk.ExecutedOutputs, walk.Expressions, walk.Executor.HelperResolver,
            WorkflowResumedFailure.TakeFor(walk.Scope.ExecutionId, node.NodeId), walk.Scope.CancellationToken).ConfigureAwait(false);

    internal static async Task<WorkflowNodeInputs> BindAsync(
        CompiledNode node, IWorkflowBlockFactory factory, Dictionary<string, IReadOnlyDictionary<string, object?>> executedOutputs,
        WorkflowWalkExpressions expressions, IHelperResolver helperResolver, Exception? resumedFailure, CancellationToken cancellationToken,
        bool refuseQuietCancellationOfHelperRead = false)
    {
        var inputs = new WorkflowNodeInputs(BlockSecrets.InputsOf(node));
        inputs.Refusal = await inputs.RefusalOfAsync(
            node, factory, executedOutputs, expressions, helperResolver, readsHelpers: resumedFailure is null, refuseQuietCancellationOfHelperRead, cancellationToken).ConfigureAwait(false);
        if (resumedFailure is not null)
            inputs.Refusal = resumedFailure;
        return inputs;
    }

    private async Task<Exception?> RefusalOfAsync(
        CompiledNode node, IWorkflowBlockFactory factory, Dictionary<string, IReadOnlyDictionary<string, object?>> executedOutputs,
        WorkflowWalkExpressions expressions, IHelperResolver helperResolver, bool readsHelpers, bool refuseQuietCancellationOfHelperRead,
        CancellationToken cancellationToken)
    {
        var refusal = Resolve(node, executedOutputs);
        if (refusal is null)
            WorkflowGraphExecutor.MergeCompiledConfigIntoInputs(Bound, node);

        var helperPaths = node.HelperPaths;
        if (refusal is null && readsHelpers && helperPaths.Count > 0)
            refusal = await ReadHelpersAsync(node, helperPaths, helperResolver, refuseQuietCancellationOfHelperRead, cancellationToken).ConfigureAwait(false);

        var rawInputNames = WorkflowExecutionHelpers.ExpressionInputNames(factory);
        if (refusal is null && WorkflowExecutionHelpers.HasExpressionInputs(Bound, rawInputNames))
            refusal = Evaluate(node, rawInputNames, executedOutputs, expressions);

        return refusal
            ?? (Exception?)WorkflowGraphExecutor.RefuseValueOutsideEnum(factory, node, Bound)
            ?? WorkflowGraphExecutor.RefuseAbsentRequiredInput(node, Bound);
    }

    private Exception? Resolve(CompiledNode node, Dictionary<string, IReadOnlyDictionary<string, object?>> executedOutputs)
    {
        try
        {
            Bound = WorkflowGraphExecutor.ResolveInputs(node, executedOutputs, Wired);
            return null;
        }
        catch (Exception ex) when (ex is PortConversionException or JsonProjectionException)
        {
            Bound = new Dictionary<string, object?>();
            return ex;
        }
    }

    private async Task<Exception?> ReadHelpersAsync(
        CompiledNode node, IReadOnlyCollection<HelperPath> helperPaths, IHelperResolver helperResolver, bool refuseQuietCancellation,
        CancellationToken cancellationToken)
    {
        try
        {
            HelperValues = await helperResolver.ReadAsync(helperPaths, cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || (refuseQuietCancellation && !cancellationToken.IsCancellationRequested))
        {
            return HelperReadFailure(node, ex);
        }
    }

    internal static ExpressionEvaluationException HelperReadFailure(CompiledNode node, Exception failure) =>
        new($"Reading helper values for node '{node.NodeId}' failed: {failure.GetType().Name}: {failure.Message}",
            HelperReadPosition(node), failure, null);

    private Exception? Evaluate(
        CompiledNode node, IReadOnlySet<string>? rawInputNames, Dictionary<string, IReadOnlyDictionary<string, object?>> executedOutputs,
        WorkflowWalkExpressions expressions)
    {
        try
        {
            var scope = expressions.Scope(HelperValues, executedOutputs);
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
