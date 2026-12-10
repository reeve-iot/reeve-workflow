using ReeveWorkflow.Abstractions;

namespace ReeveWorkflow.Core.Compilation;

internal sealed class BindingBodies(
    CompilationContext context, HashSet<CanvasPath> ambiguous, BindingTerms terms, BindingParameters parameters, BindingGrades grades,
    Action<CanvasFrame, FrameTypes> visit)
{
    private sealed record Body(CanvasPath Path, FrameTypes Types);

    public void Bind(NodeBinding binding)
    {
        var bodies = Visit(binding);
        var deferred = bodies.SelectMany(b => b.Types.Deferred).ToList();
        if (binding.BodyBound.Count > 0)
            ResolveBodyBound(binding, bodies, deferred);

        if (!binding.Checks)
            return;
        foreach (var site in deferred.Where(d => d.Site.Kind != SiteKind.Wire || d.Site.Term is not null))
        {
            if (DeferredTerm(bodies, site) is { } term && BindingTerms.Substituted(site.Port, term, false, binding.States) is { State: PortState.Typed } target)
                grades.Grade(site.Path, site.NodeId, site.Port, target, site.Site, site.BlockSource, configField: null);
        }
    }

    private void ResolveBodyBound(NodeBinding binding, List<Body> bodies, List<DeferredSite> deferred)
    {
        var bodyEvidence = binding.Evidence.Where(e => e.Kind == EvidenceKind.Exact && binding.BodyBound.Contains(e.Parameter)).ToList();
        foreach (var site in deferred)
        {
            if (DeferredTerm(bodies, site) is not { } term)
                continue;
            if (site.Site.Kind == SiteKind.Wire && site.Site.Term is null)
                binding.Tainted.UnionWith(TypeParameterBinding.Parameters(term));
            else
                terms.Match(term, site.Site, bodyEvidence);
        }

        parameters.ResolveBodyBound(binding, bodyEvidence);
        foreach (var body in bodies)
        {
            context.Signatures[body.Path] = BindingTerms.Signature(body.Types, binding.States);
            context.BodyOutputs[body.Path] = [.. (body.Types.Outputs ?? []).Where(o => o.Deferred is not null)
                .Select(o => BindingTerms.Substituted(o.Port.Name, o.Deferred!, o.Port.IsRequired, binding.States))];
        }
    }

    private List<Body> Visit(NodeBinding binding)
    {
        var bodies = new List<Body>();
        foreach (var name in binding.Shape.SubCanvasNames)
        {
            if (binding.Node.SubCanvases is null || !binding.Node.SubCanvases.TryGetValue(name, out var canvas))
                continue;
            var child = binding.Frame.Child(binding.Node.Id, name, canvas);
            if (ambiguous.Contains(child.Path) || context.Visited.Contains(child.Path))
                continue;

            var types = new FrameTypes(Inputs(binding, name), Outputs(binding, name));
            context.Signatures[child.Path] = BindingTerms.Signature(types, binding.States);
            visit(child, types);
            bodies.Add(new Body(child.Path, types));
        }

        return bodies;
    }

    private List<EffectivePort> Inputs(NodeBinding binding, string name)
    {
        var claimed = new HashSet<string>(StringComparer.Ordinal);
        var inputs = (binding.Shape.SubCanvasInputs.GetValueOrDefault(name) ?? []).Where(p => claimed.Add(p.Name))
            .Select(p => terms.Declared(p.Name, p.Type.Name, TermPosition.Input, p.IsRequired, binding.States)).ToList();
        foreach (var forwarded in binding.Node.Passthrough ?? [])
        {
            if (binding.Inputs.FirstOrDefault(p => p.Name == forwarded) is { } port && claimed.Add(forwarded))
                inputs.Add(port with { IsRequired = false });
        }

        return inputs;
    }

    private List<FrameOutput> Outputs(NodeBinding binding, string name)
    {
        var taken = new HashSet<string>(StringComparer.Ordinal);
        var outputs = (binding.Shape.SubCanvasOutputs.GetValueOrDefault(name) ?? []).Where(p => taken.Add(p.Name))
            .Select(p => Output(binding, p)).ToList();
        foreach (var declared in binding.Node.OutputPorts ?? [])
        {
            if (declared.Sources is null || !declared.Sources.TryGetValue(name, out var rawKey) || !taken.Add(rawKey))
                continue;
            outputs.Add(new FrameOutput(terms.Closed(rawKey, declared.Type, TermSeam.Stored, TermPosition.Output, false)));
        }

        return outputs;
    }

    private FrameOutput Output(NodeBinding binding, PortShape port)
    {
        var term = terms.Read(port.Type.Name, TermSeam.Declaration, TermPosition.Output);
        if (term is null)
            return new FrameOutput(EffectivePort.Refused(port.Name, port.IsRequired, port.Type.Name));
        return TypeParameterBinding.Parameters(term).Any(binding.BodyBound.Contains)
            ? new FrameOutput(EffectivePort.Refused(port.Name, port.IsRequired, term.ToString()), term)
            : new FrameOutput(BindingTerms.Substituted(port.Name, term, port.IsRequired, binding.States));
    }

    private static PortTerm? DeferredTerm(List<Body> bodies, DeferredSite site) =>
        bodies.FirstOrDefault(b => b.Path.Equals(site.Path))?.Types.Outputs?.FirstOrDefault(o => o.Port.Name == site.Port)?.Deferred;
}
