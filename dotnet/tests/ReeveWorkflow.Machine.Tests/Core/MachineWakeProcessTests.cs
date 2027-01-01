using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineWakeProcessTests
{
    private static readonly HelperPath Path = new(["k"]);

    private sealed record ProcessTag(int Number);

    private sealed record Seen(string Node, int ServicesOfProcess, string Helper, bool Sandboxed);

    private sealed class ProcessHelpers(int process) : IHelperResolver
    {
        public ValueTask<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>> CheckAsync(
            IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>>(
                paths.ToDictionary(path => path, _ => new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "String")));

        public ValueTask<IReadOnlyDictionary<HelperPath, object?>> ReadAsync(IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyDictionary<HelperPath, object?>>(paths.ToDictionary(path => path, _ => (object?)$"helpers of process {process}"));
    }

    private sealed class Probe(List<Seen> seen) : IWorkflowBlockFactory, IWorkflowBlockPlugin
    {
        public string BlockTypeId => "probe";
        public string DisplayName => "Probe";
        public string Description => "";
        public string Category => "test";
        public bool IsIdempotent => true;
        public bool CanSuspend => false;

        public IReadOnlyCollection<BlockPortDefinition> Inputs =>
            [new("In", "In", PortValueType.String, false), new("Helper", "Helper", PortValueType.OfDeclaration("Expression<String>"), false)];

        public IReadOnlyCollection<BlockPortDefinition> Outputs => [new("Out", "Out", PortValueType.String, false)];

        public IWorkflowBlockPlugin Create() => this;

        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
        {
            var helper = (string)context.Expressions.Evaluate("Helper", new Dictionary<string, object?>())!;
            seen.Add(new Seen(context.NodeId!, context.Services.GetRequiredService<ProcessTag>().Number, helper, context.HostServices is not null));
            return Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?> { ["Out"] = context.NodeId });
        }
    }

    private sealed class MarkingSandbox : IWorkflowBlockSandbox
    {
        public Task<WorkflowBlockSandbox?> SandboxAsync(IWorkflowBlockFactory factory, IServiceProvider services, CancellationToken cancellationToken) =>
            Task.FromResult<WorkflowBlockSandbox?>(new WorkflowBlockSandbox(new NoHostServices(), services, inner => new Marked(inner)));

        private sealed class NoHostServices : IWorkflowHostServices
        {
            public IReadOnlyCollection<string> GrantedPermissions => [];

            public T? TryGet<T>() where T : class => null;
        }

        private sealed class Marked(IWorkflowBlockExpressions inner) : IWorkflowBlockExpressions
        {
            public object? Evaluate(string input, IReadOnlyDictionary<string, object?> variables) => inner.Evaluate(input, variables) + ", sandboxed";

            public WorkflowExpressionReads ReadsOf(string input) => inner.ReadsOf(input);
        }
    }

    private static MachineWorld World(List<Seen> seen)
    {
        var clock = new FakeTimeProvider(CoreWorld.Start);
        var state = new RecordingLedger();
        var plan = new WaitPlan().Trigger("w", ["k"]);
        var nodes = new[] { Node("a", "probe"), Node("w", WaitBlock.DefaultTypeId), Node("b", "probe") };
        CoreWorld.Configure(nodes[0], ("Helper", "expr:${helper.k}"));
        CoreWorld.Configure(nodes[2], ("Helper", "expr:${helper.k}"));
        var graph = Graph(
            [StartNode(), .. nodes, Node("out", WorkflowGraphHelpers.WorkflowOutputBlockTypeId)],
            [Edge("e0", "start", "a", ("Name", "In")), Edge("e1", "a", "w", ("Out", "In")), Edge("e2", "w", "b", ("Out", "In")), Edge("o", "b", "out", ("Out", "Result"))]);
        var compilation = new CompilationOptions { HelperResolver = new ProcessHelpers(0) }.WithHelperChecks(
            new Dictionary<HelperPath, NamespacePathCheckAnswer> { [Path] = new(NamespacePathCheck.Yes, "String") });
        var core = CoreWorld.Custom(
            graph, Support.MachineFixtures.ChainSignature, state, [new Probe(seen), new WaitBlock(state, plan)], compilation: compilation, clock: clock);
        var source = core.World;
        var helperProcesses = 0;
        var serviceProcesses = 0;
        return new MachineWorld(
                source.Compiled, () => source.NewBlocks(), clock, core.Begin(), time => source.OptionsFor(time, "options"),
                () => new ProcessHelpers(++helperProcesses),
                () => new ServiceCollection().AddSingleton(new ProcessTag(++serviceProcesses)).BuildServiceProvider(),
                state, new MarkingSandbox())
            .WithDeliveries([new MachineDelivery(CoreWorld.Start.AddHours(1), "k")]);
    }

    [Fact]
    public async Task A_leaf_after_a_wake_gets_the_services_helpers_and_sandbox_of_the_process_that_read_the_image_back()
    {
        var seen = new List<Seen>();

        var driven = await new MachineReferenceDriver(World(seen), new MachineDriverOptions { RebootEveryStep = true }).RunAsync();

        driven.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        driven.Events.OfType<NodeWoke>().Should().ContainSingle().Which.Node.NodeId.Should().Be("w");
        seen.Select(entry => entry.Node).Should().Equal("a", "b");
        seen.Should().OnlyContain(entry => entry.Sandboxed);
        seen.Should().OnlyContain(entry => entry.Helper == $"helpers of process {entry.ServicesOfProcess}, sandboxed");
        seen[1].ServicesOfProcess.Should().BeGreaterThan(seen[0].ServicesOfProcess);
    }
}
