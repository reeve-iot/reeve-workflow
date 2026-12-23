using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using ReeveWorkflow.Machine.Tests.Leaf;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;
using static ReeveWorkflow.Machine.Tests.Core.ContainerPrograms;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineHarnessEngineClockTests
{
    private static readonly DateTimeOffset T = CoreWorld.Start;

    private static MachineScenario Scenario(string name, Func<WaitWorld> create, IReadOnlyList<MachineDelivery> deliveries, bool awaited = false) =>
        new(name, () =>
        {
            var world = create();
            var started = world.World.World.WithStart(world.World.Begin() with { UserId = world.World.Root.OwnerId }).WithDeliveries(deliveries);
            return awaited ? started.WithLeafMode(MachineLeafMode.Awaited) : started;
        });

    private static async Task WaitOnAsync(TimeProvider time, TimeSpan span)
    {
        var done = new TaskCompletionSource();
        using var timer = time.CreateTimer(_ => done.TrySetResult(), null, span, Timeout.InfiniteTimeSpan);
        await done.Task.ConfigureAwait(false);
    }

    private static WaitWorld WaitingAfter(Func<WaitWorld, Func<RecordingCall, Task<IReadOnlyDictionary<string, object?>>>> behaviour)
    {
        var world = WaitPrograms.Root((plan, _) => plan.Trigger("w", ["k"]));
        world.State.Behaviours["a"] = behaviour(world);
        return world;
    }

    private static IReadOnlyList<MachineDelivery> AfterAMinute => [new MachineDelivery(T.AddMinutes(1), "k")];

    internal static MachineScenario WaitsBeforeItParks()
    {
        return Scenario("a block that waits before it parks", () => WaitingAfter(world => async call =>
        {
            await WaitOnAsync(world.World.World.Time, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            return RecordingBlock.Default(call);
        }), AfterAMinute);
    }

    [Fact]
    public async Task A_block_that_waits_on_world_time_before_the_run_parks_agrees_on_the_engine_path()
    {
        var scenario = WaitsBeforeItParks();

        var report = await MachineHarness.DifferentialAsync(scenario);

        report.OneXParks.Should().BePositive();
    }

    [Fact]
    public async Task A_second_live_timer_of_a_block_on_world_time_is_refused_on_the_1x_side()
    {
        var scenario = Scenario("two timers of one block", () =>
        {
            var armed = false;
            return WaitingAfter(world =>
            {
                var time = world.World.World.Time;
                world.World.World.Tracking.BetweenBeginAndRecord = () =>
                {
                    if (!armed)
                        return;
                    armed = false;
                    _ = time.CreateTimer(_ => { }, null, TimeSpan.FromSeconds(7), Timeout.InfiniteTimeSpan);
                };
                return async call =>
                {
                    var done = new TaskCompletionSource();
                    armed = true;
                    using var timer = time.CreateTimer(_ => done.TrySetResult(), null, TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);
                    await done.Task.ConfigureAwait(false);
                    return RecordingBlock.Default(call);
                };
            });
        }, AfterAMinute);

        var refused = await FluentActions.Awaiting(() => MachineOneXEngineRunner.RunAsync(scenario.Create())).Should().ThrowAsync<MachineDriverException>();

        refused.Which.Code.Should().Be(MachineDriverRules.OneXSecondWorldTimer);
    }

    private static MachineWorld AwaitedRetry()
    {
        var core = CoreWorld.Chain(["a"], node =>
        {
            if (node.Id == "a")
                CoreWorld.Configure(node, ("retryCount", 1), ("retryBackoffSeconds", 20));
        });
        core.State.Throw("a", _ => new HttpRequestException("net"));
        return core.World.WithStart(core.Begin(timeoutSeconds: 10) with { UserId = core.Root.OwnerId }).WithLeafMode(MachineLeafMode.Awaited);
    }

    [Fact]
    public async Task In_awaited_mode_a_retry_delay_of_the_engine_that_reaches_the_run_deadline_is_refused_by_name()
    {
        var refused = await FluentActions.Awaiting(() => MachineOneXEngineRunner.RunAsync(AwaitedRetry())).Should().ThrowAsync<MachineDriverException>();

        refused.Which.Code.Should().Be(MachineDriverRules.AwaitedTimeoutNeeded);
    }

    [Fact]
    public async Task In_awaited_mode_a_retry_delay_of_the_engine_past_a_live_timer_of_a_block_is_refused_by_name()
    {
        var core = CoreWorld.Chain(["a"], node =>
        {
            if (node.Id == "a")
                CoreWorld.Configure(node, ("retryCount", 1), ("retryBackoffSeconds", 2));
        });
        core.State.Throw("a", call => call < 2 ? new HttpRequestException("net") : null);
        var world = core.World.WithLeafMode(MachineLeafMode.Awaited);
        _ = world.Time.CreateTimer(_ => { }, null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);

        var refused = await FluentActions.Awaiting(() => MachineOneXEngineRunner.RunAsync(world)).Should().ThrowAsync<MachineDriverException>();

        refused.Which.Code.Should().Be(MachineDriverRules.AwaitedAdvanceFiresATimer);
    }

    [Fact]
    public async Task In_awaited_mode_a_jump_to_the_next_instant_of_the_pass_schedule_past_a_live_timer_of_a_block_is_refused_by_name()
    {
        var scenario = Scenario("a jump past a foreign timer", () => WaitPrograms.Root((plan, _) => plan.Trigger("w", ["k"])), AfterAMinute, awaited: true);
        var world = scenario.Create();
        _ = world.Time.CreateTimer(_ => { }, null, TimeSpan.FromSeconds(30), Timeout.InfiniteTimeSpan);

        var refused = await FluentActions.Awaiting(() => MachineOneXEngineRunner.RunAsync(world)).Should().ThrowAsync<MachineDriverException>();

        refused.Which.Code.Should().Be(MachineDriverRules.AwaitedAdvanceFiresATimer);
    }

    [Fact]
    public async Task A_block_that_hangs_on_its_own_token_with_no_ledger_ends_the_run_in_one_x_stuck_and_names_the_ledger()
    {
        var core = CoreWorld.Chain(["a"]);
        core.State.Hang("a");
        var engine = MachineOneXEngine.Create(
            core.Root, core.World.NewBlocks(), core.World.Tracking, wiring: new MachineOneXWiring { Watchdog = TimeSpan.FromMilliseconds(50) });
        using var cancel = new CancellationTokenSource();

        var running = engine.StartAsync(new Dictionary<string, object?> { ["Name"] = "n" }, cancel.Token);
        await core.State.Entered("a").WaitAsync();
        var refused = await FluentActions.Awaiting(() => engine.PumpAsync(running)).Should().ThrowAsync<MachineDriverException>();
        await cancel.CancelAsync();
        await Task.WhenAny(running);

        refused.Which.Code.Should().Be(MachineDriverRules.OneXStuck);
        refused.Which.Message.Should().Contain("needs the world's Ledger");
    }

    private sealed class Marker;

    private sealed record Seen(string Node, bool Service, bool Sandbox, object? Resolved);

    private sealed class Probe(string typeId, ConcurrentQueue<Seen> seen) : IWorkflowBlockFactory, IWorkflowBlockPlugin
    {
        public string BlockTypeId => typeId;
        public string DisplayName => typeId;
        public string Description => "";
        public string Category => "test";
        public bool IsIdempotent => true;

        public IReadOnlyCollection<BlockPortDefinition> Inputs =>
            [new("In", "In", PortValueType.String, false), new("Other", "Other", PortValueType.String, false)];

        public IReadOnlyCollection<BlockPortDefinition> Outputs => [new("Out", "Out", PortValueType.String, false)];

        public IWorkflowBlockPlugin Create() => this;

        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
        {
            seen.Enqueue(new Seen(
                context.NodeId!, context.Services.GetService(typeof(Marker)) is not null, context.Services.GetService(typeof(SandboxMarker)) is not null,
                inputs.GetValueOrDefault("Other")));
            return Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?> { ["Out"] = context.NodeId });
        }
    }

    private sealed class SandboxesTheSandboxedProbes : IWorkflowBlockSandbox
    {
        public Task<WorkflowBlockSandbox?> SandboxAsync(IWorkflowBlockFactory factory, IServiceProvider services, CancellationToken cancellationToken) =>
            factory.BlockTypeId == "sandboxed"
                ? new FakeSandbox().SandboxAsync(factory, services, cancellationToken)
                : Task.FromResult<WorkflowBlockSandbox?>(null);
    }

    private sealed class FixedHelper : IHelperResolver
    {
        public ValueTask<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>> CheckAsync(
            IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>>(
                paths.ToDictionary(path => path, _ => new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "String")));

        public ValueTask<IReadOnlyDictionary<HelperPath, object?>> ReadAsync(IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyDictionary<HelperPath, object?>>(paths.ToDictionary(path => path, _ => (object?)"hv"));
    }

    [Fact]
    public async Task A_resolver_value_a_service_and_the_sandbox_reach_the_first_and_the_resumed_segment_of_the_1x_engine()
    {
        var seen = new ConcurrentQueue<Seen>();
        var clock = new FakeTimeProvider(T);
        var state = new RecordingLedger();
        var plan = new WaitPlan().Trigger("w", ["k"]);
        var helpers = new FixedHelper();
        var resolved = Node("plain-after", "plain");
        var sandboxed = Node("sandboxed-after", "sandboxed");
        foreach (var node in new[] { resolved, sandboxed })
            CoreWorld.Configure(node, ("Other", "expr:${helper.k}"));
        var before = Node("plain-before", "plain");
        var sandboxedBefore = Node("sandboxed-before", "sandboxed");
        foreach (var node in new[] { before, sandboxedBefore })
            CoreWorld.Configure(node, ("Other", "expr:${helper.k}"));
        var graph = Graph(
            [StartNode(), before, sandboxedBefore, Node("w", WaitBlock.DefaultTypeId), resolved, sandboxed, Output()],
            [
                Edge("e0", "start", "plain-before", ("Name", "In")), Edge("e1", "plain-before", "sandboxed-before"), Edge("e2", "sandboxed-before", "w"),
                Edge("e3", "w", "plain-after"), Edge("e4", "plain-after", "sandboxed-after"), Edge("o", "sandboxed-after", "out", ("Out", "Result")),
            ]);
        var core = CoreWorld.Custom(
            graph, Support.MachineFixtures.ChainSignature, state,
            [new WaitBlock(state, plan, clock), new Probe("plain", seen), new Probe("sandboxed", seen)],
            services: () => new ServiceCollection().AddSingleton(new Marker()).BuildServiceProvider(), clock: clock, helpers: helpers);
        var world = new MachineWorld(
            core.Root, () => core.World.NewBlocks(), clock, core.Begin() with { UserId = core.Root.OwnerId }, time => core.World.OptionsFor(time, "options"),
            () => helpers, () => new ServiceCollection().AddSingleton(new Marker()).BuildServiceProvider(), state, new SandboxesTheSandboxedProbes())
            .WithDeliveries(AfterAMinute);

        var run = await MachineOneXEngineRunner.RunAsync(world);

        run.Failure.Should().BeNull();
        run.EndedInAResumedSegment.Should().BeTrue();
        seen.Select(entry => entry.Node).Should().Equal("plain-before", "sandboxed-before", "plain-after", "sandboxed-after");
        seen.Should().OnlyContain(entry => Equals(entry.Resolved, "hv"));
        seen.Where(entry => entry.Node.StartsWith("plain", StringComparison.Ordinal)).Should().OnlyContain(entry => entry.Service && !entry.Sandbox);
        seen.Where(entry => entry.Node.StartsWith("sandboxed", StringComparison.Ordinal)).Should().OnlyContain(entry => entry.Sandbox);
    }
}
