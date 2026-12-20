using AwesomeAssertions;
using ReeveWorkflow.Machine.Tests.Support;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;
using static ReeveWorkflow.Machine.Tests.Core.ContainerPrograms;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineFaultedWakeTests
{
    private static readonly DateTimeOffset T = CoreWorld.Start;

    private static readonly DateTimeOffset Woke = T.AddHours(1);

    private static readonly MachineNodePath A = MachineNodePath.Of("a");

    private static readonly MachineNodePath W = MachineNodePath.Of("w");

    private static readonly MachineNodePath B = MachineNodePath.Of("b");

    private static readonly RunImageWaitTrigger Keys = new(["k"], null, null);

    private const string Defaults = """{"Out":"dflt","Outcome":"x","Data":""}""";

    private static readonly WorkflowRetryPolicy Retry = new() { MaxAttempts = 3, InitialDelayMs = 1000 };

    private static MachineLeafError Fault(bool retryable = false) =>
        new("block-failed", null, "the wake faults", "WorkflowResumedFaultException", null, retryable, false, true);

    private static MachineLeafError Later() => new("block-failed", null, "later", "InvalidOperationException", null, false, false, true);

    private static MachineStep Step(WaitWorld world, RunImage image, MachineInput input, DateTimeOffset at) =>
        MachineCore.Apply(world.Program, world.Policy, image, input, at);

    private static RunImage Apply(WaitWorld world, RunImage image, MachineInput input, DateTimeOffset at) => Step(world, image, input, at).Image;

    private static Task<MachineDriveResult> RunAsync(WaitWorld world) =>
        new MachineReferenceDriver(world.World.World.WithStart(world.World.Begin(retry: Retry)).WithDeliveries(
            [new MachineDelivery(T.AddMinutes(1), "k", new Dictionary<string, object?> { ["data"] = "fault" })])).RunAsync();

    private static RunImage WaitingAt(WaitWorld world, WorkflowRetryPolicy retry, int? timeoutSeconds = null)
    {
        var image = MachineCore.Start(world.Program, world.Policy, world.World.Begin(timeoutSeconds: timeoutSeconds, retry: retry), T).Image;
        image = Apply(world, image, new LeafStarted(A), T);
        image = Apply(world, image, new LeafCompleted(RunImageValues.Canonicalize(world.Program, A, new Dictionary<string, object?> { ["Out"] = "a(n)" }).Json, null), T);
        image = Apply(world, image, new LeafStarted(W), T);
        return Apply(world, image, new LeafWaits(Keys, Observed.Of(new Dictionary<string, object?> { ["In"] = "a(n)" })), T);
    }

    private static RunImage AtTheNextAttemptOfB(WaitWorld world, RunImage image, DateTimeOffset at)
    {
        var (reached, _) = AttemptSteps.Through(world.Program, world.Policy, image, at);
        MachineCore.Decide(world.Program, world.Policy, reached, (reached.Pending is RunImageRestarting restarting ? restarting.NotBefore : at)).Should().BeOfType<InvokeLeaf>().Which.Node.Should().Be(B);
        return reached;
    }

    private static void EveryAttemptBeginsAtItsStart(IReadOnlyList<MachineEvent> events)
    {
        foreach (var started in events.OfType<RunStarted>().Where(started => started.NotBefore is not null))
        {
            started.At.Should().BeOnOrAfter(started.NotBefore!.Value, $"attempt {started.Attempt} starts when its backoff is over");
            events.Where(machineEvent => machineEvent.Attempt == started.Attempt)
                .Should().NotBeEmpty().And.OnlyContain(machineEvent => machineEvent.At >= started.At, $"nothing of attempt {started.Attempt} happens before it starts");
        }
    }

    [Fact]
    public async Task A_faulted_wake_under_fail_workflow_replays_its_fault_and_records_the_step_with_the_park_inputs_on_every_attempt_without_running_or_parking_the_wait_again()
    {
        var world = WaitPrograms.Faulting(NodeErrorPolicy.FailWorkflow);

        var run = await RunAsync(world);

        run.Outcome.Should().BeOfType<Failed>();
        world.State.CallsOf("a").Should().Be(1);
        world.State.CallsOf("w").Should().Be(1, "the block never runs again");
        run.Events.OfType<NodeWaiting>().Should().ContainSingle("the wait never parks again");
        run.Events.OfType<RunStarted>().Should().HaveCount(3);
        var steps = run.Events.OfType<NodeFinished>().Where(step => step.Node.NodeId == "w").ToList();
        steps.Select(step => step.Attempt).Should().Equal(1, 2, 3);
        steps.Should().OnlyContain(step => step.Status == WorkflowExecutionStepStatus.Failed);
        steps.Select(step => step.Inputs!["In"].GetString()).Should().OnlyContain(input => input == "a(n)", "every attempt records the inputs the park observed");
        run.Events.OfType<NodeLogged>().Count(entry => entry.Level == LogEntryLevel.Error).Should().Be(3);
        run.Steps.Select(step => step.Image.Clock.SegmentFirstAttempt).Should().OnlyContain(first => first == 1, "a replay never resets the budget");
        run.Steps.Last().Image.Clock.Attempt.Should().Be(3);
        EveryAttemptBeginsAtItsStart(run.Events);
    }

    [Theory]
    [InlineData(NodeErrorPolicy.ContinueWithDefault, Defaults)]
    [InlineData(NodeErrorPolicy.EmitError, null)]
    public async Task A_faulted_wake_that_the_policy_completes_replays_that_outcome_on_every_attempt_when_a_later_node_fails(NodeErrorPolicy policy, string? defaults)
    {
        var world = WaitPrograms.Faulting(policy, defaults, "b");

        var run = await RunAsync(world);

        run.Outcome.Should().BeOfType<Completed>();
        world.State.CallsOf("w").Should().Be(1);
        world.State.CallsOf("a").Should().Be(1);
        world.State.CallsOf("b").Should().Be(2);
        run.Events.OfType<NodeWaiting>().Should().ContainSingle();
        run.Events.OfType<RunStarted>().Should().HaveCount(2);
        run.Events.OfType<NodeFinished>().Where(step => step.Node.NodeId == "w").Select(step => step.Attempt).Should().Equal(1, 2);
        EveryAttemptBeginsAtItsStart(run.Events);
    }

    [Fact]
    public async Task A_faulted_wake_under_skip_completes_the_node_as_skipped_and_the_block_does_not_run_again()
    {
        var world = WaitPrograms.Faulting(NodeErrorPolicy.Skip);

        var run = await RunAsync(world);

        run.Outcome.Should().BeOfType<Completed>();
        world.State.CallsOf("w").Should().Be(1);
        run.Events.OfType<NodeFinished>().Single(step => step.Node.NodeId == "w").Status.Should().Be(WorkflowExecutionStepStatus.Skipped);
    }

    [Fact]
    public void After_a_faulted_wake_nothing_of_the_next_attempt_happens_before_its_backoff_is_over()
    {
        var world = WaitPrograms.Faulting(NodeErrorPolicy.FailWorkflow);
        var failed = Step(world, WaitingAt(world, new WorkflowRetryPolicy { MaxAttempts = 2, InitialDelayMs = 60_000 }, 1), new LeafFailed(Fault(), null, AskedAt: Woke), Woke);
        var begins = Woke.AddMinutes(1);

        failed.Image.Pending.Should().BeOfType<RunImageRestarting>();
        AttemptSteps.NotBeforeOf(failed.Image).Should().Be(begins);
        failed.Events.Should().NotContain(machineEvent => machineEvent.Attempt == 2, "the next attempt starts when its backoff is over");
        failed.Image.Clock.Deadline.Should().BeNull("the next attempt has no deadline before it starts");
        MachineCore.Decide(world.Program, world.Policy, failed.Image, Woke.AddSeconds(30)).Should().Be(new Wait(new RunImageWaitUntil(begins, 0), MachineWaitKind.Attempt, begins));
        MachineCore.Decide(world.Program, world.Policy, failed.Image, begins).Should().Be(new Advance(new RunRestarted()));
        ((Action)(() => Step(world, failed.Image, new RunRestarted(), begins.AddTicks(-1))))
            .Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.AttemptNotDue);
        ((Action)(() => Step(world, failed.Image, new RunDeadlineReached(), begins.AddMinutes(5))))
            .Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.DeadlineNotDue, "the attempt's deadline does not run before it begins");
        ((Action)(() => Step(world, failed.Image, new LeafStarted(B), begins)))
            .Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.InputNotExpected);
    }

    [Fact]
    public void An_image_waiting_for_its_next_attempt_that_has_moved_on_or_holds_leaf_state_is_refused()
    {
        var world = WaitPrograms.Faulting(NodeErrorPolicy.FailWorkflow);
        var restarting = Step(world, WaitingAt(world, Retry), new LeafFailed(Fault(), null, AskedAt: Woke), Woke).Image;
        var begins = AttemptSteps.NotBeforeOf(restarting);
        RunImage[] flawed =
        [
            restarting with { Ip = restarting.Ip + 1 },
            restarting with { LeafStates = [new RunImageLeafState(RunImageNodePath.Of(W), 1, null, null, Woke)] },
        ];

        MachineCore.Decide(world.Program, world.Policy, restarting, begins).Should().Be(new Advance(new RunRestarted()));
        foreach (var image in flawed)
            ((Action)(() => MachineCore.Decide(world.Program, world.Policy, image, begins)))
                .Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.ImagePendingMismatch);
    }

    [Fact]
    public void A_cancel_during_the_backoff_after_a_faulted_wake_ends_the_run_cancelled_without_replaying_the_fault()
    {
        var world = WaitPrograms.Faulting(NodeErrorPolicy.FailWorkflow);
        var failed = Step(world, WaitingAt(world, new WorkflowRetryPolicy { MaxAttempts = 3, InitialDelayMs = 60_000 }), new LeafFailed(Fault(), null, AskedAt: Woke), Woke);

        var cancelled = Step(world, failed.Image, new Cancel(), Woke.AddSeconds(30));

        cancelled.Image.Ending!.Kind.Should().Be(RunImageEndingKind.Cancelled);
        cancelled.Events.OfType<NodeFinished>().Should().BeEmpty();
        cancelled.Events.OfType<RunFinished>().Should().ContainSingle().Which.Should().Match<RunFinished>(
            finished => finished.Attempt == 2 && finished.Status == WorkflowExecutionStatus.Cancelled && !finished.WillRetry);
    }

    [Fact]
    public void The_run_deadline_of_a_replayed_attempt_counts_from_the_attempt_start_and_a_cancel_in_it_ends_the_run_cancelled()
    {
        var world = WaitPrograms.Faulting(NodeErrorPolicy.ContinueWithDefault, Defaults, "b");
        var woken = Apply(world, WaitingAt(world, new WorkflowRetryPolicy { MaxAttempts = 2, InitialDelayMs = 1000 }, 600), new LeafFailed(Fault(), null, AskedAt: Woke), Woke);
        var first = AtTheNextAttemptOfB(world, woken, Woke);
        first = Apply(world, first, new LeafStarted(B), Woke);
        var failedAt = Woke.AddSeconds(1);
        var restarting = Apply(world, first, new LeafFailed(Later(), null), failedAt);
        var begins = AttemptSteps.NotBeforeOf(restarting);
        var replayed = AtTheNextAttemptOfB(world, restarting, failedAt);
        replayed = Apply(world, replayed, new LeafStarted(B), begins);

        begins.Should().Be(failedAt.AddSeconds(1));
        replayed.Clock.Deadline.Should().Be(begins.AddSeconds(600));
        ((Action)(() => Step(world, replayed, new RunDeadlineReached(), failedAt.AddSeconds(600))))
            .Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.DeadlineNotDue);
        MachineCore.Decide(world.Program, world.Policy, replayed, begins.AddSeconds(600)).Should().Be(new Advance(new RunDeadlineReached()));
        Apply(world, replayed, new RunDeadlineReached(), begins.AddSeconds(600)).Ending!.Kind.Should().Be(RunImageEndingKind.TimedOut);
        Apply(world, replayed, new Cancel(), begins.AddSeconds(5)).Ending!.Kind.Should().Be(RunImageEndingKind.Cancelled);
    }

    internal static async Task<(RunImage Image, MachineNodePath Leaf)> ToTheWaitIn(WaitWorld world, RunImage image, DateTimeOffset at, string wait)
    {
        while (true)
        {
            switch (MachineCore.Decide(world.Program, world.Policy, image, at))
            {
                case Wait { Kind: MachineWaitKind.Attempt, WakeAt: { } begins }:
                    at = begins;
                    break;
                case Advance advance:
                    image = Apply(world, image, advance.Input, at);
                    break;
                case InvokeLeaf invoke when invoke.Node.NodeId == wait:
                    return (image, invoke.Node);
                case InvokeLeaf invoke:
                    image = Apply(world, image, new LeafStarted(invoke.Node), at);
                    image = Apply(world, image, await MachineReferenceDriver.RunLeafAsync(world.World.World, world.World.Process, image, invoke), at);
                    break;
                default:
                    throw new InvalidOperationException("the run does not reach the wait");
            }
        }
    }

    [Fact]
    public async Task A_container_after_a_replayed_wake_takes_its_window_from_the_start_of_the_attempt()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T);
        var state = new RecordingLedger();
        var plan = new WaitPlan().Trigger("w", ["k"]).Trigger("v", ["k2"]);
        var wait = Node("w", WaitBlock.DefaultTypeId);
        wait.ErrorPolicy = new NodeErrorConfig(NodeErrorPolicy.ContinueWithDefault, Defaults);
        var loop = Box("f", "ForLoop", [("To", 1), ("timeoutSeconds", 60)], Body(Canvas([Node("v", WaitBlock.DefaultTypeId)], Edge("e0", "bin", "v"))));
        var world = new WaitWorld(CoreWorld.Custom(
            Graph([StartNode(), wait, loop, Output()], [Edge("e0", "start", "w", ("Name", "In")), Edge("e1", "w", "f"), Edge("o1", "f", "out", ("Iterations", "Count"))]),
            Out(("Count", PortValueType.Int)), state, [new WaitBlock(state, plan, clock)], clock: clock), plan, clock);
        var image = MachineCore.Start(world.Program, world.Policy, world.World.Begin(retry: new WorkflowRetryPolicy { MaxAttempts = 2, InitialDelayMs = 5000 }), T).Image;
        image = Apply(world, image, new LeafStarted(W), T);
        image = Apply(world, image, new LeafWaits(Keys, null), T);
        image = Apply(world, image, new LeafFailed(Fault(), null, AskedAt: Woke), Woke);

        var (first, body) = await ToTheWaitIn(world, image, Woke, "v");
        var firstWindow = first.Frames.OfType<RunImageRegionFrame>().Single();
        var failedAt = Woke.AddSeconds(10);
        var restarting = Apply(world, Apply(world, first, new LeafStarted(body), Woke), new LeafFailed(Later(), null), failedAt);
        var (second, _) = await ToTheWaitIn(world, restarting, failedAt, "v");
        var secondWindow = second.Frames.OfType<RunImageRegionFrame>().Single();

        firstWindow.StartedAt.Should().Be(Woke);
        firstWindow.Deadline.Should().Be(Woke.AddSeconds(60));
        AttemptSteps.NotBeforeOf(restarting).Should().Be(failedAt.AddSeconds(5));
        secondWindow.StartedAt.Should().Be(failedAt.AddSeconds(5));
        secondWindow.Deadline.Should().Be(failedAt.AddSeconds(65));
    }

    [Fact]
    public void A_failure_that_answers_the_timeout_is_refused_before_the_timeout_and_on_a_wait_without_one()
    {
        var timed = WaitWorlds.Chain(["w"], _ => true, (plan, _) => plan.Trigger("w", ["k"], TimeSpan.FromSeconds(30)));
        var image = MachineCore.Start(timed.Program, timed.Policy, timed.World.Begin(), T).Image;
        image = Apply(timed, image, new LeafStarted(W), T);
        image = Apply(timed, image, new LeafWaits(new RunImageWaitTrigger(["k"], null, TimeSpan.FromSeconds(30)), null), T);
        var untimed = WaitWorlds.Chain(["w"], _ => true, (plan, _) => plan.Trigger("w", ["k"]));
        var open = MachineCore.Start(untimed.Program, untimed.Policy, untimed.World.Begin(), T).Image;
        open = Apply(untimed, open, new LeafStarted(W), T);
        open = Apply(untimed, open, new LeafWaits(Keys, null), T);

        ((Action)(() => Step(timed, image, new LeafFailed(Fault(), null, MachineDue.TimedOut, AskedAt: T.AddSeconds(29)), T.AddSeconds(29))))
            .Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.WaitNotDue);
        ((Action)(() => Step(untimed, open, new LeafFailed(Fault(), null, MachineDue.TimedOut, AskedAt: T.AddHours(1)), T.AddHours(1))))
            .Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.InputNotExpected);
        Step(timed, image, new LeafFailed(Fault(), null, MachineDue.TimedOut, AskedAt: T.AddSeconds(30)), T.AddSeconds(30)).Events.OfType<NodeFinished>().Should().ContainSingle();
    }

    [Fact]
    public void A_failure_a_wake_never_answers_with_is_refused_on_a_waiting_leaf()
    {
        var world = WaitWorlds.Chain(["w"], _ => true, (plan, _) => plan.Trigger("w", ["k"]));
        var image = MachineCore.Start(world.Program, world.Policy, world.World.Begin(), T).Image;
        image = Apply(world, image, new LeafStarted(W), T);
        image = Apply(world, image, new LeafWaits(Keys, null), T);

        ((Action)(() => Step(world, image, new LeafFailed(Fault(retryable: true), null, AskedAt: Woke), Woke)))
            .Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.InputNotExpected);
    }

    [Fact]
    public async Task The_runner_refuses_to_answer_a_timeout_that_is_not_due_or_that_the_wait_does_not_have()
    {
        var timed = WaitWorlds.Trigger(TimeSpan.FromSeconds(60), "w");
        var image = MachineCore.Start(timed.Program, timed.Policy, timed.World.Begin(), T).Image;
        image = Apply(timed, image, new LeafStarted(W), T);
        image = Apply(timed, image, new LeafWaits(new RunImageWaitTrigger(["k"], null, TimeSpan.FromSeconds(60)), null), T);
        var untimed = WaitWorlds.Trigger(null, "w");
        var open = MachineCore.Start(untimed.Program, untimed.Policy, untimed.World.Begin(), T).Image;
        open = Apply(untimed, open, new LeafStarted(W), T);
        open = Apply(untimed, open, new LeafWaits(Keys, null), T);
        timed.Clock.Advance(TimeSpan.FromSeconds(59));
        untimed.Clock.Advance(TimeSpan.FromHours(1));

        var early = () => timed.World.Runner.ResumeAsync(timed.Program, image, MachineDue.TimedOut, timed.World.Process.Services, CancellationToken.None);
        var none = () => untimed.World.Runner.ResumeAsync(untimed.Program, open, MachineDue.TimedOut, untimed.World.Process.Services, CancellationToken.None);

        (await early.Should().ThrowAsync<MachineStepException>()).Which.Code.Should().Be(MachineRules.WaitNotDue);
        (await none.Should().ThrowAsync<MachineStepException>()).Which.Code.Should().Be(MachineRules.InputNotExpected);
        timed.Clock.Advance(TimeSpan.FromSeconds(1));
        (await timed.World.Runner.ResumeAsync(timed.Program, image, MachineDue.TimedOut, timed.World.Process.Services, CancellationToken.None))
            .Should().BeOfType<WaitTimedOut>();
    }
}
