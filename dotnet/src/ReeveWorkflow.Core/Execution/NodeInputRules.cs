using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Core.Execution;

internal static class NodeInputRules
{
    internal static ExpressionEvaluationScope EvaluationScope(
        IReadOnlyDictionary<HelperPath, object?> helperValues,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> executedOutputs,
        IReadOnlyDictionary<string, object?>? parameters,
        TimeZoneInfo homeTimeZone,
        IReadOnlyCollection<ExpressionNamespaceBinding>? hostNamespaces,
        WorkflowTypeVocabulary? vocabulary,
        DateTimeOffset now)
    {
        var builder = new ExpressionEvaluationScope.Builder()
            .Vocabulary(vocabulary ?? WorkflowTypeVocabulary.Builtin)
            .Now(now, TimeZoneInfo.ConvertTime(now, homeTimeZone))
            .Helper(helperValues)
            .Previous((nodeId, output) => executedOutputs.TryGetValue(nodeId, out var outputs) && outputs.TryGetValue(output, out var value)
                ? (true, value)
                : (false, null))
            .Parameters(name => parameters is not null && parameters.TryGetValue(name, out var value) ? (true, value) : (false, null));
        foreach (var ns in hostNamespaces ?? [])
            builder.Namespace(ns);
        return builder.Build();
    }

    internal static void EvaluateExpressionInputs(
        Dictionary<string, object?> inputs, CompiledNode compiledNode, ExpressionEvaluationScope scope,
        IReadOnlySet<string>? rawInputs)
    {
        List<(string Name, object? Value)>? replacements = null;
        foreach (var (name, value) in inputs)
        {
            if (rawInputs?.Contains(name) == true || value is not string text || !ExpressionSource.IsExpression(text))
            {
                continue;
            }

            if (!compiledNode.Expressions.TryGetValue(name, out var expression) || !string.Equals(expression.Text, text, StringComparison.Ordinal))
            {
                continue;
            }

            var evaluated = TypedExpressionEvaluator.Evaluate(expression.Tree, scope);
            (replacements ??= []).Add((name, expression.Conversion is { } conversion ? conversion.Apply(evaluated) : evaluated));
        }

        if (replacements is not null)
            foreach (var (name, value) in replacements) inputs[name] = value;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IWorkflowBlockFactory, BlockConfigFieldDefinition[]> EnumFieldsByFactory = new();

    internal static WorkflowConfigValueNotAllowedException? RefuseValueOutsideEnum(
        IWorkflowBlockFactory factory, CompiledNode node, Dictionary<string, object?> inputs)
    {
        var fields = EnumFieldsByFactory.GetValue(factory,
            f => f.ConfigurationSchema.Where(c => c.Type == ConfigFieldType.Enum).ToArray());
        foreach (var field in fields)
        {
            if (!inputs.TryGetValue(field.Name, out var value) || value is null)
                continue;

            if (value is string { Length: 0 })
            {
                inputs.Remove(field.Name);
                continue;
            }

            var allowed = field.AllowedValues ?? [];
            if (value is string text && allowed.Contains(text, StringComparer.Ordinal))
                continue;

            return new WorkflowConfigValueNotAllowedException(node.NodeId, field.Name, allowed, value);
        }

        return null;
    }

    internal static WorkflowRequiredInputAbsentException? RefuseAbsentRequiredInput(
        CompiledNode compiled, IReadOnlyDictionary<string, object?> inputs)
    {
        for (var index = 0; index < compiled.RequiredInputs.Count; index++)
        {
            var name = compiled.RequiredInputs[index];
            if (!inputs.ContainsKey(name))
                return new WorkflowRequiredInputAbsentException(compiled.NodeId, name);
        }

        return null;
    }
}
