using System.Text.Json;
using AwesomeAssertions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineHarnessEnginePathTests
{
    private static readonly DateTimeOffset T = CoreWorld.Start;

    private static MachineScenario Waiting(
        string name, Func<WaitWorld> create, IReadOnlyList<MachineDelivery> deliveries, Func<MachineRunStart, MachineRunStart>? change = null) =>
        new(name, () =>
        {
            var world = create();
            var begun = world.World.Begin() with { UserId = world.World.Root.OwnerId };
            return world.World.World.WithStart(change?.Invoke(begun) ?? begun).WithDeliveries(deliveries);
        });

    private static WaitWorld TriggerWait(TimeSpan? timeout = null) => WaitPrograms.Root((plan, _) => plan.Trigger("w", ["k"], timeout));

    private static MachineScenario Calling(IReadOnlyList<MachineDelivery> deliveries) => new("a wait inside a callee", () =>
    {
        var world = MachineWaitCallTests.CallWorld(null);
        return world.World.WithStart(world.Begin() with { UserId = world.Root.OwnerId }).WithDeliveries(deliveries);
    });

    internal class DelegatingCore : IMachineCore
    {
        protected IMachineCore Inner { get; } = MachineCoreAdapter.Instance;

        public virtual MachineStep Start(MachineLinkedStart linked, MachineBlockPolicy policy, MachineRunStart start, DateTimeOffset now) =>
            Inner.Start(linked, policy, start, now);

        public virtual MachineAction Decide(MachineProgram program, MachineBlockPolicy policy, RunImage image, DateTimeOffset now) =>
            Inner.Decide(program, policy, image, now);

        public virtual MachineStep Apply(MachineProgram program, MachineBlockPolicy policy, RunImage image, MachineInput input, DateTimeOffset now) =>
            Inner.Apply(program, policy, image, input, now);
    }

    private sealed class DropsTheWokenStep : DelegatingCore
    {
        public override MachineStep Apply(MachineProgram program, MachineBlockPolicy policy, RunImage image, MachineInput input, DateTimeOffset now)
        {
            var step = base.Apply(program, policy, image, input, now);
            return step with { Events = [.. step.Events.Where(machineEvent => machineEvent is not NodeFinished { Node.NodeId: "w" })] };
        }
    }

    private sealed class ChangesACalleeOutput : DelegatingCore
    {
        public override MachineStep Apply(MachineProgram program, MachineBlockPolicy policy, RunImage image, MachineInput input, DateTimeOffset now)
        {
            var step = base.Apply(program, policy, image, input, now);
            return step with
            {
                Events = [.. step.Events.Select(machineEvent => machineEvent is NodeFinished { Node.Segments.Count: > 1, Outputs: { } outputs } finished
                    ? finished with { Outputs = outputs.ToDictionary(entry => entry.Key, entry => JsonSerializer.SerializeToElement("changed")) }
                    : machineEvent)],
            };
        }
    }

    [Fact]
    public async Task A_plain_program_runs_on_the_walk_and_compares_no_child_run_and_no_park()
    {
        var plain = new MachineScenario("chain of three", () =>
        {
            var world = CoreWorld.Chain(["a", "b", "c"]);
            return world.World.WithStart(world.Begin());
        });

        var report = await MachineHarness.DifferentialAsync(plain);

        report.OneXCalls.Should().Be(0);
        report.OneXParks.Should().Be(0);
    }

    [Fact]
    public async Task A_program_that_parks_runs_on_the_engine_and_compares_a_resolved_row()
    {
        var report = await MachineHarness.DifferentialAsync(Waiting("a trigger wait", () => TriggerWait(), [new MachineDelivery(T.AddMinutes(1), "k")]));

        report.OneXParks.Should().BePositive();
        report.OneXCalls.Should().Be(0);
    }

    [Fact]
    public async Task A_program_with_a_call_and_a_wait_in_the_callee_compares_a_child_run_and_wakes_the_row_of_the_callee()
    {
        var report = await MachineHarness.DifferentialAsync(Calling([new MachineDelivery(T.AddHours(1), "k")]));

        report.OneXCalls.Should().BePositive();
        report.OneXParks.Should().BePositive();
    }

    public static TheoryData<string> ForcedNames() =>
        ["a skipped node", "a failure 1.x does not retry", "a definition failure is not attempted again", "the deadline in the middle of a leaf"];

    [Theory]
    [MemberData(nameof(ForcedNames))]
    public async Task A_program_that_does_not_park_agrees_on_the_walk_and_again_when_the_engine_is_forced(string name)
    {
        var scenario = M4Programs.Of(name);
        var asOwner = new MachineScenario(name, () =>
        {
            var world = scenario.Create();
            return world.WithStart(world.Start with { UserId = world.Compiled.OwnerId });
        });

        var walk = await MachineHarness.DifferentialAsync(scenario, M4Programs.IntendedDifferences(name));
        var engine = await MachineHarness.DifferentialAsync(asOwner, MachineCoreAdapter.Factory, [], forceTheEngine: true);

        walk.OneXCalls.Should().Be(0);
        engine.Steps.Should().Be(walk.Steps);
    }

    [Fact]
    public async Task A_core_that_drops_the_woken_step_of_a_wait_is_caught_on_the_engine_path()
    {
        var scenario = Waiting("a trigger wait", () => TriggerWait(), [new MachineDelivery(T.AddMinutes(1), "k")]);

        var caught = await FluentActions.Awaiting(() => MachineHarness.DifferentialAsync(scenario, () => new DropsTheWokenStep(), null))
            .Should().ThrowAsync<MachineHarnessException>();

        caught.Which.Kind.Should().Be(MachineHarnessFailure.DifferentialMismatch);
    }

    [Fact]
    public async Task A_core_that_changes_the_output_of_a_callee_is_caught_on_the_engine_path()
    {
        var caught = await FluentActions.Awaiting(() => MachineHarness.DifferentialAsync(Calling([new MachineDelivery(T.AddHours(1), "k")]), () => new ChangesACalleeOutput(), null))
            .Should().ThrowAsync<MachineHarnessException>();

        caught.Which.Kind.Should().Be(MachineHarnessFailure.DifferentialMismatch);
    }

    [Fact]
    public async Task An_intended_difference_of_a_call_that_does_not_differ_is_refused_as_stale()
    {
        var stale = new MachineIntendedDifference("no-such-difference", MachineDifferenceFacet.Steps, "none", [], [], "c", 7);

        var caught = await FluentActions.Awaiting(() => MachineHarness.DifferentialAsync(Calling([new MachineDelivery(T.AddHours(1), "k")]), [stale]))
            .Should().ThrowAsync<MachineHarnessException>();

        caught.Which.Kind.Should().Be(MachineHarnessFailure.StaleIntendedDifference);
        caught.Which.Message.Should().Contain("call 7");
    }

    [Fact]
    public async Task An_intended_difference_of_the_outcome_that_names_a_call_is_refused()
    {
        var named = new MachineIntendedDifference("outcome-of-a-call", MachineDifferenceFacet.Outcome, "none", [], [], null, 0);

        var refused = await Record.ExceptionAsync(() => MachineHarness.DifferentialAsync(Calling([new MachineDelivery(T.AddHours(1), "k")]), [named]));

        refused.Should().BeOfType<ArgumentException>();
    }

    private static MachineScenario Chained(Func<CoreWorld, MachineWorld> world) => new("a chain with a delivery", () =>
    {
        var core = CoreWorld.Chain(["a"]);
        return world(core).WithDeliveries([new MachineDelivery(T.AddMinutes(1), "k")]);
    });

    private static MachineWorld Started(CoreWorld core, Func<MachineRunStart, MachineRunStart> change) =>
        core.World.WithStart(change(core.Begin() with { UserId = core.Root.OwnerId }));

    public static TheoryData<string> RefusedStarts() =>
    [
        "a start as another user", "an empty envelope", "a trigger id with no envelope", "a run backoff of 1 ms", "a max attempts of 0", "the strategy Exponential",
        "a run timeout of 0", "a cancellable world", "executor options that park a sleep",
    ];

    [Theory]
    [MemberData(nameof(RefusedStarts))]
    public async Task A_start_the_engine_path_cannot_compare_is_refused_before_either_side_runs(string cause)
    {
        var scenario = Chained(core => cause switch
        {
            "a start as another user" => core.World.WithStart(core.Begin()),
            "an empty envelope" => Started(core, start => start with { Envelope = new ReeveWorkflow.Core.Execution.TriggerEnvelope(T, new Dictionary<string, object?>()) }),
            "a trigger id with no envelope" => Started(core, start => start with { TriggerId = Guid.NewGuid() }),
            "a run backoff of 1 ms" => Started(core, start => start with { RunRetryPolicy = new WorkflowRetryPolicy { MaxAttempts = 2, InitialDelayMs = 1 } }),
            "a max attempts of 0" => Started(core, start => start with { RunRetryPolicy = new WorkflowRetryPolicy { MaxAttempts = 0 } }),
            "the strategy Exponential" => Started(core, start => start with { RunRetryPolicy = new WorkflowRetryPolicy { MaxAttempts = 2, InitialDelayMs = 0, BackoffStrategy = "Exponential" } }),
            "a run timeout of 0" => Started(core, start => start with { ExecutionTimeoutSeconds = 0 }),
            "a cancellable world" => CoreWorld.Chain(["a"], cancellation: new CancellationTokenSource().Token) is var cancellable
                ? cancellable.World.WithStart(cancellable.Begin() with { UserId = cancellable.Root.OwnerId }) : throw new InvalidOperationException(),
            _ => new MachineWorld(
                core.Root, () => core.Blocks, core.Clock, core.Begin() with { UserId = core.Root.OwnerId },
                time => new ReeveWorkflow.Core.Execution.WorkflowGraphExecutorOptions { TimeProvider = time, ParkSleepWhenAtLeast = TimeSpan.FromSeconds(1) }),
        });

        var refused = await Record.ExceptionAsync(() => MachineHarness.DifferentialAsync(scenario));

        refused.Should().BeOfType<ArgumentException>(cause).Which.Message.Should().Contain("cannot be compared with the 1.x engine");
    }

    [Fact]
    public async Task A_delivery_whose_key_the_parked_wait_does_not_have_is_refused()
    {
        var scenario = Waiting("a wrong key", () => TriggerWait(TimeSpan.FromMinutes(5)), [new MachineDelivery(T.AddMinutes(1), "other")]);

        var refused = await Record.ExceptionAsync(() => MachineHarness.DifferentialAsync(scenario));

        refused.Should().BeOfType<ArgumentException>().Which.Message.Should().Contain("does not name a key of the parked wait");
    }

    [Fact]
    public async Task A_delivery_with_variables_to_a_wait_that_is_not_a_predicate_wait_is_refused()
    {
        var scenario = Waiting(
            "variables to a trigger wait", () => TriggerWait(), [new MachineDelivery(T.AddMinutes(1), "k", null, new Dictionary<string, object?> { ["value"] = 1L })]);

        var refused = await Record.ExceptionAsync(() => MachineHarness.DifferentialAsync(scenario));

        refused.Should().BeOfType<ArgumentException>();
    }

    [Fact]
    public async Task A_delivery_at_the_instant_the_row_was_written_and_one_after_the_run_ended_are_dropped_on_both_sides()
    {
        var scenario = Waiting(
            "dropped deliveries", () => TriggerWait(TimeSpan.FromSeconds(60)), [new MachineDelivery(T, "k"), new MachineDelivery(T.AddHours(2), "k")]);

        var report = await MachineHarness.DifferentialAsync(scenario);

        report.OneXParks.Should().BePositive("the wait timed out on both sides");
    }

    [Fact]
    public async Task A_resumed_output_just_under_the_payload_cap_is_not_cut_on_1x()
    {
        var scenario = Waiting("an output under the cap", () =>
        {
            var world = TriggerWait();
            world.State.Behaviours["b"] = _ => Task.FromResult<IReadOnlyDictionary<string, object?>>(
                new Dictionary<string, object?> { ["Out"] = new string('x', 7000), ["Extra"] = "x" });
            return world;
        }, [new MachineDelivery(T.AddMinutes(1), "k")]);

        var report = await MachineHarness.DifferentialAsync(scenario);

        report.OneXParks.Should().BePositive();
    }

    [Fact]
    public async Task A_trigger_wait_program_and_a_call_program_agree_in_awaited_mode()
    {
        var waiting = Waiting("a trigger wait", () => TriggerWait(), [new MachineDelivery(T.AddMinutes(1), "k")]);
        var calling = Calling([new MachineDelivery(T.AddHours(1), "k")]);

        var first = await MachineHarness.DifferentialAsync(new MachineScenario(waiting.Name, () => waiting.Create().WithLeafMode(MachineLeafMode.Awaited)));
        var second = await MachineHarness.DifferentialAsync(new MachineScenario(calling.Name, () => calling.Create().WithLeafMode(MachineLeafMode.Awaited)));

        first.OneXParks.Should().BePositive();
        second.OneXCalls.Should().BePositive();
    }

    [Fact]
    public async Task A_wait_program_with_a_run_retry_that_restarts_at_the_wake_agrees_on_the_engine_path()
    {
        var report = await MachineHarness.DifferentialAsync(WaitDifferentialTests.ScenarioOf("a run retry after a wake restarts at the wake and the wait does not run again"));

        report.OneXParks.Should().BePositive();
    }
}
