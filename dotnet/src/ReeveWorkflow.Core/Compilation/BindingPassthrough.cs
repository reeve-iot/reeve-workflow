using System.Text.Json;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Core.Compilation;

internal sealed class BindingPassthrough(CompilationContext context, BindingTerms terms, BindingSources sources)
{
    public void Bind(NodeBinding binding)
    {
        var claimed = new HashSet<string>(binding.Inputs.Select(p => p.Name), StringComparer.Ordinal);
        foreach (var name in binding.Node.Passthrough ?? [])
        {
            if (claimed.Add(name) && Input(binding, name) is { } port)
                binding.Inputs.Add(port);
        }

        if (!binding.Checks)
            return;
        foreach (var name in (binding.Node.Passthrough ?? []).Distinct().Where(n => binding.Shape.Inputs.Any(p => p.Name == n && p.SecretValues)))
        {
            context.Diagnostics.Add(binding.Diagnostic(CompilationRules.SecretInputPassthrough,
                $"Input '{name}' of node {terms.Named(binding.Frame, binding.Node.Id)} holds secret values and cannot be forwarded by passthrough.", name));
        }
    }

    private EffectivePort? Input(NodeBinding binding, string name)
    {
        if (binding.Last.TryGetValue(name, out var fed))
        {
            if (fed.Mapping.IsLiteral)
                return Literal(binding, name, fed.Source, fed.Mapping);
            if (binding.NodesById.ContainsKey(fed.Source) && !sources.NamesNoOutput(binding.Frame, fed.Source, fed.Mapping.SourceOutput, binding.NodesById))
                return Wired(binding, name, fed.Source, fed.Mapping);
        }

        if (!WorkflowCompiler.MergeWouldForwardConfigKey(binding.Node, name) || !binding.Node.Config!.TryGetValue(name, out var raw))
            return null;
        if (raw.ValueKind == JsonValueKind.String && WorkflowCompiler.IsExpressionText(raw.GetString()))
            return Expressed(name, binding.Expressions);
        return Untermed(binding, name, raw, binding.Checks);
    }

    private EffectivePort Literal(NodeBinding binding, string name, string source, WorkflowMappingDefinition mapping)
    {
        if (WorkflowCompiler.IsExpressionText(mapping.LiteralValue as string))
            return Expressed(name, binding.Expressions);
        var edgeChecked = context.Bound.ContainsKey(new NodeKey(binding.Frame.Path, source));
        return Untermed(binding, name, mapping.LiteralValue, binding.Checks && edgeChecked);
    }

    private EffectivePort Wired(NodeBinding binding, string name, string source, WorkflowMappingDefinition mapping)
    {
        if (sources.SourcePort(binding.Frame, source, mapping.SourceOutput, binding.NodesById) is not { State: PortState.Typed } port
            || ProjectionTerms.IsJson(port.Term!) != (mapping.Projection is not null))
            return EffectivePort.Refused(name, false);
        return mapping.Projection is { } projection ? Projected(binding, name, projection) : EffectivePort.Typed(name, port.Term!, false);
    }

    private EffectivePort Projected(NodeBinding binding, string name, WorkflowProjection projection)
    {
        if (projection.Type is null)
        {
            if (binding.Checks)
            {
                context.Diagnostics.Add(binding.Diagnostic(CompilationRules.PortTypeUnresolved,
                    $"Port '{name}' of node {terms.Named(binding.Frame, binding.Node.Id)} is fed by a projection that states no type, so the name it passes on has none.",
                    name));
            }

            return EffectivePort.Refused(name, false);
        }

        return terms.Read(projection.Type, TermSeam.Stored, TermPosition.Input) is { } term
            ? EffectivePort.Typed(name, term, false)
            : EffectivePort.Refused(name, false);
    }

    private static EffectivePort Expressed(string name, Dictionary<string, TypedExpression?> expressions) =>
        expressions.GetValueOrDefault(name) is { } tree ? EffectivePort.Typed(name, tree.Term, false) : EffectivePort.Refused(name, false);

    private EffectivePort Untermed(NodeBinding binding, string name, object? value, bool checks)
    {
        if (TypeParameterBinding.LiteralTerm(value, terms.Vocabulary) is { Kind: not PortTermKind.Null } term)
            return EffectivePort.Typed(name, term, false);
        if (checks)
        {
            context.Diagnostics.Add(binding.Diagnostic(CompilationRules.PortTypeUnresolved,
                $"Port '{name}' of node {terms.Named(binding.Frame, binding.Node.Id)} is fed a value that has no type ({Describe(value)}), so the name it passes on has none.",
                name));
        }

        return EffectivePort.Refused(name, false);
    }

    private static string Describe(object? value) => value switch
    {
        null => "null",
        JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => "null",
        JsonElement { ValueKind: JsonValueKind.Object } or IDictionary<string, object?> => "an object",
        _ => "an array that is empty or whose elements have no common type",
    };
}
