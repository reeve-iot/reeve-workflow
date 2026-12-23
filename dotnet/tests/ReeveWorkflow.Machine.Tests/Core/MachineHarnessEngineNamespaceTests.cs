using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using ReeveWorkflow.Machine.Tests.Leaf;
using ReeveWorkflow.Machine.Tests.Support;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineHarnessEngineNamespaceTests
{
    private static readonly DateTimeOffset T = CoreWorld.Start;

    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(60);

    private sealed class Typed(string typeName) : IExpressionNamespaceStaticCheck
    {
        public string Namespace => "ctx";

        public NamespacePathCheckAnswer CheckWithKeyType(IReadOnlyList<string> segments) => new(NamespacePathCheck.Yes, typeName);
    }

    private sealed class Answer(object? value) : IExpressionNamespaceResolver
    {
        public string Namespace => "ctx";

        public ResolveResult Resolve(string[] segments) => ResolveResult.Resolved(value);
    }

    private sealed class Holder(FakeTimeProvider clock)
    {
        public string Value => clock.GetUtcNow() >= T + TimeSpan.FromSeconds(12) ? "yes" : "no";
    }

    private sealed class HelperTrueFrom(FakeTimeProvider clock, TimeSpan after) : IHelperResolver
    {
        public ValueTask<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>> CheckAsync(
            IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>>(
                paths.ToDictionary(path => path, _ => new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "String")));

        public ValueTask<IReadOnlyDictionary<HelperPath, object?>> ReadAsync(IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyDictionary<HelperPath, object?>>(
                paths.ToDictionary(path => path, _ => (object?)(clock.GetUtcNow() >= T + after ? "hv" : "no")));
    }

    private static WorkflowDefinition WaitGraph(string condition)
    {
        var wait = Node("w", WaitBlock.DefaultTypeId);
        CoreWorld.Configure(wait, (WaitBlock.ConditionPort.Name, condition));
        return Graph(
            [StartNode(), Node("a", ScriptBlock.Id), wait, Node("b", ScriptBlock.Id), Node("out", WorkflowGraphHelpers.WorkflowOutputBlockTypeId)],
            [
                Edge("e0", "start", "a", ("Name", "In")), Edge("e1", "a", "w", ("Out", "In")), Edge("e2", "w", "b", ("Out", "In")),
                Edge("eo", "b", "out", ("Out", "Result")),
            ]);
    }

    private static Func<RecordingCall, IReadOnlyDictionary<string, object?>> RecordsTime(FakeTimeProvider clock, List<DateTimeOffset> seen) => _ =>
    {
        seen.Add(clock.GetUtcNow());
        return new Dictionary<string, object?> { ["Out"] = "o", ["Extra"] = "x" };
    };

    private static MachineScenario Scenario(string name, Func<MachineWorld> create) => new(name, create);

    private static MachineWorld Started(CoreWorld world) => world.World.WithStart(world.Begin() with { UserId = world.Root.OwnerId });

    private static MachineWorld NamespaceWorld(
        FakeTimeProvider clock, WorkflowExpressionNamespace space, string condition, List<DateTimeOffset> seen, Func<IServiceProvider>? services = null)
    {
        var state = new RecordingLedger();
        state.Output("b", RecordsTime(clock, seen));
        var plan = new WaitPlan().Recheck("w", Interval, null, WaitTimeout);
        var world = CoreWorld.Custom(
            WaitGraph(condition), MachineFixtures.ChainSignature, state, [new WaitBlock(state, plan, clock)], services,
            new CompilationOptions { NamespaceRegistrations = [space] }, [space], clock: clock);
        return Started(world);
    }

    internal static MachineScenario RecheckOnAWorldNamespace(List<DateTimeOffset> seen)
    {
        return Scenario("a recheck on a world namespace", () =>
        {
            var clock = new FakeTimeProvider(T);
            var space = new WorkflowExpressionNamespace(
                "ctx", 1, new Typed("Boolean"),
                (_, _) => Task.FromResult<IExpressionNamespaceResolver>(new Answer(clock.GetUtcNow() >= T + TimeSpan.FromSeconds(12))));
            return NamespaceWorld(clock, space, "expr:${ctx.on}", seen);
        });
    }

    [Fact]
    public async Task A_namespace_of_the_world_is_read_by_the_1x_waker_of_the_engine_path()
    {
        var seen = new List<DateTimeOffset>();
        var scenario = RecheckOnAWorldNamespace(seen);

        var report = await MachineHarness.DifferentialAsync(scenario);

        report.OneXParks.Should().Be(1);
        seen.Should().HaveCount(2).And.AllSatisfy(at => at.Should().Be(T + TimeSpan.FromSeconds(15)));
    }

    internal static MachineScenario RecheckOnAHelper(List<DateTimeOffset> seen)
    {
        var graph = WaitGraph("expr:${helper.k} == \"hv\"");
        return Scenario("a recheck on a helper", () =>
        {
            var clock = new FakeTimeProvider(T);
            var state = new RecordingLedger();
            state.Output("b", RecordsTime(clock, seen));
            var plan = new WaitPlan().Recheck("w", Interval, null, WaitTimeout);
            Func<IWorkflowBlocks> blocks = () => LeafWorld.BlocksWith(new RecordingBlock(state, true, false, ScriptBlock.Id, "Script"), new WaitBlock(state, plan, clock));
            var helpers = new HelperTrueFrom(clock, TimeSpan.FromSeconds(12));
            var compiled = MachineCompiledWorkflow.CompileAsync(
                graph, new CatalogueBlockShapeSource(blocks()), MachineFixtures.ChainSignature, new CompilationOptions { HelperResolver = helpers }).GetAwaiter().GetResult();
            var start = new MachineRunStart(
                CoreWorld.ExecutionId, compiled.OwnerId, new Dictionary<string, object?> { ["Name"] = "n" }, null, null, [], null, null);
            return new MachineWorld(
                compiled, blocks, clock, start, time => new WorkflowGraphExecutorOptions { TimeProvider = time }, () => new HelperTrueFrom(clock, TimeSpan.FromSeconds(12)),
                null, state);
        });
    }

    [Fact]
    public async Task A_graph_that_reads_a_helper_compiles_through_the_public_api_and_agrees_on_the_engine_path()
    {
        var seen = new List<DateTimeOffset>();
        var scenario = RecheckOnAHelper(seen);

        var report = await MachineHarness.DifferentialAsync(scenario);

        report.OneXParks.Should().Be(1);
        seen.Should().HaveCount(2).And.AllSatisfy(at => at.Should().Be(T + TimeSpan.FromSeconds(15)));
    }

    [Fact]
    public async Task The_synchronous_compile_of_a_graph_that_reads_a_helper_still_refuses_it()
    {
        var clock = new FakeTimeProvider(T);
        var state = new RecordingLedger();
        var blocks = LeafWorld.BlocksWith(new RecordingBlock(state, true, false, ScriptBlock.Id, "Script"), new WaitBlock(state, new WaitPlan(), clock));
        var options = new CompilationOptions { HelperResolver = new HelperTrueFrom(clock, TimeSpan.Zero) };
        var graph = WaitGraph("expr:${helper.k} == \"hv\"");

        var refused = () => MachineCompiledWorkflow.Compile(graph, new CatalogueBlockShapeSource(blocks), MachineFixtures.ChainSignature, options);
        var compiled = await MachineCompiledWorkflow.CompileAsync(graph, new CatalogueBlockShapeSource(blocks), MachineFixtures.ChainSignature, options);

        refused.Should().Throw<InvalidOperationException>().WithMessage("*checked asynchronously*");
        compiled.Compilation.Should().BeSameAs(options);
    }

    internal static MachineScenario RecheckOnAService(List<DateTimeOffset> seen)
    {
        return Scenario("a recheck on a service of the world", () =>
        {
            var clock = new FakeTimeProvider(T);
            var space = new WorkflowExpressionNamespace(
                "ctx", 1, new Typed("String"),
                (scope, _) => Task.FromResult<IExpressionNamespaceResolver>(new Answer(scope.Services.GetRequiredService<Holder>().Value)));
            return NamespaceWorld(
                clock, space, "expr:${ctx.v} == \"yes\"", seen, () => new ServiceCollection().AddSingleton(new Holder(clock)).BuildServiceProvider());
        });
    }

    [Fact]
    public async Task The_scope_the_1x_waker_opens_holds_the_services_of_the_world()
    {
        var seen = new List<DateTimeOffset>();
        var scenario = RecheckOnAService(seen);

        var report = await MachineHarness.DifferentialAsync(scenario);

        report.OneXParks.Should().Be(1);
        seen.Should().HaveCount(2).And.AllSatisfy(at => at.Should().Be(T + TimeSpan.FromSeconds(15)));
    }

    private sealed class AnswersWith(string typeName) : IHelperResolver
    {
        public ValueTask<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>> CheckAsync(
            IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>>(
                paths.ToDictionary(path => path, _ => new NamespacePathCheckAnswer(NamespacePathCheck.Yes, typeName)));

        public ValueTask<IReadOnlyDictionary<HelperPath, object?>> ReadAsync(IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyDictionary<HelperPath, object?>>(paths.ToDictionary(path => path, _ => (object?)"hv"));
    }

    [Fact]
    public async Task Resolvers_that_answer_a_helper_path_differently_pin_the_workflow_to_different_dependency_hashes()
    {
        var clock = new FakeTimeProvider(T);
        var state = new RecordingLedger();
        var blocks = LeafWorld.BlocksWith(new RecordingBlock(state, true, false, ScriptBlock.Id, "Script"), new WaitBlock(state, new WaitPlan(), clock));
        var graph = WaitGraph("expr:${helper.k} == ${helper.k}");

        var asText = await MachineCompiledWorkflow.CompileAsync(
            graph, new CatalogueBlockShapeSource(blocks), MachineFixtures.ChainSignature, new CompilationOptions { HelperResolver = new AnswersWith("String") });
        var other = await MachineCompiledWorkflow.CompileAsync(
            graph, new CatalogueBlockShapeSource(blocks), MachineFixtures.ChainSignature, new CompilationOptions { HelperResolver = new AnswersWith("Int") });

        asText.Verdict.DependencyHash.Should().NotBe(other.Verdict.DependencyHash);
    }
}
