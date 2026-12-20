using AwesomeAssertions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using static ReeveWorkflow.Machine.Tests.Core.CoreWorld;

using ReeveWorkflow.Machine.Testing;
namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineCoreRunTests
{
    private static readonly MachineNodePath A = MachineNodePath.Of("a");

    private static RunImage Running(CoreWorld world, RunImage image, MachineNodePath leaf, DateTimeOffset now) =>
        MachineCore.Apply(world.Program, world.Policy, image, new LeafStarted(leaf), now).Image;

    [Fact]
    public async Task The_deadline_between_two_leaves_ends_the_run_timed_out_and_is_never_retried()
    {
        var world = Chain(["a", "b"]);
        var retry = new WorkflowRetryPolicy { MaxAttempts = 3, InitialDelayMs = 10 };
        var image = MachineCore.Start(world.Linked, world.Policy, world.Begin(timeoutSeconds: 10, retry: retry), Start).Image;
        image = Running(world, image, A, Start);
        var completed = await MachineReferenceDriver.RunLeafAsync(world.World, world.Process, image, (InvokeLeaf)MachineCore.Decide(world.Program, world.Policy, image, Start));
        image = MachineCore.Apply(world.Program, world.Policy, image, completed, Start).Image;
        var late = Start.AddSeconds(11);

        var action = MachineCore.Decide(world.Program, world.Policy, image, late);
        var step = MachineCore.Apply(world.Program, world.Policy, image, ((Advance)action).Input, late);

        action.Should().Be(new Advance(new RunDeadlineReached()));
        step.Events.Should().ContainSingle().Which.Should().Be(new RunFinished(
            late, 1, WorkflowExecutionStatus.TimedOut, "Workflow execution timed out after 10 seconds.", null, null, false, null));
        MachineCore.Decide(world.Program, world.Policy, step.Image, late).Should().Be(new Finished(new MachineOutcome.TimedOut(10)));
        step.Image.LiveValues.Should().BeEmpty();
    }

    [Fact]
    public async Task The_deadline_in_the_middle_of_a_leaf_times_the_run_out_with_no_node_step()
    {
        var world = Chain(["a", "b"]);
        world.State.Hang("a");

        var machine = await new MachineReferenceDriver(world.World).RunAsync(world.Begin(timeoutSeconds: 10));

        machine.Outcome.Should().Be(new MachineOutcome.TimedOut(10));
        machine.Events.OfType<NodeFinished>().Should().BeEmpty();
        machine.Events.OfType<RunStarted>().Should().ContainSingle();
        world.State.CallsOf("b").Should().Be(0);
    }

    [Fact]
    public async Task A_leaf_gets_the_time_left_to_the_deadline_when_that_is_shorter_and_its_own_timeout_when_that_is()
    {
        var world = Chain(["a"], node => Configure(node, ("timeoutSeconds", 5)));
        world.State.Hang("a");

        var machine = await new MachineReferenceDriver(world.World).RunAsync(world.Begin(timeoutSeconds: 100));

        machine.Outcome.Should().BeOfType<MachineOutcome.Failed>().Which.Failure.NodeId.Should().Be("a");
    }

    [Fact]
    public async Task The_deadline_during_a_retry_backoff_ends_the_run_at_the_deadline()
    {
        var world = Chain(["a"], node => Configure(node, ("retryCount", 1), ("retryBackoffSeconds", 20)));
        world.State.Throw("a", _ => new HttpRequestException("net"));

        var machine = await new MachineReferenceDriver(world.World).RunAsync(world.Begin(timeoutSeconds: 10));

        machine.Outcome.Should().Be(new MachineOutcome.TimedOut(10));
        world.Clock.GetUtcNow().Should().Be(Start.AddSeconds(10));
        world.State.CallsOf("a").Should().Be(1);
    }

    [Fact]
    public void A_leaf_that_finishes_the_run_after_the_deadline_still_completes_it()
    {
        var world = Chain(["a"]);
        var image = Running(world, MachineCore.Start(world.Linked, world.Policy, world.Begin(timeoutSeconds: 10), Start).Image, A, Start);
        var outputs = RunImageValues.Canonicalize(world.Program, A, new Dictionary<string, object?> { ["Out"] = "done" });

        var step = MachineCore.Apply(world.Program, world.Policy, image, new LeafCompleted(outputs.Json, null), Start.AddSeconds(11));

        MachineCore.Decide(world.Program, world.Policy, step.Image, Start.AddSeconds(11)).Should().BeOfType<Finished>()
            .Which.Outcome.Should().BeOfType<MachineOutcome.Completed>().Which.Outputs["Result"].GetString().Should().Be("done");
    }

    [Fact]
    public void A_failure_after_the_deadline_is_a_timeout_not_a_node_failure()
    {
        var world = Chain(["a"]);
        var image = Running(world, MachineCore.Start(world.Linked, world.Policy, world.Begin(timeoutSeconds: 10), Start).Image, A, Start);
        var error = new MachineLeafError("block-failed", null, "boom", "InvalidOperationException", null, false, false, true);

        var step = MachineCore.Apply(world.Program, world.Policy, image, new LeafFailed(error, null), Start.AddSeconds(10));

        step.Events.Should().ContainSingle().Which.Should().BeOfType<RunFinished>().Which.Status.Should().Be(WorkflowExecutionStatus.TimedOut);
    }

    [Fact]
    public async Task A_failed_attempt_restarts_the_run_after_the_shared_backoff_with_a_fresh_deadline()
    {
        var retry = new WorkflowRetryPolicy { MaxAttempts = 3, InitialDelayMs = 1000, BackoffStrategy = "exponential" };
        var world = Chain(["a", "b"]);
        world.State.Throw("b", _ => new InvalidOperationException("boom"));

        var machine = await new MachineReferenceDriver(world.World).RunAsync(world.Begin(timeoutSeconds: 60, retry: retry));

        var second = TimeSpan.FromMilliseconds(WorkflowRunAttempt.BackoffDelayMs(retry, 2));
        var third = TimeSpan.FromMilliseconds(WorkflowRunAttempt.BackoffDelayMs(retry, 3));
        machine.Outcome.Should().BeOfType<MachineOutcome.Failed>().Which.Failure.Message.Should().Be("boom");
        world.State.CallsOf("a").Should().Be(3);
        world.State.CallsOf("b").Should().Be(3);
        machine.Events.OfType<RunFinished>().Select(finished => (finished.Attempt, finished.WillRetry, finished.NextAttemptNotBefore)).Should().Equal(
            (1, true, (DateTimeOffset?)Start + second),
            (2, true, Start + second + third),
            (3, false, null));
        machine.Events.OfType<RunStarted>().Select(started => (started.Attempt, started.Deadline)).Should().Equal(
            (1, (DateTimeOffset?)Start.AddSeconds(60)),
            (2, Start + second + TimeSpan.FromSeconds(60)),
            (3, Start + second + third + TimeSpan.FromSeconds(60)));
    }

    [Fact]
    public void A_restart_forgets_everything_the_failed_attempt_knew()
    {
        var retry = new WorkflowRetryPolicy { MaxAttempts = 2, InitialDelayMs = 500 };
        var world = Chain(["a", "b"]);
        var image = MachineCore.Start(world.Linked, world.Policy, world.Begin(retry: retry), Start).Image;
        image = Running(world, image, A, Start);
        image = MachineCore.Apply(world.Program, world.Policy, image,
            new LeafCompleted(RunImageValues.Canonicalize(world.Program, A, new Dictionary<string, object?> { ["Out"] = "x" }).Json, null), Start).Image;
        var b = MachineNodePath.Of("b");
        image = Running(world, image, b, Start);
        var error = new MachineLeafError("block-failed", null, "boom", "InvalidOperationException", null, false, false, true);

        var restarted = MachineCore.Apply(world.Program, world.Policy, image, new LeafFailed(error, null), Start.AddSeconds(3)).Image;

        restarted.Ip.Should().Be(0);
        restarted.LiveValues.Should().BeEmpty();
        restarted.LeafStates.Should().BeEmpty();
        restarted.Skipped.Should().BeEmpty();
        restarted.Pending.Should().BeOfType<RunImageRestarting>().Which.Failure.Message.Should().Be("boom");
        restarted.Clock.Attempt.Should().Be(1, "the next attempt has not begun");
        var begins = Start.AddSeconds(3).AddMilliseconds(WorkflowRunAttempt.BackoffDelayMs(retry, 2));
        AttemptSteps.NotBeforeOf(restarted).Should().Be(begins);
        MachineCore.Decide(world.Program, world.Policy, restarted, Start.AddSeconds(3)).Should().BeOfType<Wait>()
            .Which.Kind.Should().Be(MachineWaitKind.Attempt);
        MachineCore.Decide(world.Program, world.Policy, restarted, begins).Should().Be(new Advance(new RunRestarted()));
        var begun = MachineCore.Apply(world.Program, world.Policy, restarted, new RunRestarted(), begins).Image;
        begun.Pending.Should().BeOfType<RunImageNotPending>();
        begun.Clock.Attempt.Should().Be(2);
        MachineCore.Decide(world.Program, world.Policy, begun, begins).Should().BeOfType<InvokeLeaf>().Which.Node.Should().Be(A);
    }

    [Fact]
    public async Task A_run_timed_out_is_not_attempted_again()
    {
        var retry = new WorkflowRetryPolicy { MaxAttempts = 3, InitialDelayMs = 10 };
        var world = Chain(["a"]);
        world.State.Hang("a");

        var machine = await new MachineReferenceDriver(world.World).RunAsync(world.Begin(timeoutSeconds: 10, retry: retry));

        machine.Outcome.Should().Be(new MachineOutcome.TimedOut(10));
        machine.Events.OfType<RunStarted>().Should().ContainSingle();
    }

    [Fact]
    public void Cancel_ends_a_run_from_every_state_and_is_idempotent_once_it_has_ended()
    {
        var world = WaitWorlds.Trigger(TimeSpan.FromSeconds(30));
        var between = MachineCore.Start(world.Linked, world.Policy, world.World.Begin(), Start).Image;
        var running = Running(world.World, between, A, Start);
        var waiting = MachineCore.Apply(world.Program, world.Policy, running, new LeafWaits(new RunImageWaitTrigger(["k"], null, null), null), Start).Image;

        foreach (var image in new[] { between, running, waiting })
        {
            var step = MachineCore.Apply(world.Program, world.Policy, image, new Cancel(), Start.AddSeconds(1));
            step.Events.Should().ContainSingle().Which.Should().Be(new RunFinished(
                Start.AddSeconds(1), 1, WorkflowExecutionStatus.Cancelled, "Workflow execution was cancelled.", null, null, false, null));
            MachineCore.Decide(world.Program, world.Policy, step.Image, Start.AddSeconds(1)).Should().Be(new Finished(new MachineOutcome.Cancelled()));
            var again = MachineCore.Apply(world.Program, world.Policy, step.Image, new Cancel(), Start.AddSeconds(2));
            RunImageSerializer.Serialize(again.Image).Utf8Json.Should().Equal(RunImageSerializer.Serialize(step.Image).Utf8Json);
            again.Events.Should().BeEmpty();
        }
    }

    [Fact]
    public void A_leaf_wait_is_held_until_woken_and_a_timeout_completes_the_node_with_the_outputs_of_a_timed_out_wait()
    {
        var world = WaitWorlds.Trigger(TimeSpan.FromSeconds(30));
        var running = Running(world.World, MachineCore.Start(world.Linked, world.Policy, world.World.Begin(), Start).Image, A, Start);
        var waiting = MachineCore.Apply(world.Program, world.Policy, running,
            new LeafWaits(new RunImageWaitTrigger(["k"], null, TimeSpan.FromSeconds(30)), null), Start).Image;
        var outputs = RunImageValues.Canonicalize(world.Program, A, new Dictionary<string, object?> { ["Out"] = "late", ["Outcome"] = "timed_out" });

        var wait = MachineCore.Decide(world.Program, world.Policy, waiting, Start.AddSeconds(5)).Should().BeOfType<Wait>().Subject;
        var due = MachineCore.Decide(world.Program, world.Policy, waiting, Start.AddSeconds(30));
        var timedOut = MachineCore.Apply(world.Program, world.Policy, waiting, new WaitTimedOut(outputs.Json), Start.AddSeconds(30));
        var woken = MachineCore.Apply(world.Program, world.Policy, waiting, new Woken(outputs.Json, MachineWakeCause.Trigger, Start.AddSeconds(5)), Start.AddSeconds(5));
        var late = () => MachineCore.Apply(world.Program, world.Policy, waiting, new Woken(outputs.Json, MachineWakeCause.Trigger, Start.AddSeconds(30)), Start.AddSeconds(30));

        wait.Kind.Should().Be(MachineWaitKind.Leaf);
        wait.WakeAt.Should().Be(Start.AddSeconds(30));
        due.Should().Be(new ResumeLeaf(A, WaitBlock.DefaultTypeId, MachineDue.TimedOut));
        timedOut.Events.OfType<NodeFinished>().Single().Status.Should().Be(WorkflowExecutionStepStatus.Succeeded);
        timedOut.Events.OfType<NodeWoke>().Single().Cause.Should().Be(MachineWakeCause.Timeout);
        woken.Events.OfType<NodeWoke>().Single().Cause.Should().Be(MachineWakeCause.Trigger);
        late.Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.WaitAlreadyTimedOut);
        MachineCore.Decide(world.Program, world.Policy, woken.Image, Start.AddSeconds(5)).Should().BeOfType<Finished>()
            .Which.Outcome.Should().BeOfType<MachineOutcome.Completed>();
    }
}
