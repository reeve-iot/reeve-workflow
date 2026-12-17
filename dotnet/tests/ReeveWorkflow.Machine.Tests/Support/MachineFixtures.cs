using System.Security.Cryptography;
using System.Text;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;

namespace ReeveWorkflow.Machine.Tests.Support;

internal sealed record CompiledFixture(WorkflowProgram Program, CompilationVerdict Verdict, Guid WorkflowId)
{
    public MachineProgram Lower() => MachineLowering.Lower(Program, WorkflowId, Verdict);
}

internal sealed record ChainOptions
{
    public bool ReverseDeclarations { get; init; }

    public string Literal { get; init; } = "x";

    public string WireFromA { get; init; } = "Out";

    public string Expression { get; init; } = "expr:${previous.a.Out}";
}

internal static class MachineFixtures
{
    public const string Step = "step";

    private static readonly Guid FixedWorkflowId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private static readonly Guid FixedVersionId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    public static IBlockShapeSource ShapeCatalogue(bool extraOutput = false, params BlockShape[] more) => Catalogue(
        [
            Shape(WorkflowGraphHelpers.WorkflowInputBlockTypeId),
            Shape(WorkflowGraphHelpers.WorkflowOutputBlockTypeId),
            Shape(Step,
                inputs: [("In", PortValueType.String, false), ("Other", PortValueType.String, false), ("Third", PortValueType.String, false),
                 ("Level", PortValueType.Number, false), ("Meta", PortValueType.Of("Map<String,Number>"), false)],
                outputs: extraOutput
                    ? [("Out", PortValueType.String), ("Extra", PortValueType.String), ("More", PortValueType.String)]
                    : [("Out", PortValueType.String), ("Extra", PortValueType.String)]),
            Shape("box", subCanvasNames: ["Body"]),
            Shape("flagsrc", outputs: [("Flag", PortValueType.Boolean)]),
            Shape("gate", inputs: [("Template", PortValueType.Of("Expression<Boolean>"), false)]),
            Shape("SubWorkflow", inputs: [("In", PortValueType.String, false)]),
            .. more,
        ]);

    public static CanvasSignature ChainSignature { get; } = Signature(
        inputs: [("Name", PortValueType.String, false)], outputs: [("Result", PortValueType.String, false)]);

    public static WorkflowNodeDefinition StepNode(string id, params (string Key, object Value)[] config) =>
        Node(id, Step, Ordered(config));

    public static WorkflowNodeDefinition Typed(string id, string blockTypeId, params (string Key, object Value)[] config) =>
        Node(id, blockTypeId, Ordered(config));

    private static Dictionary<string, object?> Ordered((string Key, object Value)[] config)
    {
        var map = new Dictionary<string, object?>();
        foreach (var (key, value) in config)
            map[key] = value;
        return map;
    }

    public static WorkflowDefinition Chain(ChainOptions? options = null)
    {
        options ??= new ChainOptions();
        (string, object)[] literals =
            [("Other", options.Literal), ("Third", "z"), ("Level", 1.5), ("Meta", new Dictionary<string, double> { ["x"] = 1.5, ["y"] = 2 })];
        (string, object)[] cConfig = [("Other", options.Expression), ("Third", "z")];
        if (options.ReverseDeclarations)
        {
            Array.Reverse(literals);
            Array.Reverse(cConfig);
        }

        var defaulted = StepNode("c", cConfig);
        defaulted.ErrorPolicy = new NodeErrorConfig(NodeErrorPolicy.ContinueWithDefault, """{"Out":"fallback"}""");
        var nodes = new List<WorkflowNodeDefinition>
        {
            StartNode(),
            StepNode("a", literals),
            StepNode("b"),
            defaulted,
            Node("out", WorkflowGraphHelpers.WorkflowOutputBlockTypeId),
        };
        (string, string)[] bToC = [("Out", "In"), ("Extra", "Third")];
        if (options.ReverseDeclarations)
            Array.Reverse(bToC);
        var edges = new List<WorkflowConnectionDefinition>
        {
            Edge("e0", "start", "a", ("Name", "In")),
            Edge("e1", "a", "b", (options.WireFromA, "In")),
            Edge("e2", "b", "c", bToC),
            Edge("e3", "c", "out", ("Extra", "Result")),
        };
        if (options.ReverseDeclarations)
        {
            nodes.Reverse();
            edges.Reverse();
        }

        return Graph(nodes, edges);
    }

    public static CompiledFixture Compile(
        WorkflowDefinition graph, IBlockShapeSource? blocks = null, CanvasSignature? signature = null, string? digest = null,
        CompilationOptions? compilation = null)
    {
        blocks ??= ShapeCatalogue();
        var options = compilation ?? new CompilationOptions();
        var result = WorkflowCompiler.Compile(graph, blocks, signature ?? ChainSignature, options);
        if (!result.Succeeded)
            throw new InvalidOperationException(
                "The fixture does not compile: " + string.Join("; ", result.Diagnostics.Select(d => $"{d.RuleId} {d.Message}")));

        var verdict = new CompilationVerdict(
            FixedVersionId,
            digest ?? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(graph.ToJson()))),
            DependencyFingerprint.Compute(result.BoundShapes.Values, options, NodePortEnvironment.Empty),
            true, [], [], DependencyFingerprint.CompilerVersion, DateTimeOffset.UnixEpoch);
        return new CompiledFixture(result.Program, verdict, FixedWorkflowId);
    }

    public static WorkflowConnectionDefinition Mixed(
        string id, string source, string target, (string Input, string Output)[] wires, (string Input, string Value)[] literals) =>
        new()
        {
            Id = id,
            SourceNodeId = source,
            TargetNodeId = target,
            Mappings = System.Text.Json.JsonSerializer.SerializeToElement(
                wires.ToDictionary(w => w.Input, w => (object)new { type = "direct", sourceOutputName = w.Output })
                    .Concat(literals.ToDictionary(l => l.Input, l => (object)new { type = "literal", literalValue = l.Value }))
                    .ToDictionary(entry => entry.Key, entry => entry.Value)),
        };

    public static string Describe(MachineValueKey key) => key.ToString();

    public static IReadOnlyList<string> Names(IEnumerable<MachineValueKey> keys) => [.. keys.Select(Describe)];

    public static int IndexOf(this MachineProgram program, string nodeId) =>
        program.Instructions.ToList().FindIndex(i => i is MachineLeaf leaf && leaf.Node.NodeId == nodeId);

    public static IReadOnlyList<string> LiveIn(this MachineProgram program, string nodeId) =>
        Names(program.Liveness[program.IndexOf(nodeId)].LiveIn);

    public static IReadOnlyList<string> LiveOut(this MachineProgram program, string nodeId) =>
        Names(program.Liveness[program.IndexOf(nodeId)].LiveOut);

    public static IReadOnlyList<string> ReadsOf(this MachineProgram program, string nodeId) =>
        Names(program.Instructions[program.IndexOf(nodeId)].Reads);

    public static MachineEnd End(this MachineProgram program) => (MachineEnd)program.Instructions[^1];

    public static MachineProgram FixedProgram() => Compile(Chain()).Lower();
}
