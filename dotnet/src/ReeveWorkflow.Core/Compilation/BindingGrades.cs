using System.Text.Json;
using ReeveWorkflow.Abstractions;

namespace ReeveWorkflow.Core.Compilation;

internal sealed class BindingGrades(CompilationContext context, BindingTerms terms)
{
    public void Grade(CanvasPath at, string nodeId, string input, EffectivePort port, BindingSite site, string? blockSource, ConfigFieldShape? configField)
    {
        var path = at.Segments;
        switch (site.Kind)
        {
            case SiteKind.Expression when site.Term is not null && !ExpressionFits(site.Term, port):
                context.Diagnostics.Add(new CompilationDiagnostic(CompilationRules.ExpressionResultTypeMismatch,
                    $"Expression for input '{input}' of {terms.Named(at, nodeId)} yields {site.Term}, which the input cannot take ({port.Term}).",
                    nodeId, input, path, blockSource));
                break;
            case SiteKind.Projection:
                GradeProjection(at, nodeId, input, port.Term!, site, blockSource);
                break;
            case SiteKind.Wire when !WireFits(site, port):
                context.Diagnostics.Add(new CompilationDiagnostic(CompilationRules.PortTypeMismatch,
                    $"Output '{site.SourceOutput}' of {terms.Named(at, site.SourceNode)} carries {site.Term}, which input "
                    + $"'{input}' of {terms.Named(at, nodeId)} cannot take ({port.Term}).",
                    nodeId, input, path, blockSource));
                break;
            case SiteKind.Literal:
                GradeLiteral(at, nodeId, input, port, site, blockSource, configField);
                break;
            case SiteKind.Config when configField?.Type != ConfigFieldType.Enum
                && site.Value is JsonElement { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } raw
                && !terms.Vocabulary.IsLiteralOf(raw, port.Type):
                context.Diagnostics.Add(new CompilationDiagnostic(CompilationRules.LiteralPortValueInvalid,
                    configField is null
                        ? $"Configuration value for input '{input}' of {terms.Named(at, nodeId)} cannot be read as {port.Term}."
                        : $"Configuration field '{input}' of {terms.Named(at, nodeId)} cannot be read as {port.Term}.",
                    nodeId, input, path, blockSource));
                break;
        }
    }

    private void GradeLiteral(CanvasPath at, string nodeId, string input, EffectivePort port, BindingSite site, string? blockSource, ConfigFieldShape? configField)
    {
        if (!terms.Vocabulary.IsLiteralOf(site.Value, port.Type))
        {
            context.Diagnostics.Add(new CompilationDiagnostic(CompilationRules.LiteralPortValueInvalid,
                $"Literal for input '{input}' of {terms.Named(at, nodeId)} cannot be read as {port.Term}.", nodeId, input, at.Segments, blockSource));
            return;
        }

        if (configField is not { Type: ConfigFieldType.Enum } enumField)
            return;
        var text = site.Value switch { string s => s, JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(), _ => null };
        var allowed = enumField.AllowedValues ?? [];
        if (text != string.Empty && (text is null || !allowed.Contains(text, StringComparer.Ordinal)))
        {
            context.Diagnostics.Add(new CompilationDiagnostic(CompilationRules.LiteralPortValueInvalid,
                $"Literal for input '{input}' of {terms.Named(at, nodeId)} must be a string equal to one of "
                + $"{string.Join(", ", allowed.Select(name => "'" + name + "'"))}.",
                nodeId, input, at.Segments, blockSource));
        }
    }

    private void GradeProjection(CanvasPath at, string nodeId, string input, PortTerm target, BindingSite site, string? blockSource)
    {
        var projection = site.Projection!;
        var term = projection.Type ?? target;
        var into = $"The projection from output '{site.SourceOutput}' of {terms.Named(at, site.SourceNode)} into input '{input}' of {terms.Named(at, nodeId)}";
        var refusal = ProjectionTerms.Refusal(term, projection.Query, projection.JsonText, projection.IntoWorkflowOutput, terms.Vocabulary);
        if (refusal is not null)
        {
            context.Diagnostics.Add(new CompilationDiagnostic(CompilationRules.JsonProjectionInvalid, $"{into} {refusal}", nodeId, input, at.Segments, blockSource));
            return;
        }

        if (projection.Type is not null && !terms.Vocabulary.IsAssignable(term, target))
        {
            context.Diagnostics.Add(new CompilationDiagnostic(CompilationRules.PortTypeMismatch,
                $"{into} delivers {term}, which the input cannot take ({target}).", nodeId, input, at.Segments, blockSource));
        }
    }

    public void GradeExpressionInput(NodeBinding binding, string input, PortTerm result, List<BindingSite> sites)
    {
        foreach (var site in sites)
        {
            switch (site.Kind)
            {
                case SiteKind.Wire or SiteKind.Projection:
                    context.Diagnostics.Add(binding.Diagnostic(CompilationRules.PortTypeMismatch,
                        $"Output '{site.SourceOutput}' of {terms.Named(binding.Frame.Path, site.SourceNode)} is wired into input '{input}' of {terms.Named(binding.Frame.Path, binding.Node.Id)}, which holds an "
                        + $"expression (Expression<{result}>) and takes no wire.",
                        input));
                    break;
                case SiteKind.Literal or SiteKind.Config:
                    context.Diagnostics.Add(binding.Diagnostic(CompilationRules.LiteralPortValueInvalid,
                        $"{(site.Kind == SiteKind.Config ? "Configuration value" : "Literal")} for input '{input}' of {terms.Named(binding.Frame.Path, binding.Node.Id)} must be "
                        + $"an expr: text (Expression<{result}>).",
                        input));
                    break;
                case SiteKind.Expression when site.Term is not null && !ResultFits(site.Term, result):
                    context.Diagnostics.Add(binding.Diagnostic(CompilationRules.ExpressionResultTypeMismatch,
                        $"Expression for input '{input}' of {terms.Named(binding.Frame.Path, binding.Node.Id)} yields {site.Term}, which is not assignable to {result}.",
                        input));
                    break;
            }
        }
    }

    public void ReportShapeMismatch(NodeBinding binding, string input, PortTerm declared, BindingSite site)
    {
        var at = binding.Frame.Path;
        var nodeId = binding.Node.Id;
        context.Diagnostics.Add(site.Kind switch
        {
            SiteKind.Wire => binding.Diagnostic(CompilationRules.PortTypeMismatch,
                $"Output '{site.SourceOutput}' of {terms.Named(at, site.SourceNode)} carries {site.Term}, which input '{input}' of {terms.Named(at, nodeId)} "
                + $"cannot take ({declared}) for any binding.",
                input),
            SiteKind.Expression => binding.Diagnostic(CompilationRules.ExpressionResultTypeMismatch,
                $"Expression for input '{input}' of {terms.Named(at, nodeId)} yields {site.Term}, which the input cannot take ({declared}) for any binding.",
                input),
            SiteKind.Projection => binding.Diagnostic(CompilationRules.PortTypeMismatch,
                $"The projection from output '{site.SourceOutput}' of {terms.Named(at, site.SourceNode)} delivers {site.Projection!.Type}, which input '{input}' "
                + $"of {terms.Named(at, nodeId)} cannot take ({declared}) for any binding.",
                input),
            _ => binding.Diagnostic(CompilationRules.LiteralPortValueInvalid,
                $"{(site.Kind == SiteKind.Config ? "Configuration value" : "Literal")} for input '{input}' of {terms.Named(at, nodeId)} "
                + $"cannot be read as {declared} for any binding.",
                input),
        });
    }

    public static bool NeedsBinding(BindingSite site) => site.Kind switch
    {
        SiteKind.Wire or SiteKind.Expression => site.Term is not null,
        _ => true,
    };

    public bool AwaitsBinding(PortTerm declared, BindingSite site)
    {
        var probe = new List<ParameterEvidence>();
        terms.Match(declared, site, probe);
        if (probe.Count > 0 || site is { Kind: SiteKind.Expression, Term.Kind: PortTermKind.Null } or { Kind: SiteKind.Projection, Projection.Type: null })
            return true;
        return site.Kind is SiteKind.Literal or SiteKind.Config
            && TypeParameterBinding.LiteralTerm(site.Value, terms.Vocabulary) is null or { Kind: PortTermKind.Null }
            && TypeParameterBinding.MayWaitForBinding(site.Value, declared);
    }

    public bool ResultFits(PortTerm result, PortTerm target) => terms.Vocabulary.IsAssignable(result, target);

    private bool ExpressionFits(PortTerm result, EffectivePort port) => ResultFits(result, port.Term!);

    private bool WireFits(BindingSite site, EffectivePort port) => terms.Vocabulary.IsAssignable(site.Term!, port.Term!);
}
