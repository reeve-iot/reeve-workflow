using System.Text.Json.Serialization;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Core.Execution;

/// <summary>Stateless, pure helpers about the inputs of a node: wiring a mapping into them and finding the
/// expressions among them.</summary>
public static class WorkflowExecutionHelpers
{
    internal static void ApplyMappings(
        Dictionary<string, object?> inputs,
        string sourceNodeId,
        IReadOnlyList<WorkflowMappingDefinition> mappings,
        Dictionary<string, IReadOnlyDictionary<string, object?>> executedOutputs,
        CompiledNode compiled,
        HashSet<string>? wired = null)
    {
        for (var index = 0; index < mappings.Count; index++)
        {
            var mapping = mappings[index];
            if (mapping.IsLiteral)
                ApplyLiteral(inputs, sourceNodeId, mapping, compiled, wired);
            else
                ApplyWire(inputs, sourceNodeId, mapping, executedOutputs, compiled, wired);
        }
    }

    private static void ApplyLiteral(
        Dictionary<string, object?> inputs, string sourceNodeId, WorkflowMappingDefinition mapping, CompiledNode compiled,
        HashSet<string>? wired)
    {
        wired?.Remove(mapping.TargetInput);
        inputs[mapping.TargetInput] = compiled.TryBindLiteral(sourceNodeId, mapping.TargetInput, out var literal)
            ? literal
            : FreshLiteral(mapping.LiteralValue);
    }

    private static void ApplyWire(
        Dictionary<string, object?> inputs, string sourceNodeId, WorkflowMappingDefinition mapping,
        Dictionary<string, IReadOnlyDictionary<string, object?>> executedOutputs, CompiledNode compiled, HashSet<string>? wired)
    {
        if (!executedOutputs.TryGetValue(sourceNodeId, out var sourceOutputs) ||
            !sourceOutputs.TryGetValue(mapping.SourceOutput, out var value))
            return;

        if (compiled.ProjectionOf(sourceNodeId, mapping.TargetInput) is { } projection)
        {
            if (projection.TryBind(value, $"Input '{mapping.TargetInput}' of '{compiled.NodeId}' from '{sourceNodeId}'", out var projected))
            {
                inputs[mapping.TargetInput] = projected;
                wired?.Add(mapping.TargetInput);
            }

            return;
        }

        inputs[mapping.TargetInput] = compiled.BindWire(sourceNodeId, mapping.TargetInput, value);
        wired?.Add(mapping.TargetInput);
    }

    internal static object? FreshLiteral(object? value) => value switch
    {
        List<object?> list => FreshList(list),
        Dictionary<string, object?> map => FreshMap(map),
        _ => value
    };

    private static List<object?> FreshList(List<object?> source)
    {
        var copy = new List<object?>(source.Count);
        for (var index = 0; index < source.Count; index++) copy.Add(FreshLiteral(source[index]));
        return copy;
    }

    private static Dictionary<string, object?> FreshMap(Dictionary<string, object?> source)
    {
        var copy = new Dictionary<string, object?>(source.Count, source.Comparer);
        foreach (var entry in source) copy.Add(entry.Key, FreshLiteral(entry.Value));
        return copy;
    }

    internal static IReadOnlySet<string>? ExpressionInputNames(IWorkflowBlockFactory factory)
    {
        HashSet<string>? names = null;
        foreach (var input in factory.Inputs)
        {
            if (input.Type.IsExpression)
                (names ??= new HashSet<string>(StringComparer.Ordinal)).Add(input.Name);
        }

        return names;
    }

    public static bool HasExpressionInputs(
        Dictionary<string, object?> inputs,
        IReadOnlySet<string>? rawInputs)
    {
        foreach (var kv in inputs)
        {
            if (rawInputs != null && rawInputs.Contains(kv.Key))
                continue;
            if (kv.Value is string s && ExpressionSource.IsExpression(s))
                return true;
        }
        return false;
    }
}
