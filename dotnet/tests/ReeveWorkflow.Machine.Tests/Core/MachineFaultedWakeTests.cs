using ReeveWorkflow.Abstractions;
using AwesomeAssertions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineFaultedWakeTests
{
    private static readonly DateTimeOffset T = CoreWorld.Start;

    private static readonly WorkflowRetryPolicy Retry = new() { MaxAttempts = 3, InitialDelayMs = 1 };

    private static WaitWorld World(NodeErrorPolicy policy, string? defaults = null, bool laterFailure = false)
    {
        var world = WaitWorlds.Chain(
            ["a", "w", "b"], id => id == "w", (plan, _) => plan.Trigger("w", ["k"]),
            node =>
            {
                if (node.Id == "w")
                    node.ErrorPolicy = new NodeErrorConfig(policy, defaults);
            });
        if (laterFailure)
            world.State.Throw("b", call => call < 2 ? new InvalidOperationException("later") : null);
        return world;
    }

    private static Task<MachineDriveResult> RunAsync(WaitWorld world, string data = "fault") =>
        new MachineReferenceDriver(world.World.World.WithStart(world.World.Begin(retry: Retry)).WithDeliveries(
            [new MachineDelivery(T.AddMinutes(1), "k", new Dictionary<string, object?> { ["data"] = data })])).RunAsync();

    [Fact]
    public async Task A_faulted_wake_under_fail_workflow_replays_its_fault_for_every_attempt_and_the_run_ends_failed_after_the_budget_without_running_or_parking_the_wait_again()
    {
        var world = World(NodeErrorPolicy.FailWorkflow);

        var run = await RunAsync(world);

        run.Outcome.Should().BeOfType<Failed>();
        world.State.CallsOf("a").Should().Be(1);
        world.State.CallsOf("w").Should().Be(1, "the block never runs again");
        run.Events.OfType<NodeWaiting>().Should().ContainSingle("the wait never parks again");
        run.Events.OfType<RunStarted>().Should().HaveCount(3);
        run.Events.OfType<NodeLogged>().Count(entry => entry.Level == ReeveWorkflow.Core.Model.LogEntryLevel.Error).Should().Be(3);
        run.Events.OfType<NodeFinished>().Count(step => step.Node.NodeId == "w").Should().Be(1, "the step is recorded once");
        run.Steps.Select(step => step.Image.Clock.SegmentFirstAttempt).Should().OnlyContain(first => first == 1, "a replay never resets the budget");
        run.Steps.Last().Image.Clock.Attempt.Should().Be(3);
    }

    [Theory]
    [InlineData(NodeErrorPolicy.ContinueWithDefault, """{"Out":"dflt","Outcome":"x","Data":""}""")]
    [InlineData(NodeErrorPolicy.EmitError, null)]
    public async Task A_faulted_wake_that_the_policy_completes_replays_that_outcome_when_a_later_node_fails_and_the_block_does_not_run_again(NodeErrorPolicy policy, string? defaults)
    {
        var world = World(policy, defaults, laterFailure: true);

        var run = await RunAsync(world);

        run.Outcome.Should().BeOfType<Completed>();
        world.State.CallsOf("w").Should().Be(1);
        world.State.CallsOf("a").Should().Be(1);
        world.State.CallsOf("b").Should().Be(2);
        run.Events.OfType<NodeWaiting>().Should().ContainSingle();
        run.Events.OfType<RunStarted>().Should().HaveCount(2);
        run.Events.OfType<NodeFinished>().Count(step => step.Node.NodeId == "w").Should().Be(1);
    }

    [Fact]
    public async Task A_faulted_wake_under_skip_completes_the_node_as_skipped_and_the_block_does_not_run_again()
    {
        var world = World(NodeErrorPolicy.Skip);

        var run = await RunAsync(world);

        run.Outcome.Should().BeOfType<Completed>();
        world.State.CallsOf("w").Should().Be(1);
        run.Events.OfType<NodeFinished>().Single(step => step.Node.NodeId == "w").Status.Should().Be(WorkflowExecutionStepStatus.Skipped);
    }
}
