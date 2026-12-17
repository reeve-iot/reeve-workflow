using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting.Defaults;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Tests.Leaf;
using ReeveWorkflow.Machine.Tests.Support;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;

namespace ReeveWorkflow.Machine.Tests.Core;

internal sealed record ScriptCall(string NodeId, int Number, IReadOnlyDictionary<string, object?> Inputs, CancellationToken Token);

internal sealed class ScriptState
{
    private readonly Dictionary<string, SemaphoreSlim> entered = [];

    public Dictionary<string, Func<ScriptCall, Task<IReadOnlyDictionary<string, object?>>>> Behaviours { get; } = [];

    public List<string> Calls { get; } = [];

    public Dictionary<string, IReadOnlyDictionary<string, object?>> LastInputs { get; } = [];

    public HashSet<string> Hangs { get; } = [];

    public int CallsOf(string node) => Calls.Count(call => call == node);

    public SemaphoreSlim Entered(string node)
    {
        lock (entered)
        {
            if (!entered.TryGetValue(node, out var signal))
                entered[node] = signal = new SemaphoreSlim(0);
            return signal;
        }
    }

    public void Hang(string node)
    {
        Hangs.Add(node);
        Behaviours[node] = async call =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, call.Token);
            return new Dictionary<string, object?>();
        };
    }

    public void Throw(string node, Func<int, Exception?> exception) =>
        Behaviours[node] = call => exception(call.Number) is { } thrown
            ? throw thrown
            : Task.FromResult<IReadOnlyDictionary<string, object?>>(ScriptBlock.Default(call));
}

internal sealed class ScriptBlock(ScriptState state, bool idempotent, bool requiredIn = false) : IWorkflowBlockFactory, IWorkflowBlockPlugin
{
    public const string Id = "script";

    public string BlockTypeId => Id;
    public string DisplayName => "Script";
    public string Description => "";
    public string Category => "test";
    public bool IsIdempotent => idempotent;

    public IReadOnlyCollection<BlockPortDefinition> Inputs => [new("In", "In", PortValueType.String, requiredIn), new("Other", "Other", PortValueType.String, false),
         new("Key", "Key", PortValueType.MapOf(PortValueType.String), false) { SecretValues = true }];

    public IReadOnlyCollection<BlockPortDefinition> Outputs =>
        [new("Out", "Out", PortValueType.String, false), new("Extra", "Extra", PortValueType.String, false)];

    public IWorkflowBlockPlugin Create() => this;

    public static IReadOnlyDictionary<string, object?> Default(ScriptCall call) => new Dictionary<string, object?>
    {
        ["Out"] = $"{call.NodeId}({call.Inputs.GetValueOrDefault("In")})",
        ["Extra"] = "x",
    };

    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        var node = context.NodeId!;
        int number;
        lock (state)
        {
            state.Calls.Add(node);
            number = state.CallsOf(node);
            state.LastInputs[node] = inputs;
        }

        var call = new ScriptCall(node, number, inputs, cancellationToken);
        state.Entered(node).Release();
        return state.Behaviours.TryGetValue(node, out var behaviour) ? await behaviour(call) : Default(call);
    }
}

internal sealed class CoreWorld
{
    public static readonly Guid ExecutionId = Guid.Parse("33333333-3333-3333-3333-333333333333");

    public static readonly Guid UserId = Guid.Parse("44444444-4444-4444-4444-444444444444");

    public static readonly DateTimeOffset Start = new(2026, 12, 17, 10, 30, 0, TimeSpan.Zero);

    private readonly WorkflowDefinition graph;
    private readonly bool idempotent;
    private readonly bool requiredIn;
    private readonly IHelperResolver? helpers;
    private readonly IReadOnlyList<WorkflowExpressionNamespace> namespaces;

    private CoreWorld(
        WorkflowDefinition graph, ScriptState state, FakeTimeProvider clock, bool idempotent, bool retryOnly, bool requiredIn,
        long maxOutputBytes, IHelperResolver? helpers, IReadOnlyList<WorkflowExpressionNamespace> namespaces)
    {
        this.graph = graph;
        this.helpers = helpers;
        this.namespaces = namespaces;
        State = state;
        Clock = clock;
        this.idempotent = idempotent;
        this.requiredIn = requiredIn;
        RetryOnlyIdempotentBlocks = retryOnly;
        MaxOutputBytes = maxOutputBytes;
        Blocks = LeafWorld.BlocksWith(new ScriptBlock(state, idempotent, requiredIn));
        Options = new WorkflowGraphExecutorOptions
        {
            TimeProvider = clock,
            RetryOnlyIdempotentBlocks = retryOnly,
            MaxNodeOutputBytes = maxOutputBytes,
            ExpressionNamespaces = namespaces,
        };
        Compiled = MachineFixtures.Compile(
            graph, new CatalogueBlockShapeSource(Blocks), MachineFixtures.ChainSignature,
            compilation: helpers is null
                ? null
                : new CompilationOptions { HelperResolver = helpers }.WithHelperChecks(
                    new Dictionary<HelperPath, NamespacePathCheckAnswer> { [new HelperPath(["k"])] = new(NamespacePathCheck.Yes, "String") }));
        Program = Compiled.Lower();
        Runner = new MachineLeafRunner(Blocks, NullLoggerFactory.Instance, helpers ?? NullHelperResolver.Instance, Options);
        Policy = Runner.PolicyFor(Program);
    }

    public ScriptState State { get; }

    public FakeTimeProvider Clock { get; }

    public bool RetryOnlyIdempotentBlocks { get; }

    public long MaxOutputBytes { get; }

    public RegisteredWorkflowBlocks Blocks { get; }

    public WorkflowGraphExecutorOptions Options { get; }

    public Support.CompiledFixture Compiled { get; }

    public MachineProgram Program { get; }

    public MachineLeafRunner Runner { get; }

    public MachineBlockPolicy Policy { get; }

    public IReadOnlyList<string> Nodes => [.. graph.Nodes.Where(node => node.BlockTypeId == ScriptBlock.Id).Select(node => node.Id)];

    public static CoreWorld Chain(
        string[] nodes, Action<WorkflowNodeDefinition>? tune = null, ScriptState? state = null, bool idempotent = true, bool retryOnly = true,
        bool requiredIn = false, long maxOutputBytes = WorkflowGraphExecutorOptions.DefaultMaxNodeOutputBytes, FakeTimeProvider? clock = null,
        IHelperResolver? helpers = null, IReadOnlyList<WorkflowExpressionNamespace>? namespaces = null)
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
        return new CoreWorld(Graph(all, edges), state ?? new ScriptState(), clock ?? new FakeTimeProvider(Start), idempotent, retryOnly, requiredIn, maxOutputBytes, helpers, namespaces ?? []);
    }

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
        return new CoreWorld(graph, new ScriptState(), new FakeTimeProvider(Start), true, true, false, 1 << 20, null, []);
    }

    public CoreWorld Fresh() => new(graph, State, Clock, idempotent, RetryOnlyIdempotentBlocks, requiredIn, MaxOutputBytes, helpers, namespaces);

    public MachineRunStart Begin(
        string name = "n", int? timeoutSeconds = null, WorkflowRetryPolicy? retry = null) =>
        new(ExecutionId, UserId, new Dictionary<string, object?> { ["Name"] = name }, null, null, timeoutSeconds, retry);

    public static void Configure(WorkflowNodeDefinition node, params (string Key, object Value)[] config)
    {
        foreach (var (key, value) in config)
            node.Config![key] = JsonSerializer.SerializeToElement(value);
    }

    public IServiceProvider NewServices() => new ServiceCollection().BuildServiceProvider();
}
