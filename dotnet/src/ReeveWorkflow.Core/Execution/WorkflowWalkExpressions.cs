using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Expressions;

namespace ReeveWorkflow.Core.Execution;

internal sealed record WorkflowWalkExpressions(
    TimeZoneInfo HomeTimeZone,
    IReadOnlyDictionary<string, object?>? Parameters,
    IReadOnlyCollection<ExpressionNamespaceBinding> HostNamespaces,
    WorkflowTypeVocabulary? Vocabulary,
    TimeProvider Clock)
{
    public ExpressionEvaluationScope Scope(
        IReadOnlyDictionary<HelperPath, object?> helperValues,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> executedOutputs) =>
        WorkflowGraphExecutor.EvaluationScope(helperValues, executedOutputs, Parameters, HomeTimeZone, HostNamespaces, Vocabulary,
            Clock.GetUtcNow());

    public BlockExpressions For(
        CompiledNode node,
        IReadOnlyDictionary<HelperPath, object?> helperValues,
        Dictionary<string, IReadOnlyDictionary<string, object?>> executedOutputs) =>
        new(node, () => Scope(helperValues, executedOutputs));
}
