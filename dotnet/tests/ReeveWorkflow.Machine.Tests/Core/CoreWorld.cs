using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting.Defaults;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using ReeveWorkflow.Machine.Tests.Leaf;
using ReeveWorkflow.Machine.Tests.Support;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;

namespace ReeveWorkflow.Machine.Tests.Core;

internal static class ScriptBlock
{
    public const string Id = "script";
}

internal sealed class CoreWorld
{
    public static readonly Guid ExecutionId = Guid.Parse("33333333-3333-3333-3333-333333333333");

    public static readonly Guid UserId = Guid.Parse("44444444-4444-4444-4444-444444444444");

    public static readonly DateTimeOffset Start = new(2026, 12, 17, 10, 30, 0, TimeSpan.Zero);

    private readonly WorkflowDefinition graph;

    private CoreWorld(
        WorkflowDefinition graph, RecordingLedger state, FakeTimeProvider clock, bool idempotent, bool retryOnly, bool requiredIn,
        long maxOutputBytes, IHelperResolver? helpers, IReadOnlyList<WorkflowExpressionNamespace> namespaces,
        CanvasSignature? signature = null, IReadOnlyList<IWorkflowBlockFactory>? extraBlocks = null, Func<IServiceProvider>? services = null,
        CompilationOptions? compilation = null, CancellationToken cancellation = default, IReadOnlyCollection<string>? durableSleeps = null,
        IReadOnlyList<MachineCompiledWorkflow>? callees = null, bool callsItself = false)
    {
        this.graph = graph;
        State = state;
        Clock = clock;
        RetryOnlyIdempotentBlocks = retryOnly;
        MaxOutputBytes = maxOutputBytes;
        signature ??= MachineFixtures.ChainSignature;
        Func<RegisteredWorkflowBlocks> blocks = () => LeafWorld.BlocksWith(
            [new RecordingBlock(state, idempotent, requiredIn, ScriptBlock.Id, "Script"), .. extraBlocks ?? []]);
        Blocks = blocks();
        var options = compilation ?? (helpers is null
            ? null
            : new CompilationOptions { HelperResolver = helpers }.WithHelperChecks(
                new Dictionary<HelperPath, NamespacePathCheckAnswer> { [new HelperPath(["k"])] = new(NamespacePathCheck.Yes, "String") }));
        MachineCompiledWorkflow root;
        if (callees is { Count: > 0 } || callsItself)
        {
            root = MachineCompiledWorkflow.CompileCalling(
                graph, new CatalogueBlockShapeSource(Blocks), signature, callees ?? [], options, null,
                Guid.Parse("11111111-1111-1111-1111-111111111111"), Guid.Parse("22222222-2222-2222-2222-222222222222"), callsItself);
            Compiled = new CompiledFixture(root.Program, root.Verdict, root.WorkflowId);
        }
        else
        {
            Compiled = MachineFixtures.Compile(graph, new CatalogueBlockShapeSource(Blocks), signature, compilation: options);
            root = new MachineCompiledWorkflow(Compiled.Program, Compiled.Verdict, Compiled.WorkflowId, signature) { Definition = graph, Compilation = options ?? new CompilationOptions() };
        }

        World = new MachineWorld(
            root, blocks, clock, Begin(),
            time => new WorkflowGraphExecutorOptions
            {
                TimeProvider = time,
                RetryOnlyIdempotentBlocks = retryOnly,
                MaxNodeOutputBytes = maxOutputBytes,
                ExpressionNamespaces = namespaces,
                DurableSleepBlockTypeIds = durableSleeps ?? [],
            },
            helpers is null ? null : () => helpers, services ?? NewServices, state, cancellation: cancellation);
        Options = World.Options;
        Process = World.BootForStart();
        Program = Process.Program;
        Runner = Process.Runner;
        Policy = Process.Policy;
    }

    public MachineWorld World { get; }

    public MachineCompiledWorkflow Root => World.Compiled;

    public MachineProcess Process { get; }

    public RecordingLedger State { get; }

    public FakeTimeProvider Clock { get; }

    public bool RetryOnlyIdempotentBlocks { get; }

    public long MaxOutputBytes { get; }

    public RegisteredWorkflowBlocks Blocks { get; }

    public WorkflowGraphExecutorOptions Options { get; }

    public Support.CompiledFixture Compiled { get; }

    public MachineProgram Program { get; }

    public MachineLinkedStart Linked => Process.Linked!;

    public MachineLeafRunner Runner { get; }

    public MachineBlockPolicy Policy { get; }

    public IReadOnlyList<string> Nodes => [.. graph.Nodes.Where(node => node.BlockTypeId == ScriptBlock.Id).Select(node => node.Id)];

    public static CoreWorld Chain(
        string[] nodes, Action<WorkflowNodeDefinition>? tune = null, RecordingLedger? state = null, bool idempotent = true, bool retryOnly = true,
        bool requiredIn = false, long maxOutputBytes = WorkflowGraphExecutorOptions.DefaultMaxNodeOutputBytes, FakeTimeProvider? clock = null,
        IHelperResolver? helpers = null, IReadOnlyList<WorkflowExpressionNamespace>? namespaces = null, CancellationToken cancellation = default)
    {
        var definitions = nodes.Select(id => Node(id, ScriptBlock.Id)).ToList();
        foreach (var definition in definitions)
            tune?.Invoke(definition);
        var all = new List<WorkflowNodeDefinition> { StartNode() };
        all.AddRange(definitions);
        all.Add(Node("out", WorkflowGraphHelpers.WorkflowOutputBlockTypeId));
        var edges = new List<WorkflowConnectionDefinition> { Edge("e0", "start", nodes[0], ("Name", "In")) };
        for (var index = 1; index < nodes.Length; index++)
            edges.Add(Edge($"e{index}", nodes[index - 1], nodes[index], ("Out", "In")));
        edges.Add(Edge("eo", nodes[^1], "out", ("Out", "Result")));
        return new CoreWorld(Graph(all, edges), state ?? new RecordingLedger(), clock ?? new FakeTimeProvider(Start), idempotent, retryOnly, requiredIn, maxOutputBytes, helpers, namespaces ?? [],
            cancellation: cancellation);
    }

    public static CoreWorld Custom(
        WorkflowDefinition graph, CanvasSignature signature, RecordingLedger? state = null, IReadOnlyList<IWorkflowBlockFactory>? extraBlocks = null,
        Func<IServiceProvider>? services = null, CompilationOptions? compilation = null, IReadOnlyList<WorkflowExpressionNamespace>? namespaces = null,
        CancellationToken cancellation = default, IReadOnlyCollection<string>? durableSleeps = null, FakeTimeProvider? clock = null,
        long maxOutputBytes = WorkflowGraphExecutorOptions.DefaultMaxNodeOutputBytes, IReadOnlyList<MachineCompiledWorkflow>? callees = null, bool callsItself = false,
        IHelperResolver? helpers = null) =>
        new(graph, state ?? new RecordingLedger(), clock ?? new FakeTimeProvider(Start), true, true, false, maxOutputBytes, helpers, namespaces ?? [],
            signature, extraBlocks, services, compilation, cancellation, durableSleeps, callees, callsItself);

    public MachineRunStart BeginWith(
        IReadOnlyDictionary<string, object?> parameters, Guid? triggerId = null, TriggerEnvelope? envelope = null, int? timeoutSeconds = null,
        WorkflowRetryPolicy? retry = null, IReadOnlyList<Guid>? startChain = null) =>
        new(ExecutionId, UserId, parameters, triggerId, envelope, startChain ?? [], timeoutSeconds, retry);

    public static CoreWorld FanInOfSkips()
    {
        var nodes = new[] { "a", "b", "c", "d" }.Select(id => Node(id, ScriptBlock.Id)).ToList();
        foreach (var node in nodes.Where(node => node.Id is "a" or "b"))
            node.ErrorPolicy = new NodeErrorConfig(NodeErrorPolicy.Skip);
        var graph = Graph(
            [StartNode(), .. nodes, Node("out", WorkflowGraphHelpers.WorkflowOutputBlockTypeId)],
            [
                Edge("e0", "start", "a", ("Name", "In")), Edge("e1", "start", "b", ("Name", "In")),
                Edge("e2", "a", "c", ("Out", "In")), Edge("e3", "b", "c", ("Out", "Other")), Edge("e4", "start", "d", ("Name", "In")),
                Edge("eo", "d", "out", ("Out", "Result")),
            ]);
        return new CoreWorld(graph, new RecordingLedger(), new FakeTimeProvider(Start), true, true, false, 1 << 20, null, []);
    }

    public MachineRunStart Begin(
        string name = "n", int? timeoutSeconds = null, WorkflowRetryPolicy? retry = null, IReadOnlyList<Guid>? startChain = null) =>
        new(ExecutionId, UserId, new Dictionary<string, object?> { ["Name"] = name }, null, null, startChain ?? [], timeoutSeconds, retry);

    public static void Configure(WorkflowNodeDefinition node, params (string Key, object Value)[] config)
    {
        foreach (var (key, value) in config)
            node.Config![key] = JsonSerializer.SerializeToElement(value);
    }

    public IServiceProvider NewServices() => new ServiceCollection().BuildServiceProvider();
}
