using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineWaitRunnerTests
{
    private static readonly DateTimeOffset Start = CoreWorld.Start;

    private static readonly MachineNodePath W = MachineNodePath.Of("w");

    private static WaitWorld Predicate() => WaitWorlds.Chain(
        ["w"], _ => true, (plan, _) => plan.Trigger("w", ["k"], null, new WorkflowWaitCheck("Predicate")),
        node => CoreWorld.Configure(node, ("Predicate", "expr:${value} > 5")));

    private static WaitWorld Template(string condition) => WaitWorlds.Chain(
        ["w"], _ => true, (plan, _) => plan.Recheck("w", TimeSpan.FromSeconds(10)), node => CoreWorld.Configure(node, ("Condition", condition)));

    private static RunImage Waiting(WaitWorld world, RunImageWaitSpec spec, DateTimeOffset? nextCheck = null)
    {
        var image = MachineCore.Start(world.Linked, world.Policy, world.World.Begin(), Start).Image;
        image = MachineCore.Apply(world.Program, world.Policy, image, new LeafStarted(W), Start).Image;
        return MachineCore.Apply(world.Program, world.Policy, image, new LeafWaits(spec, null), Start).Image;
    }

    private static Task<MachineInput?> ResumeAsync(WaitWorld world, RunImage image, MachineDue due) =>
        world.World.Runner.ResumeAsync(world.Program, image, due, world.World.Process.Services, CancellationToken.None);

    private static Task<MachineInput?> DeliverAsync(WaitWorld world, RunImage image, MachineWakeDelivery delivery) =>
        world.World.Runner.DeliverAsync(world.Program, image, delivery, world.World.Process.Services, CancellationToken.None);

    private static async Task<MachineInput> RunAsync(WaitWorld world, RunImage image)
    {
        var invoke = (InvokeLeaf)MachineCore.Decide(world.Program, world.Policy, image, Start);
        return await MachineReferenceDriver.RunLeafAsync(world.World.World, world.World.Process, image, invoke);
    }

    private static RunImage Started(WaitWorld world)
    {
        var image = MachineCore.Start(world.Linked, world.Policy, world.World.Begin(), Start).Image;
        return MachineCore.Apply(world.Program, world.Policy, image, new LeafStarted(W), Start).Image;
    }

    [Fact]
    public async Task A_recheck_wait_without_an_interval_parks_with_the_interval_of_the_runner_and_an_explicit_interval_wins()
    {
        var unset = WaitWorlds.Chain(["w"], _ => true, (plan, _) => plan.Recheck("w", null), node => CoreWorld.Configure(node, ("Condition", "expr:1 == 2")));
        var explicitly = Template("expr:1 == 2");
        var runner = new MachineLeafRunner(
            unset.World.Blocks, NullLoggerFactory.Instance, NullHelperResolver.Instance, unset.World.Options, TimeSpan.FromSeconds(7), null);
        var image = Started(unset);
        var invoke = (InvokeLeaf)MachineCore.Decide(unset.Program, unset.Policy, image, Start);

        var fromRunner = await runner.RunAsync(unset.Program, image, invoke, unset.World.Process.Services, CancellationToken.None);
        var fromWorld = await RunAsync(unset, image);
        var fromPlan = await RunAsync(explicitly, Started(explicitly));

        fromRunner.Should().BeOfType<LeafWaits>().Which.Spec.Should().BeOfType<RunImageWaitRecheck>().Which.Interval.Should().Be(TimeSpan.FromSeconds(7), null);
        fromWorld.Should().BeOfType<LeafWaits>().Which.Spec.Should().BeOfType<RunImageWaitRecheck>().Which.Interval.Should().Be(TimeSpan.FromSeconds(5));
        fromPlan.Should().BeOfType<LeafWaits>().Which.Spec.Should().BeOfType<RunImageWaitRecheck>().Which.Interval.Should().Be(TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void A_runner_without_a_positive_recheck_interval_is_refused(int seconds)
    {
        var world = Template("expr:1 == 2");

        var refused = () => new MachineLeafRunner(
            world.World.Blocks, NullLoggerFactory.Instance, NullHelperResolver.Instance, world.World.Options, TimeSpan.FromSeconds(seconds), null);

        refused.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task A_wait_of_another_program_is_refused_as_the_program_mismatch_before_anything_else()
    {
        var world = WaitWorlds.Trigger(null, "w");
        var other = WaitWorlds.Chain(["w"], _ => true, (plan, _) => plan.Trigger("w", ["k"], null), node => CoreWorld.Configure(node, ("Condition", "expr:1 == 1")));
        var foreign = Waiting(other, new RunImageWaitTrigger(["k"], null, null));

        var refused = () => ResumeAsync(world, foreign, MachineDue.TimedOut);

        (await refused.Should().ThrowAsync<RunImageException>()).Which.Code.Should().Be(RunImageRules.ProgramMismatch);
    }

    [Fact]
    public async Task A_block_that_waits_is_answered_with_the_wait_as_data_and_the_inputs_it_ran_with()
    {
        var world = WaitWorlds.Chain(["w"], _ => true, (plan, _) => plan.Trigger("w", ["b", "a", "b"], TimeSpan.FromSeconds(9), null, """{"z":1,"a":2}"""));

        var answer = await RunAsync(world, Started(world));

        var waits = answer.Should().BeOfType<LeafWaits>().Subject;
        var spec = waits.Spec.Should().BeOfType<RunImageWaitTrigger>().Subject;
        spec.Timeout.Should().Be(TimeSpan.FromSeconds(9));
        spec.HostJson.Should().Be("""{"a":2,"z":1}""");
        spec.Keys.Should().Equal("a", "b");
        waits.ObservedInputs.Should().NotBeNull();
    }

    [Theory]
    [InlineData("nokeys")]
    [InlineData("zerotimeout")]
    [InlineData("noexpression")]
    public async Task A_wait_that_does_not_hold_together_fails_the_leaf_with_the_code_for_a_bad_park(string flaw)
    {
        var world = WaitWorlds.Chain(
            ["w"], _ => true, (plan, _) => plan.Nodes["w"] = _ => flaw switch
            {
                "nokeys" => new WorkflowWaitTrigger([], null, TimeSpan.FromSeconds(1)),
                "zerotimeout" => new WorkflowWaitTrigger(["k"], null, TimeSpan.Zero),
                _ => new WorkflowWaitTrigger(["k"], new WorkflowWaitCheck("Predicate")),
            });

        var answer = await RunAsync(world, Started(world));

        answer.Should().BeOfType<LeafFailed>().Which.Error.Code.Should().Be("suspend-config-invalid");
    }

    [Fact]
    public async Task A_timeout_wakes_the_wait_with_the_outputs_of_a_timed_out_wait()
    {
        var world = WaitWorlds.Trigger(TimeSpan.FromSeconds(60), "w");
        var image = Waiting(world, new RunImageWaitTrigger(["k"], null, TimeSpan.FromSeconds(60)));
        world.Clock.Advance(TimeSpan.FromSeconds(60));

        var answer = await ResumeAsync(world, image, MachineDue.TimedOut);

        answer.Should().BeOfType<WaitTimedOut>().Which.Outputs["Outcome"].GetString().Should().Be("timed_out");
    }

    [Fact]
    public async Task A_delivery_wakes_a_trigger_wait_with_its_data_and_a_key_the_wait_does_not_name_is_refused()
    {
        var world = WaitWorlds.Trigger(null, "w");
        var image = Waiting(world, new RunImageWaitTrigger(["k"], null, null));

        var answer = await DeliverAsync(world, image, new MachineWakeDelivery("k", new Dictionary<string, object?> { ["data"] = "payload" }));
        var refused = () => DeliverAsync(world, image, new MachineWakeDelivery("other"));

        var woken = answer.Should().BeOfType<Woken>().Subject;
        woken.Cause.Should().Be(MachineWakeCause.Trigger);
        woken.Outputs["Out"].GetString().Should().Be("w(satisfied:\"payload\")");
        (await refused.Should().ThrowAsync<MachineStepException>()).Which.Code.Should().Be(MachineRules.WakeKeyUnknown);
    }

    [Fact]
    public async Task A_predicate_wait_stays_parked_for_refused_variables_and_a_false_condition_and_wakes_on_a_true_one()
    {
        var world = Predicate();
        var image = Waiting(world, new RunImageWaitTrigger(["k"], new RunImageWaitCheck("Predicate"), null));

        var refused = await DeliverAsync(world, image, new MachineWakeDelivery("k", null, new Dictionary<string, object?> { ["other"] = 9L }));
        var no = await DeliverAsync(world, image, new MachineWakeDelivery("k", null, new Dictionary<string, object?> { ["value"] = 3L }));
        var yes = await DeliverAsync(world, image, new MachineWakeDelivery("k", null, new Dictionary<string, object?> { ["value"] = 9L }));

        refused.Should().BeNull();
        no.Should().BeNull();
        yes.Should().BeOfType<Woken>().Which.Cause.Should().Be(MachineWakeCause.Poll);
    }

    [Fact]
    public async Task A_recheck_that_does_not_hold_asks_again_and_one_that_holds_wakes_the_wait_by_poll_or_by_a_key()
    {
        var holds = Template("expr:1 == 1");
        var never = Template("expr:1 == 2");
        var spec = new RunImageWaitRecheck(TimeSpan.FromSeconds(10), new RunImageWaitCheck("Condition"), ["dep"], null);

        var wakes = await ResumeAsync(holds, Waiting(holds, spec), MachineDue.RecheckDue);
        var keyed = await DeliverAsync(holds, Waiting(holds, spec), new MachineWakeDelivery("dep"));
        var again = await ResumeAsync(never, Waiting(never, spec), MachineDue.RecheckDue);
        var ignored = await DeliverAsync(never, Waiting(never, spec), new MachineWakeDelivery("dep"));

        wakes.Should().BeOfType<Woken>().Which.Cause.Should().Be(MachineWakeCause.Poll);
        keyed.Should().BeOfType<Woken>().Which.Cause.Should().Be(MachineWakeCause.HelperChange);
        again.Should().BeOfType<WaitRechecked>();
        ignored.Should().BeNull();
    }

    [Fact]
    public async Task A_block_that_lost_the_contract_while_the_run_waited_is_refused_by_name()
    {
        var world = WaitWorlds.Chain(["w"], _ => false);
        var image = Started(world) with
        {
            Pending = new RunImageWaiting(RunImageNodePath.Of(W), new RunImageWaitTrigger(["k"], null, null), Start, null, "{}"),
        };

        var changed = () => DeliverAsync(world, image, new MachineWakeDelivery("k"));

        (await changed.Should().ThrowAsync<MachineStepException>()).Which.Code.Should().Be(MachineRules.WaitBlockChanged);
    }
}
