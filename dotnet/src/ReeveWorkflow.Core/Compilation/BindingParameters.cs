using ReeveWorkflow.Abstractions;

namespace ReeveWorkflow.Core.Compilation;

internal sealed class BindingParameters(CompilationContext context, BindingTerms terms)
{
    public void ResolveFree(NodeBinding binding)
    {
        foreach (var decl in binding.Decls.Where(d => d.Declared is { ContainsParameter: true }))
        {
            foreach (var site in binding.SitesOf(decl.Name))
                terms.Match(decl.Declared!, site, binding.Evidence);
        }

        binding.RefusedArguments = TypeArguments(binding);
        binding.Tainted = new HashSet<string>(binding.Decls.Where(d => d.Declared is not null && binding.WireRefused.Contains(d.Name))
            .SelectMany(d => TypeParameterBinding.Parameters(d.Declared!)), StringComparer.Ordinal);
        foreach (var parameter in binding.Shape.TypeParameters.Where(p => !binding.BodyBound.Contains(p.Name)))
            binding.States[parameter.Name] = Resolve(binding, parameter, binding.Evidence);
    }

    public void ResolveBodyBound(NodeBinding binding, List<ParameterEvidence> evidence)
    {
        foreach (var parameter in binding.Shape.TypeParameters.Where(p => binding.BodyBound.Contains(p.Name)))
            binding.States[parameter.Name] = Resolve(binding, parameter, evidence);
    }

    private HashSet<string> TypeArguments(NodeBinding binding)
    {
        var refused = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, text) in binding.Node.TypeArguments ?? new Dictionary<string, string>())
        {
            if (!binding.Shape.TypeParameters.Any(p => p.Name == name))
                continue;
            if (terms.Read(text, TermSeam.Stored, TermPosition.Input) is { } term)
                binding.Evidence.Add(new ParameterEvidence(name, EvidenceKind.Exact, term));
            else
                refused.Add(name);
        }

        return refused;
    }

    private ParameterState Resolve(NodeBinding binding, WorkflowTypeParameter parameter, List<ParameterEvidence> evidence)
    {
        if (binding.RefusedArguments.Contains(parameter.Name))
            return new ParameterState(PortState.Refused, null);

        var own = evidence.Where(e => e.Parameter == parameter.Name).ToList();
        var resolution = TypeParameterBinding.Resolve(own, terms.Vocabulary);
        switch (resolution.Kind)
        {
            case ParameterResolutionKind.Unbound:
                return new ParameterState(binding.Tainted.Contains(parameter.Name) ? PortState.Refused : PortState.Unbound, null);
            case ParameterResolutionKind.Conflict:
                context.Diagnostics.Add(binding.Diagnostic(CompilationRules.TypeParameterConflict,
                    $"Type parameter '{parameter.Name}' of node {terms.Named(binding.Frame, binding.Node.Id)} has no single binding: {Conflict(own)}.",
                    parameter.Name));
                return new ParameterState(PortState.Refused, null);
        }

        return Bound(binding, parameter, resolution.Term!);
    }

    private ParameterState Bound(NodeBinding binding, WorkflowTypeParameter parameter, PortTerm bound)
    {
        switch (TypeParameterBinding.Refusal(parameter, bound, terms.Vocabulary))
        {
            case null:
                return new ParameterState(PortState.Typed, bound);
            case CompilationRules.PortTypeJsonPosition:
                context.Diagnostics.Add(binding.Diagnostic(CompilationRules.PortTypeJsonPosition,
                    $"Type parameter '{parameter.Name}' of node {terms.Named(binding.Frame, binding.Node.Id)} is bound to {bound}, which contains Json; no binding holds Json.",
                    parameter.Name));
                return new ParameterState(PortState.Refused, null);
            default:
                var missing = parameter.Constraints.First(c => PortCapabilities.TryParse(c, out var capability) && !terms.Vocabulary.Implements(bound, capability));
                context.Diagnostics.Add(binding.Diagnostic(CompilationRules.TypeParameterConstraint,
                    $"Type parameter '{parameter.Name}' of node {terms.Named(binding.Frame, binding.Node.Id)} is bound to {bound}, which does not implement {missing}.",
                    parameter.Name));
                return new ParameterState(PortState.Refused, null);
        }
    }

    private static string Conflict(List<ParameterEvidence> evidence)
    {
        var exact = evidence.Where(e => e.Kind == EvidenceKind.Exact).Select(e => e.Term.ToString()).Distinct().ToList();
        return exact.Count > 1
            ? $"its exact bindings {string.Join(" and ", exact)} differ"
            : $"the terms {string.Join(", ", evidence.Select(e => e.Term.ToString()).Distinct())} have no least upper bound";
    }
}
