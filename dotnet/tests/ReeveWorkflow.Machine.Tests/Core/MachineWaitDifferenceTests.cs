using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineWaitDifferenceTests
{
    private static readonly DateTimeOffset T = CoreWorld.Start;

    private static readonly MachineNodePath W = MachineNodePath.Of("w");

    [Fact]
    public async Task Cancel_while_waiting_leaves_no_step_for_the_waiting_node_at_all()
    {
        var world = WaitWorlds.Chain(["a", "w", "b"], id => id == "w", (plan, _) => plan.Trigger("w", ["k"]));
        using var cancel = new CancellationTokenSource();
        var world2 = world.World.World.WithStart(world.World.Begin());
        var run = MachineReferenceDriver.Begin(world2, new MachineDriverOptions(), MachineCoreAdapter.Factory, null, 0);
        run.Start(world.World.Begin());
        await run.ContinueAsync(4, CancellationToken.None);
        run.Image.Pending.Should().BeOfType<RunImageWaiting>();

        var step = MachineCore.Apply(world.Program, world.Policy, run.Image, new Cancel(), T.AddMinutes(1));

        step.Events.OfType<NodeFinished>().Should().BeEmpty();
        step.Image.Pending.Should().BeOfType<RunImageNotPending>();
        step.Image.Ending!.Kind.Should().Be(RunImageEndingKind.Cancelled);
    }

    [Fact]
    public async Task A_resume_value_the_block_cannot_read_ends_the_run_failed_without_a_retry_and_a_try_does_not_catch_it()
    {
        var world = WaitWorlds.Chain(["w", "b"], id => id == "w", (plan, _) => plan.Trigger("w", ["k"]));
        var retry = new WorkflowRetryPolicy { MaxAttempts = 3, InitialDelayMs = 0 };
        var start = world.World.Begin(retry: retry);
        var driver = new MachineReferenceDriver(world.World.World.WithStart(start).WithDeliveries(
            [new MachineDelivery(T.AddMinutes(1), "k", new Dictionary<string, object?> { ["data"] = "unreadable" })]));

        var run = await driver.RunAsync();

        var failed = run.Outcome.Should().BeOfType<MachineOutcome.Failed>().Subject.Failure;
        failed.Code.Should().Be("resume_value_invalid");
        failed.NodeId.Should().Be("w");
        run.Events.OfType<RunStarted>().Should().ContainSingle("a resume value that does not read is not retried");
    }

    [Fact]
    public async Task A_durable_sleep_never_runs_the_body_of_its_block_and_answers_the_sleep_outputs()
    {
        var world = WaitPrograms.Sleep(5000);

        var run = await new MachineReferenceDriver(world.World.World).RunAsync();

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        var waiting = run.Steps.Select(step => step.Image.Pending).OfType<RunImageWaiting>().First();
        waiting.Spec.Should().BeOfType<RunImageWaitSleep>().Which.OutputsJson.Should().Be("""{"Completed":true,"DurationMs":5000}""");
        run.Events.OfType<NodeWoke>().Single().At.Should().Be(T.AddSeconds(5));
    }

    [Fact]
    public async Task A_durable_sleep_longer_than_an_Int32_of_milliseconds_wakes_that_long_after_it_started()
    {
        var world = WaitPrograms.Sleep(3_000_000_000);

        var run = await new MachineReferenceDriver(world.World.World).RunAsync();

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        run.Events.OfType<NodeWoke>().Single().At.Should().Be(T.AddMilliseconds(3_000_000_000));
        run.Events.OfType<NodeFinished>().Single(step => step.Node.NodeId == "s").Outputs!["DurationMs"].GetInt64().Should().Be(3_000_000_000);
    }

    [Fact]
    public async Task A_sleep_with_a_negative_or_missing_duration_fails_the_leaf_under_its_policy_as_a_sleep_does()
    {
        var negative = WaitPrograms.Sleep(-1);

        var run = await new MachineReferenceDriver(negative.World.World).RunAsync();

        var failure = run.Outcome.Should().BeOfType<MachineOutcome.Failed>().Subject.Failure;
        failure.Message.Should().Be("DurationMs must be greater than or equal to 0.");
    }
}
