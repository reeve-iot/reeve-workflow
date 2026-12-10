using ReeveWorkflow.Core.JsonPath;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Core.Compilation;

internal sealed class BindingWires(CompilationContext context, BindingTerms terms, BindingSources sources)
{
    public void Bind(NodeBinding binding)
    {
        foreach (var (sourceId, mapping) in binding.Mappings)
        {
            binding.Projections.Remove(mapping.TargetInput);
            if (mapping.IsLiteral)
                BindLiteral(binding, mapping);
            else
                BindWire(binding, sourceId, mapping);
        }

        sources.ReportUnknownSourceOutputs(binding);
    }

    private void BindLiteral(NodeBinding binding, WorkflowMappingDefinition mapping)
    {
        var input = mapping.TargetInput;
        if (binding.Checks && mapping.Projection is not null)
            RefuseProjection(binding, input, $"The literal mapping into input '{input}' of {terms.Named(binding.Frame, binding.Node.Id)} holds a projection; only a wire from a Json port takes one.");
        if (!WorkflowCompiler.IsExpressionText(mapping.LiteralValue as string))
            binding.AddSite(input, new BindingSite(SiteKind.Literal, Value: mapping.LiteralValue));
    }

    private void BindWire(NodeBinding binding, string sourceId, WorkflowMappingDefinition mapping)
    {
        var input = mapping.TargetInput;
        var projected = mapping.Projection is { } stored ? ReadProjection(binding, sourceId, mapping, stored) : null;
        if (mapping.Projection is not null && projected is null)
        {
            binding.WireRefused.Add(input);
            return;
        }

        if (sources.SourcePort(binding.Frame, sourceId, mapping.SourceOutput, binding.NodesById) is not { } port)
        {
            binding.WireRefused.Add(input);
            return;
        }

        switch (port.State)
        {
            case PortState.Typed when CarriesJson(port) != (projected is not null):
                binding.WireRefused.Add(input);
                if (binding.Checks)
                    RefuseProjection(binding, input, ProjectionMismatch(binding, sourceId, mapping, port, projected is null));
                break;
            case PortState.Typed when projected is not null:
                binding.Projections[input] = projected.Type;
                binding.AddSite(input, new BindingSite(SiteKind.Projection, port.Term, SourceNode: sourceId, SourceOutput: mapping.SourceOutput, Projection: projected));
                break;
            case PortState.Typed:
                binding.AddSite(input, new BindingSite(SiteKind.Wire, port.Term, SourceNode: sourceId, SourceOutput: mapping.SourceOutput));
                break;
            case PortState.Unbound:
                binding.WireRefused.Add(input);
                if (binding.Checks)
                    ReportUnboundSource(binding, sourceId, mapping, port);
                break;
            default:
                binding.WireRefused.Add(input);
                break;
        }
    }

    private static bool CarriesJson(EffectivePort port) => ProjectionTerms.IsJson(port.Term!);

    private string ProjectionMismatch(NodeBinding binding, string sourceId, WorkflowMappingDefinition mapping, EffectivePort port, bool needsProjection) =>
        needsProjection
            ? $"Output '{mapping.SourceOutput}' of {terms.Named(binding.Frame, sourceId)} carries {port.Term}, so the wire into input '{mapping.TargetInput}' of {terms.Named(binding.Frame, binding.Node.Id)} needs a projection."
            : $"Output '{mapping.SourceOutput}' of {terms.Named(binding.Frame, sourceId)} carries {port.Term}, not Json, so the wire into input '{mapping.TargetInput}' of {terms.Named(binding.Frame, binding.Node.Id)} takes no projection.";

    private void ReportUnboundSource(NodeBinding binding, string sourceId, WorkflowMappingDefinition mapping, EffectivePort port) =>
        context.Diagnostics.Add(binding.Diagnostic(CompilationRules.TypeParameterUnbound,
            $"Output '{mapping.SourceOutput}' of {terms.Named(binding.Frame, sourceId)} has a type naming the type parameter '{port.UnboundParameters[0]}', "
            + $"which nothing binds, so input '{mapping.TargetInput}' of {terms.Named(binding.Frame, binding.Node.Id)} cannot read it.",
            mapping.TargetInput));

    private ProjectionSite? ReadProjection(NodeBinding binding, string sourceId, WorkflowMappingDefinition mapping, WorkflowProjection stored)
    {
        var input = mapping.TargetInput;
        var wire = $"The projection on the wire from output '{mapping.SourceOutput}' of {terms.Named(binding.Frame, sourceId)} into input '{input}' of {terms.Named(binding.Frame, binding.Node.Id)}";
        if (!JsonPathQuery.TryParse(stored.Path, out var query, out var error))
        {
            if (binding.Checks)
                RefuseProjection(binding, input, error.IsProjectionRestriction
                    ? error.Message
                    : $"{wire} has the path '{stored.Path}', which is not an RFC 9535 query: {error.Message}");
            return null;
        }

        if (stored.Type is null)
            return new ProjectionSite(query, stored.Mode is not null, null, binding.IsOutputNode);
        if (binding.Decls.FirstOrDefault(d => d.Name == input) is { } decl && (decl.Declared ?? decl.Deferred) is { } declared
            && !declared.ContainsParameter)
        {
            if (binding.Checks)
                RefuseProjection(binding, input, $"{wire} states the type '{stored.Type}', but the input's term {declared} names no type parameter, so the projection takes that term.");
            return null;
        }

        return terms.Read(stored.Type, TermSeam.Stored, TermPosition.Input) is { } type
            ? new ProjectionSite(query, stored.Mode is not null, type, binding.IsOutputNode)
            : null;
    }

    private void RefuseProjection(NodeBinding binding, string input, string message) =>
        context.Diagnostics.Add(binding.Diagnostic(CompilationRules.JsonProjectionInvalid, message, input));
}
