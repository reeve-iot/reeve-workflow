using System.Text.Json;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Core.Compilation;

internal sealed record InputDecl(
    string Name, PortTerm? Declared, bool IsRequired, EffectivePort? Given = null, PortTerm? Deferred = null,
    bool IsExpression = false, IReadOnlyList<ExpressionScopeVariable>? ScopeVariables = null, string? Text = null)
{
    public PortTerm? ExpressionResult => IsExpression ? Declared?.Arguments[0] : null;
}

internal readonly record struct ParameterState(PortState State, PortTerm? Term);

internal sealed class NodeBinding
{
    public required CanvasFrame Frame { get; init; }

    public required WorkflowNodeDefinition Node { get; init; }

    public required BlockShape Shape { get; init; }

    public required CompilationScope Scope { get; init; }

    public required FrameTypes FrameTypes { get; init; }

    public required IReadOnlyDictionary<string, WorkflowNodeDefinition> NodesById { get; init; }

    public required bool IsOutputNode { get; init; }

    public required bool IsInputNode { get; init; }

    public required bool BoundaryUnknown { get; init; }

    public required bool Unresolved { get; init; }

    public required bool Checks { get; init; }

    public required List<InputDecl> Decls { get; init; }

    public required ConfigSites ConfigSites { get; init; }

    public required List<(string SourceId, WorkflowMappingDefinition Mapping)> Mappings { get; init; }

    public required Dictionary<string, (string Source, WorkflowMappingDefinition Mapping)> Last { get; init; }

    public required HashSet<string> BodyBound { get; init; }

    public Dictionary<string, List<BindingSite>> Sites { get; } = new(StringComparer.Ordinal);

    public HashSet<string> WireRefused { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, PortTerm?> Projections { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, TypedExpression?> Expressions { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, string> Scoped { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, ParameterState> States { get; } = new(StringComparer.Ordinal);

    public List<ParameterEvidence> Evidence { get; } = [];

    public HashSet<string> RefusedArguments { get; set; } = new(StringComparer.Ordinal);

    public HashSet<string> Tainted { get; set; } = new(StringComparer.Ordinal);

    public List<EffectivePort> Inputs { get; } = [];

    public Dictionary<string, IReadOnlyDictionary<string, PortTerm>> ScopeTerms { get; } = new(StringComparer.Ordinal);

    public List<EffectivePort>? Outputs { get; set; }

    public NodeKey Key => new(Frame.Path, Node.Id);

    public IReadOnlyList<CanvasPathSegment> Path => Frame.Path.Segments;

    public void AddSite(string input, BindingSite site)
    {
        if (!Sites.TryGetValue(input, out var list))
            Sites[input] = list = [];
        list.Add(site);
    }

    public IEnumerable<BindingSite> SitesOf(string input) => Sites.GetValueOrDefault(input) ?? [];

    public CompilationDiagnostic Diagnostic(string ruleId, string message, string? port) =>
        new(ruleId, message, Node.Id, port, Path, Shape.Source);

    public JsonElement? ConfigValue(string input)
    {
        if (!WorkflowCompiler.MergeWouldForwardConfigKey(Node, input) || !Node.Config!.TryGetValue(input, out var raw))
            return null;
        if (raw.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
            || (raw.ValueKind == JsonValueKind.String && WorkflowCompiler.IsExpressionText(raw.GetString())))
            return null;
        if (raw.ValueKind == JsonValueKind.String && raw.GetString() == string.Empty
            && Shape.ConfigurationFields.Any(f => f.Name == input && f.Type == ConfigFieldType.Enum))
            return null;
        return raw;
    }
}
