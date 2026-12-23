using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;

namespace ReeveWorkflow.Machine;

internal sealed record WorkflowWalkExpressions(
    TimeZoneInfo HomeTimeZone,
    IReadOnlyDictionary<string, object?>? Parameters,
    IReadOnlyCollection<ExpressionNamespaceBinding> HostNamespaces,
    WorkflowTypeVocabulary? Vocabulary,
    TimeProvider Clock)
{
    public static async Task<WorkflowWalkExpressions> ResolveAsync(
        WorkflowGraphExecutorOptions options, TimeProvider clock, IServiceProvider services, Guid executionId, Guid? triggerId,
        TriggerEnvelope? triggerEnvelope, IReadOnlyDictionary<string, object?>? parameters, CancellationToken cancellationToken)
    {
        var homeTimeZone = await WorkflowHomeTimeZone.ResolveAsync(
            options.TimeZone, options.ResolveTimeZone, services, cancellationToken).ConfigureAwait(false);
        var hostNamespaces = await WorkflowExpressionNamespaces.MergeResolversAsync(
            options.ExpressionNamespaces,
            new ExpressionNamespaceScope(services, executionId, triggerId, triggerEnvelope),
            cancellationToken).ConfigureAwait(false);
        return new WorkflowWalkExpressions(
            homeTimeZone, parameters, hostNamespaces, ExpressionNamespaceValues.VocabularyOf(services), clock);
    }

    public ExpressionEvaluationScope Scope(
        IReadOnlyDictionary<HelperPath, object?> helperValues,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> executedOutputs) =>
        NodeInputRules.EvaluationScope(helperValues, executedOutputs, Parameters, HomeTimeZone, HostNamespaces, Vocabulary,
            Clock.GetUtcNow());

    public BlockExpressions For(
        CompiledNode node,
        IReadOnlyDictionary<HelperPath, object?> helperValues,
        Dictionary<string, IReadOnlyDictionary<string, object?>> executedOutputs) =>
        new(node, () => Scope(helperValues, executedOutputs));
}
