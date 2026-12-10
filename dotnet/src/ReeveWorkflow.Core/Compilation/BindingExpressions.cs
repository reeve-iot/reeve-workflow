using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Expressions;

namespace ReeveWorkflow.Core.Compilation;

internal sealed class BindingExpressions(CompilationContext context, BindingTerms terms)
{
    public void Type(NodeBinding binding)
    {
        foreach (var (target, source) in WorkflowCompiler.ExpressionSources(binding.Frame.Canvas, binding.Node))
        {
            if (binding.Decls.FirstOrDefault(d => d.Name == target) is { IsExpression: true, ScopeVariables.Count: > 0 })
                binding.Scoped[target] = source;
            else
                binding.Expressions[target] = Typed(binding, source, null);
        }

        foreach (var name in binding.Decls.Select(d => d.Name))
        {
            if (binding.Expressions.TryGetValue(name, out var result))
                binding.AddSite(name, new BindingSite(SiteKind.Expression, result?.Term));
            if (binding.ConfigSites.IsSite(name) && binding.ConfigValue(name) is { } config)
                binding.AddSite(name, new BindingSite(SiteKind.Config, Value: config));
        }
    }

    public void TypeScoped(NodeBinding binding)
    {
        foreach (var (target, source) in binding.Scoped)
        {
            var decl = binding.Decls.First(d => d.Name == target);
            var variables = new Dictionary<string, EffectivePort>(StringComparer.Ordinal);
            foreach (var declared in decl.ScopeVariables!)
                variables[declared.Name] = ScopeVariable(declared, binding.States);

            binding.ScopeTerms[target] = variables.Where(v => v.Value.State == PortState.Typed).ToDictionary(v => v.Key, v => v.Value.Term!, StringComparer.Ordinal);
            binding.Expressions[target] = Typed(binding, source, name => variables.TryGetValue(name, out var variable)
                ? ExpressionResolution.Port(variable, optional: false, terms.Vocabulary, $"scope variable '{name}' of input '{target}'")
                : ReadLookup.Missing($"input '{target}' of {terms.Named(binding.Frame, binding.Node.Id)} declares no scope variable '{name}'"));
            binding.AddSite(target, new BindingSite(SiteKind.Expression, binding.Expressions[target]?.Term));
        }
    }

    private EffectivePort ScopeVariable(ExpressionScopeVariable declared, IReadOnlyDictionary<string, ParameterState> states) =>
        terms.Read(declared.Type, TermSeam.Declaration, TermPosition.Input) is { } term
            ? BindingTerms.Substituted(declared.Name, term, false, states)
            : EffectivePort.Refused(declared.Name, false);

    private TypedExpression? Typed(NodeBinding binding, string source, Func<string, ReadLookup>? scopeVariables) =>
        ExpressionResolution.Type(
            binding.Node.Id, terms.Named(binding.Frame, binding.Node.Id), binding.Path, source, binding.Scope, binding.FrameTypes.Inputs,
            context.Options, context.Diagnostics, scopeVariables);
}
