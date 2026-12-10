using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Core.Compilation;

internal sealed class BindingTerms(CompilationContext context)
{
    public WorkflowTypeVocabulary Vocabulary { get; } = context.Options.Vocabulary;

    public PortTerm? Read(string? text, TermSeam seam, TermPosition position) =>
        PortTermGrading.Grade(text, seam, position, context.Options.Vocabulary.Table, out _)?.Term;

    public EffectivePort Closed(string name, string? text, TermSeam seam, TermPosition position, bool isRequired) =>
        Read(text, seam, position) is { ContainsParameter: false } term
            ? EffectivePort.Typed(name, term, isRequired, text)
            : EffectivePort.Refused(name, isRequired, text ?? string.Empty);

    public EffectivePort DeclaredOutput(string name, string? text, bool collects)
    {
        if (!collects)
            return Closed(name, text, TermSeam.Stored, TermPosition.Output, false);
        return Read(text, TermSeam.Stored, TermPosition.Output) is { ContainsParameter: false } term && !BindingPass.HoldsCollectedJson(true, text)
            ? EffectivePort.Typed(name, PortTerm.CollectionOf(term.AsNullable()), false, PortTerm.CollectionOf(term.AsNullable()).ToString())
            : EffectivePort.Refused(name, false, text ?? string.Empty);
    }

    public EffectivePort Declared(string name, string text, TermPosition position, bool isRequired, IReadOnlyDictionary<string, ParameterState> states) =>
        Read(text, TermSeam.Declaration, position) is { } term
            ? Substituted(name, term, isRequired, states)
            : EffectivePort.Refused(name, isRequired, text);

    public CanvasSignature? Resolution(CanvasFrame frame, WorkflowNodeDefinition node, BlockShape shape) =>
        context.PortsUnresolved.Contains(new NodeKey(frame.Path, node.Id))
            ? null
            : EffectivePorts.TrustworthyResolution(frame, node, shape, context.Environment);

    public void Match(PortTerm declared, BindingSite site, List<ParameterEvidence> into)
    {
        switch (site.Kind)
        {
            case SiteKind.Wire:
                TypeParameterBinding.Match(declared, site.Term!, into, Vocabulary);
                break;
            case SiteKind.Expression when site.Term is not null:
                TypeParameterBinding.Match(declared, site.Term, into, Vocabulary);
                break;
            case SiteKind.Literal or SiteKind.Config:
                TypeParameterBinding.MatchLiteral(declared, site.Value, into, Vocabulary);
                break;
            case SiteKind.Projection when ProjectionType(site) is { } type:
                TypeParameterBinding.Match(declared, type, into, Vocabulary, exactMode: true);
                break;
        }
    }

    private static PortTerm? ProjectionType(BindingSite site) => site.Projection!.Type;

    public string Named(CanvasFrame frame, string nodeId) => context.NodeName(frame.Canvas, nodeId);

    public string Named(CanvasPath at, string? nodeId) => context.NodeName(at, nodeId ?? string.Empty);

    public static EffectivePort Substituted(string name, PortTerm declared, bool isRequired, IReadOnlyDictionary<string, ParameterState> states)
    {
        var named = TypeParameterBinding.Parameters(declared).Distinct(StringComparer.Ordinal).ToList();
        var text = declared.ToString();
        if (named.Any(n => !states.TryGetValue(n, out var s) || s.State == PortState.Refused))
            return EffectivePort.Refused(name, isRequired, text);
        var unbound = named.Where(n => states[n].State == PortState.Unbound).ToList();
        return unbound.Count > 0
            ? EffectivePort.Unbound(name, unbound, isRequired, text)
            : EffectivePort.Typed(name, TypeParameterBinding.Substitute(declared, n => states[n].Term)!, isRequired, text);
    }

    public static CanvasSignature Signature(FrameTypes types, IReadOnlyDictionary<string, ParameterState> states)
    {
        var outputs = (types.Outputs ?? []).Select(o => o.Deferred is { } term ? Substituted(o.Port.Name, term, o.Port.IsRequired, states) : o.Port).ToList();
        var inputs = types.Inputs ?? [];
        static PortShape Shape(EffectivePort p) => new(p.Name, p.Type, p.IsRequired);
        static UntypedPort Untyped(EffectivePort p) => new(p.Name, p.IsRequired);
        return new CanvasSignature(
            [.. inputs.Where(p => p.State == PortState.Typed).Select(Shape)],
            [.. outputs.Where(p => p.State == PortState.Typed).Select(Shape)])
        {
            UntypedInputs = [.. inputs.Where(p => p.State != PortState.Typed).Select(Untyped)],
            UntypedOutputs = [.. outputs.Where(p => p.State != PortState.Typed).Select(Untyped)],
        };
    }
}
