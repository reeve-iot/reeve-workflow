using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;

namespace ReeveWorkflow.Machine;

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

    internal static async Task<WorkflowNodeInputs> BindAsync(
        CompiledNode node, IWorkflowBlockFactory factory, Dictionary<string, IReadOnlyDictionary<string, object?>> executedOutputs,
        WorkflowWalkExpressions expressions, IHelperResolver helperResolver, CancellationToken cancellationToken)
    {
        var inputs = new WorkflowNodeInputs(BlockSecrets.InputsOf(node));
        inputs.Refusal = await inputs.RefusalOfAsync(
            node, factory, executedOutputs, expressions, helperResolver, cancellationToken).ConfigureAwait(false);
        return inputs;
    }

    private async Task<Exception?> RefusalOfAsync(
        CompiledNode node, IWorkflowBlockFactory factory, Dictionary<string, IReadOnlyDictionary<string, object?>> executedOutputs,
        WorkflowWalkExpressions expressions, IHelperResolver helperResolver,
        CancellationToken cancellationToken)
    {
        var refusal = Resolve(node, executedOutputs);
        if (refusal is null)
            NodeConfig.MergeCompiledConfigIntoInputs(Bound, node);

        var helperPaths = node.HelperPaths;
        if (refusal is null && helperPaths.Count > 0)
            refusal = await ReadHelpersAsync(node, helperPaths, helperResolver, cancellationToken).ConfigureAwait(false);

        var rawInputNames = WorkflowExecutionHelpers.ExpressionInputNames(factory);
        if (refusal is null && WorkflowExecutionHelpers.HasExpressionInputs(Bound, rawInputNames))
            refusal = Evaluate(node, rawInputNames, executedOutputs, expressions);

        return refusal
            ?? (Exception?)NodeInputRules.RefuseValueOutsideEnum(factory, node, Bound)
            ?? NodeInputRules.RefuseAbsentRequiredInput(node, Bound);
    }

    private Exception? Resolve(CompiledNode node, Dictionary<string, IReadOnlyDictionary<string, object?>> executedOutputs)
    {
        try
        {
            Bound = NodeConfig.ResolveInputs(node, executedOutputs, Wired);
            return null;
        }
        catch (Exception ex) when (ex is PortConversionException or JsonProjectionException)
        {
            Bound = new Dictionary<string, object?>();
            return ex;
        }
    }

    private async Task<Exception?> ReadHelpersAsync(
        CompiledNode node, IReadOnlyCollection<HelperPath> helperPaths, IHelperResolver helperResolver,
        CancellationToken cancellationToken)
    {
        try
        {
            HelperValues = await helperResolver.ReadAsync(helperPaths, cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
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
            NodeInputRules.EvaluateExpressionInputs(Bound, node, scope, rawInputNames);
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

    private static IEnumerable<int> HelperReadPositions(TypedExpression tree) =>
        tree.Reads().Where(read => read.Namespace == "helper").Select(read => read.Position);
}
