using AwesomeAssertions;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineWaitDriverTests
{
    private static readonly DateTimeOffset T = CoreWorld.Start;

    private static MachineReferenceDriver Driver(WaitWorld world, params MachineDelivery[] deliveries) =>
        new(world.World.World.WithStart(world.World.Begin()).WithDeliveries(deliveries));

    [Fact]
    public async Task A_trigger_wait_that_nothing_delivers_and_nothing_times_out_is_refused_by_name_instead_of_ending_at_the_step_limit()
    {
        var world = WaitWorlds.Trigger();

        var run = () => Driver(world).RunAsync();

        (await run.Should().ThrowAsync<MachineDriverException>()).Which.Code.Should().Be(MachineDriverRules.WaitNeverEnds);
    }

    [Fact]
    public async Task A_delivery_at_the_instant_the_wait_began_or_before_is_not_for_it_and_a_delivery_at_the_instant_of_a_wake_does_not_wake_the_next_wait()
    {
        var atTheStart = () => Driver(WaitWorlds.Trigger(), new MachineDelivery(T, "k")).RunAsync();
        var twice = WaitWorlds.Chain(["w", "x"], _ => true, (plan, _) => plan.Trigger("w", ["k"]).Trigger("x", ["k"]));
        var doubled = () => Driver(twice, new MachineDelivery(T.AddMinutes(1), "k")).RunAsync();

        (await atTheStart.Should().ThrowAsync<MachineDriverException>()).Which.Code.Should().Be(MachineDriverRules.WaitNeverEnds);
        (await doubled.Should().ThrowAsync<MachineDriverException>()).Which.Code.Should().Be(MachineDriverRules.WaitNeverEnds);
    }

    [Fact]
    public async Task A_delivery_for_another_key_is_ignored_and_a_delivery_for_one_of_the_keys_wakes_the_wait()
    {
        var world = WaitWorlds.Chain(["w"], _ => true, (plan, _) => plan.Trigger("w", ["k1", "k2"]));

        var run = await Driver(world, new MachineDelivery(T.AddMinutes(1), "other"), new MachineDelivery(T.AddMinutes(2), "k2")).RunAsync();

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        run.Events.OfType<NodeWoke>().Single().At.Should().Be(T.AddMinutes(2));
    }

    private sealed class LeavesALeafWaitAtItsWakeTime : IMachineCore
    {
        public MachineStep Start(MachineLinkedStart linked, MachineBlockPolicy policy, MachineRunStart start, DateTimeOffset now) => MachineCoreAdapter.Instance.Start(linked, policy, start, now);

        public MachineAction Decide(MachineProgram program, MachineBlockPolicy policy, RunImage image, DateTimeOffset now, DateTimeOffset? checkedAt) =>
            image.Pending is RunImageWaiting waiting ? new Wait(waiting.Spec, MachineWaitKind.Leaf, now) : MachineCoreAdapter.Instance.Decide(program, policy, image, now, checkedAt);

        public MachineStep Apply(MachineProgram program, MachineBlockPolicy policy, RunImage image, MachineInput input, DateTimeOffset now) =>
            MachineCoreAdapter.Instance.Apply(program, policy, image, input, now);
    }

    [Fact]
    public async Task A_core_that_answers_a_wait_whose_wake_time_has_come_is_refused_by_name_instead_of_ending_at_the_step_limit()
    {
        var world = WaitWorlds.Trigger();
        var run = MachineReferenceDriver.Begin(world.World.World.WithStart(world.World.Begin()), new MachineDriverOptions(), () => new LeavesALeafWaitAtItsWakeTime(), null, 0);
        run.Start(world.World.Begin());

        var drive = () => run.ContinueAsync(null, CancellationToken.None);

        (await drive.Should().ThrowAsync<MachineDriverException>()).Which.Code.Should().Be(MachineDriverRules.WaitNotWoken);
    }

    [Fact]
    public async Task A_process_that_boots_after_a_delivery_does_not_evaluate_it_and_refuses_the_wait_that_nothing_wakes()
    {
        var world = WaitWorlds.Trigger();
        var start = world.World.Begin();
        var delivered = world.World.World.WithStart(start).WithDeliveries([new MachineDelivery(T.AddMinutes(1), "k")]);
        var first = MachineReferenceDriver.Begin(delivered, new MachineDriverOptions(), MachineCoreAdapter.Factory, null, 0);
        first.Start(start);
        await first.ContinueAsync(2, CancellationToken.None);
        first.Image.Pending.Should().BeOfType<RunImageWaiting>();
        world.Clock.SetUtcNow(T.AddMinutes(5));

        var resumed = () => new MachineReferenceDriver(delivered).ResumeAsync(first.Image);

        (await resumed.Should().ThrowAsync<MachineDriverException>()).Which.Code.Should().Be(MachineDriverRules.WaitNeverEnds);
    }
}
