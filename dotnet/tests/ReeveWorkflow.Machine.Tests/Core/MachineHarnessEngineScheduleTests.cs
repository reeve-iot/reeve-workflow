using System.Text.Json;
using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using ReeveWorkflow.Machine.Tests.Leaf;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;
using static ReeveWorkflow.Machine.Tests.Core.ContainerPrograms;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineHarnessEngineScheduleTests
{
    private static readonly DateTimeOffset T = CoreWorld.Start;

    private const string HelperCondition = "expr:${helper.k} == \"hv\"";

    private sealed class AnswersALateTimeout : MachineHarnessEnginePathTests.DelegatingCore
    {
        public override MachineAction Decide(MachineProgram program, MachineBlockPolicy policy, RunImage image, DateTimeOffset now) =>
            base.Decide(program, policy, image, now) is Wait { Kind: MachineWaitKind.Leaf, WakeAt: { } at } wait
                ? wait with { WakeAt = at + TimeSpan.FromSeconds(30) }
                : base.Decide(program, policy, image, now);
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

    private sealed class ReasonWait(TimeProvider clock) : IWorkflowBlockFactory, IWorkflowBlockPlugin, IWorkflowLeafWaits, IWorkflowResumedOutputs
    {
        public string BlockTypeId => "reason-wait";
        public string DisplayName => "Reason wait";
        public string Description => "";
        public string Category => "test";
        public bool IsIdempotent => true;
        public bool CanSuspend => true;

        public IReadOnlyCollection<BlockPortDefinition> Inputs => [new("In", "In", PortValueType.String, false), WaitBlock.ConditionPort];

        public IReadOnlyCollection<BlockPortDefinition> Outputs => [new("Out", "Out", PortValueType.String, false)];

        public IWorkflowBlockPlugin Create() => this;

        public Task<WorkflowLeafAnswer> ExecuteOrWaitAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
            Task.FromResult(WorkflowLeafAnswer.Wait(new WorkflowWaitRecheck(Interval, new WorkflowWaitCheck(WaitBlock.ConditionPort.Name), Keys, null)));

        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
            throw new WorkflowSuspendException(new SuspendResult(
                WorkflowSuspensionKind.WaitTemplate, JsonSerializer.Serialize(new WorkflowWaitTemplateConfig { Input = WaitBlock.ConditionPort.Name }),
                clock.GetUtcNow() + TimeSpan.FromDays(365)));

        public IReadOnlyDictionary<string, object?> ResumedOutputs(JsonElement outcome, WorkflowBlockContext context) =>
            new Dictionary<string, object?> { ["Out"] = $"{context.NodeId}({outcome.GetProperty("_resumeReason").GetString()})" };

        public static TimeSpan Interval => TimeSpan.FromMinutes(5);

        public IReadOnlyCollection<string> Keys { get; init; } = [];
    }

    private static MachineWorld WithRecheckInterval(MachineWorld source, TimeSpan interval) =>
        new MachineWorld(
            source.Compiled, () => source.NewBlocks(), source.Clock, source.Start, time => source.OptionsFor(time, "options"), () => source.NewHelpers(),
            () => source.NewServices(), source.Ledger, source.Sandbox, source.Cancellation, source.LeafMode)
        {
            RecheckInterval = interval,
        }.WithDeliveries(source.Deliveries);

    private static MachineScenario Scenario(string name, Func<WaitWorld> create, IReadOnlyList<MachineDelivery> deliveries, TimeSpan? recheckInterval = null) =>
        new(name, () =>
        {
            var world = create();
            var started = world.World.World.WithStart(world.World.Begin() with { UserId = world.World.Root.OwnerId }).WithDeliveries(deliveries);
            return recheckInterval is { } interval ? WithRecheckInterval(started, interval) : started;
        });

    private static void RecordsTheTime(WaitWorld world, string node) =>
        world.State.Output(node, call => new Dictionary<string, object?> { ["Out"] = world.Clock.GetUtcNow().ToString("O"), ["Extra"] = "x" });

    private static WaitWorld TimedTrigger()
    {
        var world = WaitPrograms.Root((plan, _) => plan.Trigger("w", ["k"], TimeSpan.FromSeconds(60)));
        RecordsTheTime(world, "b");
        return world;
    }

    internal static MachineScenario TimeoutAnsweredLate()
    {
        return Scenario("a timeout answered late", TimedTrigger, []);
    }

    [Fact]
    public async Task A_core_that_answers_a_timeout_late_is_caught_because_1x_gives_the_instants()
    {
        var scenario = TimeoutAnsweredLate();

        var control = await MachineHarness.DifferentialAsync(scenario);
        var caught = await FluentActions.Awaiting(() => MachineHarness.DifferentialAsync(scenario, () => new AnswersALateTimeout(), null))
            .Should().ThrowAsync<MachineHarnessException>();

        control.OneXParks.Should().BePositive();
        caught.Which.Kind.Should().Be(MachineHarnessFailure.DifferentialMismatch);
    }

    private static CoreWorld NestedWaits()
    {
        var clock = new FakeTimeProvider(T);
        var state = new RecordingLedger();
        var plan = new WaitPlan().Trigger("w1", ["k1"]).Recheck("w2", TimeSpan.FromSeconds(10));
        var blocks = LeafWorld.BlocksWith(new RecordingBlock(state, true, false, ScriptBlock.Id, "Script"), new WaitBlock(state, plan, clock));
        var second = Node("w2", WaitBlock.DefaultTypeId);
        CoreWorld.Configure(second, (WaitBlock.ConditionPort.Name, "expr:1 == 1"));
        var callee = MachineCompiledWorkflow.Compile(
            Graph(
                [StartNode(), Node("w1", WaitBlock.DefaultTypeId), second, Node("out", WorkflowGraphHelpers.WorkflowOutputBlockTypeId)],
                [Edge("e0", "start", "w1", ("Name", "In")), Edge("e1", "w1", "w2", ("Out", "In")), Edge("o", "w2", "out", ("Out", "Result"))]),
            new CatalogueBlockShapeSource(blocks), CallPrograms.Sig, null, null, CallPrograms.A, CallPrograms.VersionOf(CallPrograms.A));
        return CoreWorld.Custom(
            CallPrograms.Root(CallPrograms.Call("call", CallPrograms.A)), CallPrograms.Sig, state, [new WaitBlock(state, plan, clock)], clock: clock, callees: [callee]);
    }

    internal static MachineScenario TwoWaitsInACallee()
    {
        return new MachineScenario("two waits in a callee", () =>
        {
            var world = NestedWaits();
            return world.World.WithStart(world.Begin() with { UserId = world.Root.OwnerId }).WithDeliveries([new MachineDelivery(T.AddMinutes(1), "k1")]);
        });
    }

    [Fact]
    public async Task A_callee_that_parks_again_at_the_instant_of_a_delivery_is_woken_by_further_passes_until_nothing_moves()
    {
        var scenario = TwoWaitsInACallee();

        var report = await MachineHarness.DifferentialAsync(scenario);

        report.OneXCalls.Should().BePositive();
        report.OneXParks.Should().BeGreaterThan(2, "the root's row, the first wait and the second wait were each resolved");
    }

    private static WaitWorld HelperRecheck(TimeSpan helperTrueAfter, TimeSpan timeout, IReadOnlyCollection<string>? keys, TimeSpan interval)
    {
        var clock = new FakeTimeProvider(T);
        var world = WaitWorlds.Chain(
            ["a", "w", "b"], id => id == "w", (plan, _) => plan.Recheck("w", interval, keys, timeout),
            node =>
            {
                if (node.Id == "w")
                    CoreWorld.Configure(node, ("Condition", HelperCondition));
            },
            clock: clock, helpers: new HelperTrueFrom(clock, helperTrueAfter));
        RecordsTheTime(world, "b");
        return world;
    }

    internal static MachineScenario HelperTrueBetweenChecks()
    {
        return Scenario(
            "a helper that turns true at 25 s", () => HelperRecheck(TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(60), null, TimeSpan.FromSeconds(10)), [], TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_template_wait_whose_helper_turns_true_between_two_checks_is_woken_at_the_next_multiple_of_the_interval()
    {
        var scenario = HelperTrueBetweenChecks();

        var report = await MachineHarness.DifferentialAsync(scenario);

        report.OneXParks.Should().BePositive();
    }

    internal static MachineScenario KeyedRecheck()
    {
        var keys = ExpressionDependencyWalker.Instance.DependenciesFromSource(HelperCondition).ToList();
        keys.Should().ContainSingle();
        return Scenario(
            "a keyed recheck", () => HelperRecheck(TimeSpan.FromSeconds(30), TimeSpan.FromHours(1), keys, TimeSpan.FromMinutes(5)),
            [new MachineDelivery(T.AddMinutes(1), keys[0])], TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task A_keyed_recheck_delivery_wakes_the_template_wait_with_the_helper_change_reason_on_both_sides()
    {
        var scenario = KeyedRecheck();

        var report = await MachineHarness.DifferentialAsync(scenario);

        report.OneXParks.Should().BePositive();
    }

    internal static MachineScenario KeyedRecheckThatShowsItsReason()
    {
        var keys = ExpressionDependencyWalker.Instance.DependenciesFromSource(HelperCondition).ToList();
        return new MachineScenario("a keyed recheck that shows its reason", () =>
        {
            var clock = new FakeTimeProvider(T);
            var helpers = new HelperTrueFrom(clock, TimeSpan.FromSeconds(30));
            var state = new RecordingLedger();
            var wait = Node("w", "reason-wait");
            CoreWorld.Configure(wait, ("Condition", HelperCondition));
            var graph = Graph(
                [StartNode(), Node("a", ScriptBlock.Id), wait, Node("b", ScriptBlock.Id), Output()],
                [Edge("e0", "start", "a", ("Name", "In")), Edge("e1", "a", "w", ("Out", "In")), Edge("e2", "w", "b", ("Out", "In")), Edge("o", "b", "out", ("Out", "Result"))]);
            var core = CoreWorld.Custom(
                graph, Support.MachineFixtures.ChainSignature, state, [new ReasonWait(clock) { Keys = keys }], clock: clock, helpers: helpers);
            return WithRecheckInterval(
                core.World.WithStart(core.Begin() with { UserId = core.Root.OwnerId }).WithDeliveries([new MachineDelivery(T.AddMinutes(1), keys[0])]), ReasonWait.Interval);
        });
    }

    [Fact]
    public async Task The_wake_reason_of_a_keyed_recheck_delivery_reaches_the_woken_outputs_the_same_way_on_both_sides()
    {
        var scenario = KeyedRecheckThatShowsItsReason();

        var report = await MachineHarness.DifferentialAsync(scenario);

        report.OneXParks.Should().BePositive();
    }

    internal static MachineScenario SleepThenWait()
    {
        return Scenario("a durable sleep then a wait", () =>
        {
            var clock = new FakeTimeProvider(T);
            var state = new RecordingLedger();
            var plan = new WaitPlan().Trigger("w", ["k"]);
            var graph = Graph(
                [
                    StartNode(), Node("a", ScriptBlock.Id), Node("s", "WaitForDuration", new Dictionary<string, object?> { ["DurationMs"] = 5000 }),
                    Node("w", WaitBlock.DefaultTypeId), Node("b", ScriptBlock.Id), Output(),
                ],
                [
                    Edge("e0", "start", "a", ("Name", "In")), Edge("e1", "a", "s"), Edge("e2", "s", "w"), Edge("e3", "w", "b", ("Out", "In")),
                    Edge("o", "b", "out", ("Out", "Result")),
                ]);
            var core = CoreWorld.Custom(
                graph, Support.MachineFixtures.ChainSignature, state, [new WaitBlock(state, plan, clock)], durableSleeps: ["WaitForDuration"], clock: clock);
            return new WaitWorld(core, plan, clock);
        }, [new MachineDelivery(T.AddMinutes(1), "k")]);
    }

    [Fact]
    public async Task A_durable_sleep_before_a_trigger_wait_agrees()
    {
        var scenario = SleepThenWait();

        var report = await MachineHarness.DifferentialAsync(scenario);

        report.OneXParks.Should().BePositive();
    }
}
