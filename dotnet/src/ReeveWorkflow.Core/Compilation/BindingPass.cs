using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.JsonPath;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Core.Compilation;

internal enum PortState
{
    Typed,
    Unbound,
    Refused,
}

internal sealed record EffectivePort(
    string Name, PortState State, PortTerm? Term, bool IsRequired, IReadOnlyList<string> UnboundParameters, string? Declared = null)
{
    public static EffectivePort Typed(string name, PortTerm term, bool isRequired, string? declared = null) =>
        new(name, PortState.Typed, term, isRequired, [], declared);

    public static EffectivePort Unbound(string name, IReadOnlyList<string> parameters, bool isRequired, string? declared = null) =>
        new(name, PortState.Unbound, null, isRequired, parameters, declared);

    public static EffectivePort Refused(string name, bool isRequired, string? declared = null) =>
        new(name, PortState.Refused, null, isRequired, [], declared);

    public PortValueType Type => PortValueType.Of(Term!.ToString());
}

internal sealed record NodeTypes(
    IReadOnlyList<EffectivePort> Inputs, IReadOnlyList<EffectivePort>? Outputs, IReadOnlyDictionary<string, PortTerm?> Bindings,
    IReadOnlyDictionary<string, TypedExpression> Expressions,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, PortTerm>> ScopeVariables,
    IReadOnlyDictionary<string, PortTerm?> Projections)
{
    public IEnumerable<EffectivePort> RequiredInputs => Inputs.Where(p => p.IsRequired);
}

internal sealed class FrameTypes(IReadOnlyList<EffectivePort>? inputs, IReadOnlyList<FrameOutput>? outputs)
{
    public IReadOnlyList<EffectivePort>? Inputs { get; } = inputs;

    public IReadOnlyList<FrameOutput>? Outputs { get; } = outputs;

    public List<DeferredSite> Deferred { get; } = [];
}

internal sealed record FrameOutput(EffectivePort Port, PortTerm? Deferred = null);

internal sealed record DeferredSite(CanvasPath Path, string NodeId, string Port, BindingSite Site, string? BlockSource);

internal enum SiteKind
{
    Wire,
    Literal,
    Config,
    Expression,
    Projection,
}

internal sealed record BindingSite(
    SiteKind Kind, PortTerm? Term = null, object? Value = null, string? SourceNode = null, string? SourceOutput = null,
    ProjectionSite? Projection = null);

internal sealed record ProjectionSite(JsonPathQuery Query, bool JsonText, PortTerm? Type, bool IntoWorkflowOutput);

internal sealed class BindingPass
{
    private readonly CompilationContext context;
    private readonly HashSet<CanvasPath> ambiguous;
    private readonly BindingTerms terms;
    private readonly BindingInputDeclarations declarations;
    private readonly BindingWires wires;
    private readonly BindingExpressions expressions;
    private readonly BindingParameters parameters;
    private readonly BindingPassthrough passthrough;
    private readonly BindingBodies bodies;
    private readonly BindingOutputs outputs;
    private readonly BindingChecks checks;

    public BindingPass(CompilationContext context, HashSet<CanvasPath> ambiguous)
    {
        this.context = context;
        this.ambiguous = ambiguous;
        terms = new BindingTerms(context);
        var sources = new BindingSources(context, terms);
        var grades = new BindingGrades(context, terms);
        declarations = new BindingInputDeclarations(terms);
        wires = new BindingWires(context, terms, sources);
        expressions = new BindingExpressions(context, terms);
        parameters = new BindingParameters(context, terms);
        passthrough = new BindingPassthrough(context, terms, sources);
        bodies = new BindingBodies(context, ambiguous, terms, parameters, grades, VisitCanvas);
        outputs = new BindingOutputs(terms);
        checks = new BindingChecks(context, terms, grades);
    }

    public void Visit(CanvasFrame frame)
    {
        if (context.Visited.Contains(frame.Path) || ambiguous.Contains(frame.Path))
            return;

        if (context.Signatures.TryGetValue(frame.Path, out var root))
        {
            VisitCanvas(frame, new FrameTypes(
                [.. root.Inputs.Select(p => terms.Closed(p.Name, p.Type.Name, TermSeam.Stored, TermPosition.Input, p.IsRequired))],
                [.. root.Outputs.Select(p => new FrameOutput(terms.Closed(p.Name, p.Type.Name, TermSeam.Stored, TermPosition.Output, p.IsRequired)))]));
        }
        else
        {
            VisitCanvas(frame, new FrameTypes(null, null));
        }
    }

    internal static bool HoldsCollectedJson(bool collects, string? rawType) =>
        collects && rawType is not null && PortTerm.TryParse(rawType, PortTermGrammar.Document, out var term, out _) && WorkflowTypeRecord.HoldsJson(term);

    private void VisitCanvas(CanvasFrame frame, FrameTypes types)
    {
        var outer = context.FaultAt;
        context.FaultAt = frame.Path;
        VisitNodes(frame, types);
        context.FaultAt = outer;
    }

    private void VisitNodes(CanvasFrame frame, FrameTypes types)
    {
        context.Visited.Add(frame.Path);
        context.Frames[frame.Path] = types;
        if (!context.Order.TryGetValue(frame.Path, out var order))
        {
            foreach (var output in (types.Outputs ?? []).Where(o => o.Deferred is not null))
                types.Deferred.Add(new DeferredSite(frame.Path, string.Empty, output.Port.Name, new BindingSite(SiteKind.Wire), null));
            return;
        }

        var nodesById = context.NodesById(frame.Canvas);
        var scope = CompilationScope.Over(order, nodesById);
        context.Scopes[frame.Path] = scope;
        foreach (var node in frame.Canvas.Nodes.Where(n => n.BlockTypeId == WorkflowGraphHelpers.WorkflowInputBlockTypeId))
            scope.Publish(node.Id, types.Inputs);

        foreach (var nodeId in order)
        {
            context.Cancellation.ThrowIfCancellationRequested();
            if (nodesById.TryGetValue(nodeId, out var node) && context.Bound.TryGetValue(new NodeKey(frame.Path, node.Id), out var shape))
                VisitNode(Open(frame, node, shape, scope, types, nodesById));
        }
    }

    private NodeBinding Open(
        CanvasFrame frame, WorkflowNodeDefinition node, BlockShape shape, CompilationScope scope, FrameTypes frameTypes,
        IReadOnlyDictionary<string, WorkflowNodeDefinition> nodesById)
    {
        var isOutputNode = node.BlockTypeId == WorkflowGraphHelpers.WorkflowOutputBlockTypeId;
        var isInputNode = node.BlockTypeId == WorkflowGraphHelpers.WorkflowInputBlockTypeId;
        var boundaryUnknown = (isOutputNode && frameTypes.Outputs is null) || (isInputNode && frameTypes.Inputs is null);
        var all = EffectivePorts.MappingsInto(frame.Canvas, node.Id).ToList();
        var last = new Dictionary<string, (string Source, WorkflowMappingDefinition Mapping)>(StringComparer.Ordinal);
        foreach (var (source, mapping) in all)
            last[mapping.TargetInput] = (source, mapping);

        return new NodeBinding
        {
            Frame = frame,
            Node = node,
            Shape = shape,
            Scope = scope,
            FrameTypes = frameTypes,
            NodesById = nodesById,
            IsOutputNode = isOutputNode,
            IsInputNode = isInputNode,
            BoundaryUnknown = boundaryUnknown,
            Unresolved = context.PortsUnresolved.Contains(new NodeKey(frame.Path, node.Id)) || boundaryUnknown,
            Checks = WorkflowCompiler.IsSigned(frame.Path, context),
            Decls = declarations.Of(frame, node, shape, frameTypes),
            ConfigSites = ConfigSites.Of(frame, node, shape, context),
            Mappings = [.. all.Where(m => context.Bound.ContainsKey(new NodeKey(frame.Path, m.SourceNodeId)))],
            Last = last,
            BodyBound = BlockDeclarationRules.BodyBound(shape),
        };
    }

    private void VisitNode(NodeBinding binding)
    {
        wires.Bind(binding);
        expressions.Type(binding);
        parameters.ResolveFree(binding);
        binding.Inputs.AddRange(binding.Decls.Select(decl => decl.Given ?? (decl.Declared is { } declared
            ? BindingTerms.Substituted(decl.Name, declared, decl.IsRequired, binding.States)
            : EffectivePort.Refused(decl.Name, decl.IsRequired, decl.Text ?? string.Empty))));
        expressions.TypeScoped(binding);
        passthrough.Bind(binding);
        checks.ReportSecretKeys(binding);
        bodies.Bind(binding);
        binding.Outputs = binding.BoundaryUnknown ? null : outputs.Of(binding);
        checks.GradeInputs(binding);
        checks.GradeUndeclared(binding);

        var trees = binding.Expressions.Where(e => e.Value is not null).ToDictionary(e => e.Key, e => e.Value!, StringComparer.Ordinal);
        var nodeTypes = new NodeTypes(binding.Inputs, binding.Outputs, binding.States.ToDictionary(s => s.Key, s => s.Value.Term, StringComparer.Ordinal),
            trees, binding.ScopeTerms, binding.Projections);
        context.Types[binding.Key] = nodeTypes;
        checks.GradeAfterTypes(binding, nodeTypes);
        if (!binding.IsInputNode)
            binding.Scope.Publish(binding.Node.Id, binding.Unresolved ? null : binding.Outputs);
    }
}
