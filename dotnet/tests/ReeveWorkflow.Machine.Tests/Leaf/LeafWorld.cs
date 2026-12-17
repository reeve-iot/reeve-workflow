using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Blocks;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting.Defaults;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Tests.Support;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;
using static ReeveWorkflow.Machine.Tests.Support.MachineFixtures;

namespace ReeveWorkflow.Machine.Tests.Leaf;

internal sealed class LeafWorld
{
    public static readonly Guid ExecutionId = Guid.Parse("33333333-3333-3333-3333-333333333333");

    public static readonly Guid UserId = Guid.Parse("44444444-4444-4444-4444-444444444444");

    public static readonly DateTimeOffset Now = new(2026, 12, 17, 10, 30, 0, TimeSpan.Zero);

    public const string Node = "n";

    public static readonly CanvasSignature Parameters = Signature(inputs: [("Name", PortValueType.String, false)]);

    private LeafWorld(RegisteredWorkflowBlocks blocks, CompiledFixture compiled)
    {
        Blocks = blocks;
        Compiled = compiled;
        Program = compiled.Lower();
    }

    public RegisteredWorkflowBlocks Blocks { get; }

    public CompiledFixture Compiled { get; }

    public MachineProgram Program { get; }

    public static RegisteredWorkflowBlocks BlocksWith(params IWorkflowBlockFactory[] extra)
    {
        var services = new ServiceCollection();
        services.AddStandardWorkflowBlocks();
        var standard = services.BuildServiceProvider().GetServices<IWorkflowBlockFactory>()
            .Where(factory => extra.All(other => !string.Equals(other.BlockTypeId, factory.BlockTypeId, StringComparison.OrdinalIgnoreCase)));
        return new RegisteredWorkflowBlocks(standard.Concat(extra));
    }

    public static IReadOnlyList<IWorkflowBlockFactory> StandardFactories()
    {
        var services = new ServiceCollection();
        services.AddStandardWorkflowBlocks();
        return [.. services.BuildServiceProvider().GetServices<IWorkflowBlockFactory>()];
    }

    public static LeafWorld Of(
        string blockTypeId, Dictionary<string, object?>? config = null, (string From, string To)[]? wires = null,
        RegisteredWorkflowBlocks? blocks = null, CompilationOptions? compilation = null)
    {
        blocks ??= BlocksWith(new SourceBlock());
        var graph = Graph(
            [StartNode(), Node("src", SourceBlock.Id), Node(Node, blockTypeId, config), ],
            [Edge("e0", "start", "src"), Edge("e1", "src", Node, wires ?? [])]);
        var compiled = Compile(graph, new CatalogueBlockShapeSource(blocks), Parameters, compilation: compilation);
        return new LeafWorld(blocks, compiled);
    }

    public MachineNodePath Leaf(string id) => MachineNodePath.Of(id);

    public RunImage ImageBefore(
        string leaf, IReadOnlyDictionary<string, object?> sourceOutputs, IReadOnlyDictionary<string, object?>? parameters = null,
        RunImageTrigger? trigger = null)
    {
        var ip = Program.IndexOf(leaf);
        var live = Program.Instructions.Take(ip).OfType<MachineLeaf>().SelectMany(instruction =>
            RunImageValues.Canonicalize(Program, instruction.Node, sourceOutputs).Json
                .Select(entry => RunImageLiveValue.Of(instruction.Node, entry.Key, entry.Value))).ToArray();
        return RunImageFixtures.ImageOf(Program, ip, live) with
        {
            ExecutionId = ExecutionId,
            UserId = UserId,
            WorkflowId = Compiled.WorkflowId,
            Parameters = RunImageValues.CanonicalizeParameters(Program, parameters ?? new Dictionary<string, object?>()).Json,
            Trigger = trigger,
        };
    }

    public static IReadOnlyDictionary<string, object?> SourceOutputs(MachineProgram program)
    {
        var types = ((MachineLeaf)program.Instructions.Single(i => i is MachineLeaf leaf && leaf.Node.NodeId == "src")).Compiled.OutputTypes;
        return new Dictionary<string, object?>
        {
            ["Items"] = types["Items"].CreateList([1L, 3L, 2L, 5L, 4L]),
            ["Whole"] = 7L,
            ["Num"] = 2.5,
            ["Flag"] = true,
            ["Text"] = "42",
            ["BoolText"] = "true",
            ["Doc"] = """{"a":[1,2]}""",
        };
    }

    public static MachineLeafHost Host(
        RegisteredWorkflowBlocks blocks, TimeProvider clock, IReadOnlyList<WorkflowExpressionNamespace>? namespaces = null,
        IWorkflowBlockSandbox? sandbox = null, ILogger? logger = null) =>
        new(blocks, logger ?? NullLogger.Instance,
            new WorkflowGraphExecutorOptions { TimeProvider = clock, ExpressionNamespaces = namespaces ?? [] }, sandbox);

    public async Task<Dictionary<string, IReadOnlyDictionary<string, object?>>> RunOnOneXAsync(
        IServiceProvider services, TimeProvider clock, IReadOnlyDictionary<string, object?>? parameters = null,
        IReadOnlyList<WorkflowExpressionNamespace>? namespaces = null, Guid? triggerId = null, TriggerEnvelope? envelope = null)
    {
        parameters ??= new Dictionary<string, object?>();
        var executor = new WorkflowGraphExecutor(Blocks, NullLoggerFactory.Instance, NullWorkflowMetrics.Instance,
            NullWorkflowNodeObserver.Instance, NullHelperResolver.Instance,
            new WorkflowGraphExecutorOptions { TimeProvider = clock, ExpressionNamespaces = namespaces ?? [] });
        return await executor.ExecuteGraphAsync(
            new Dictionary<string, IReadOnlyDictionary<string, object?>> { ["start"] = parameters },
            Compiled.WorkflowId, ExecutionId, UserId, services, [], [], WorkflowTraceMode.Full,
            debugMode: false, iterationIndex: null, callStackJson: null, depth: 0, visitedNodeIds: [], isInsideTryCatch: false,
            inputParametersForRun: parameters, triggerIdForRun: triggerId, triggerEnvelopeForRun: envelope,
            cancellationToken: CancellationToken.None, compiled: CompiledWalk.Root(Compiled.Program), parameterSignature: Parameters);
    }

    public async Task<Dictionary<string, IReadOnlyDictionary<string, object?>>> RunOnTheMachineAsync(
        IServiceProvider services, MachineLeafHost host, IReadOnlyDictionary<string, object?>? parameters = null,
        RunImageTrigger? trigger = null, Action<string>? beforeLeaf = null)
    {
        var image = RunImageFixtures.ImageOf(Program, 0) with
        {
            ExecutionId = ExecutionId,
            UserId = UserId,
            WorkflowId = Compiled.WorkflowId,
            Parameters = RunImageValues.CanonicalizeParameters(Program, parameters ?? new Dictionary<string, object?>()).Json,
            Trigger = trigger,
        };
        var results = new Dictionary<string, IReadOnlyDictionary<string, object?>>();
        foreach (var leaf in Program.Instructions.OfType<MachineLeaf>())
        {
            image = image with { Ip = Program.IndexOf(leaf.Node.NodeId) };
            beforeLeaf?.Invoke(leaf.Node.NodeId);
            var outputs = await RunLeafAsync(image, leaf, host, services);
            var canonical = RunImageValues.Canonicalize(Program, leaf.Node, outputs);
            image = image with
            {
                LiveValues = [.. image.LiveValues, .. canonical.Json.Select(entry => RunImageLiveValue.Of(leaf.Node, entry.Key, entry.Value))],
            };
            results[leaf.Node.NodeId] = canonical.Values;
        }

        return results;
    }

    public async Task<IReadOnlyDictionary<string, object?>> RunLeafAsync(
        RunImage image, MachineLeaf leaf, MachineLeafHost host, IServiceProvider services)
    {
        var node = leaf.Compiled;
        var factory = host.Blocks.Find(node.Shape.BlockTypeId)!;
        var previous = MachineLeafContext.PreviousOutputs(Program, image, leaf.Node);
        var wired = new HashSet<string>(StringComparer.Ordinal);
        var bound = WorkflowGraphExecutor.ResolveInputs(node, previous, wired);
        WorkflowGraphExecutor.MergeCompiledConfigIntoInputs(bound, node);
        var rawInputs = WorkflowExecutionHelpers.ExpressionInputNames(factory);
        var expressions = await MachineLeafContext.ExpressionsAsync(Program, image, host, services, CancellationToken.None);
        var helperValues = new Dictionary<HelperPath, object?>();
        if (WorkflowExecutionHelpers.HasExpressionInputs(bound, rawInputs))
            WorkflowGraphExecutor.EvaluateExpressionInputs(bound, node, expressions.Scope(helperValues, previous), rawInputs);

        var context = await MachineLeafContext.BuildAsync(
            Program, image, leaf.Node, host, services, helperValues, bound, wired, CancellationToken.None);
        var outputs = await factory.Create().ExecuteAsync(bound, context, CancellationToken.None);
        return ValueGate.Outputs(node, outputs);
    }

    public static string Canonical(MachineProgram program, string node, IReadOnlyDictionary<string, object?> outputs) =>
        JsonSerializer.Serialize(new SortedDictionary<string, JsonElement>(
            RunImageValues.Canonicalize(program, MachineNodePath.Of(node), outputs).Json.ToDictionary(entry => entry.Key, entry => entry.Value),
            StringComparer.Ordinal));

    public static IServiceProvider Services(Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }

    public static FakeTimeProvider Clock() => new(Now);
}
