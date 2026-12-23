using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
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
        IWorkflowBlockSandbox? sandbox = null) =>
        new(blocks, NullLogger.Instance,
            new WorkflowGraphExecutorOptions { TimeProvider = clock, ExpressionNamespaces = namespaces ?? [] }, sandbox, NullHelperResolver.Instance);

    public static MachineLeafRunner Runner(
        RegisteredWorkflowBlocks blocks, TimeProvider clock, IReadOnlyList<WorkflowExpressionNamespace>? namespaces = null,
        IWorkflowBlockSandbox? sandbox = null) =>
        new(blocks, NullLoggerFactory.Instance, NullHelperResolver.Instance,
            new WorkflowGraphExecutorOptions { TimeProvider = clock, ExpressionNamespaces = namespaces ?? [] }, TimeSpan.FromSeconds(1), sandbox);

    public async Task<Dictionary<string, IReadOnlyDictionary<string, JsonElement>>> RunOnTheMachineAsync(
        IServiceProvider services, MachineLeafRunner runner, IReadOnlyDictionary<string, object?>? parameters = null,
        RunImageTrigger? trigger = null)
    {
        var image = RunImageFixtures.ImageOf(Program, 0) with
        {
            ExecutionId = ExecutionId,
            UserId = UserId,
            WorkflowId = Compiled.WorkflowId,
            Parameters = RunImageValues.CanonicalizeParameters(Program, parameters ?? new Dictionary<string, object?>()).Json,
            Trigger = trigger,
        };
        var results = new Dictionary<string, IReadOnlyDictionary<string, JsonElement>>();
        foreach (var leaf in Program.Instructions.OfType<MachineLeaf>())
        {
            image = image with { Ip = Program.IndexOf(leaf.Node.NodeId) };
            var answer = await RunLeafAsync(image, leaf, runner, services);
            var outputs = answer as LeafCompleted
                ?? throw new InvalidOperationException($"Node '{leaf.Node}' did not complete: {((LeafFailed)answer).Error.Message}");
            image = image with
            {
                LiveValues = [.. image.LiveValues, .. outputs.Outputs.Select(entry => RunImageLiveValue.Of(leaf.Node, entry.Key, entry.Value))],
            };
            results[leaf.Node.NodeId] = outputs.Outputs;
        }

        return results;
    }

    public Task<MachineInput> RunLeafAsync(RunImage image, MachineLeaf leaf, MachineLeafRunner runner, IServiceProvider services) =>
        runner.RunAsync(Program, image, new InvokeLeaf(leaf.Node, leaf.BlockTypeId, Timeout.InfiniteTimeSpan, 0, false), services,
            CancellationToken.None);

    public static string Canonical(IReadOnlyDictionary<string, JsonElement> outputs) =>
        JsonSerializer.Serialize(new SortedDictionary<string, JsonElement>(
            outputs.ToDictionary(entry => entry.Key, entry => entry.Value), StringComparer.Ordinal));

    public static IServiceProvider Services(Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }

    public static FakeTimeProvider Clock() => new(Now);
}
