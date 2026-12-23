using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;
using static ReeveWorkflow.Machine.Tests.Core.ContainerPrograms;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineAttemptBackoffTests
{
    private static readonly DateTimeOffset T = CoreWorld.Start;

    private static readonly MachineNodePath A = MachineNodePath.Of("a");

    private static readonly MachineNodePath W = MachineNodePath.Of("w");

    private static readonly IReadOnlyDictionary<string, object?> Parameters = new Dictionary<string, object?> { ["Name"] = "n" };

    private static readonly WorkflowRetryPolicy LongBackoff = new() { MaxAttempts = 2, InitialDelayMs = 600_000 };

    private static WaitWorld Failing()
    {
        var world = WaitWorlds.Chain(["a", "b"], _ => false);
        world.State.Throw("a", _ => new InvalidOperationException("boom"));
        return world;
    }

    private static async Task<MachineStep> FailedFirstAttemptAsync(WaitWorld world, int? timeoutSeconds = null)
    {
        var begun = MachineCore.Start(world.Linked, world.Policy, world.World.Begin(timeoutSeconds: timeoutSeconds, retry: LongBackoff), T);
        var image = begun.Image;
        var invoke = MachineCore.Decide(world.Program, world.Policy, image, T).Should().BeOfType<InvokeLeaf>().Subject;
        image = MachineCore.Apply(world.Program, world.Policy, image, new LeafStarted(A), T).Image;
        var answer = await MachineReferenceDriver.RunLeafAsync(world.World.World, world.World.Process, image, invoke);
        var failed = MachineCore.Apply(world.Program, world.Policy, image, answer, T);
        return failed with { Events = [.. begun.Events, .. failed.Events] };
    }

    [Theory]
    [InlineData("exponential", 2000)]
    [InlineData("Exponential", 2000)]
    [InlineData("fixed", 1000)]
    public async Task The_backoff_strategy_of_the_run_retry_survives_the_image_and_sets_when_the_next_attempt_may_begin(string strategy, int delayMs)
    {
        var world = Failing();
        var retry = new WorkflowRetryPolicy { MaxAttempts = 2, InitialDelayMs = 1000, BackoffStrategy = strategy };
        var image = MachineCore.Start(world.Linked, world.Policy, world.World.Begin(retry: retry), T).Image;
        image = RunImageSerializer.Deserialize(RunImageSerializer.Serialize(image).Utf8Json);
        var invoke = MachineCore.Decide(world.Program, world.Policy, image, T).Should().BeOfType<InvokeLeaf>().Subject;
        image = MachineCore.Apply(world.Program, world.Policy, image, new LeafStarted(A), T).Image;
        var answer = await MachineReferenceDriver.RunLeafAsync(world.World.World, world.World.Process, image, invoke);

        var failed = MachineCore.Apply(world.Program, world.Policy, image, answer, T);

        failed.Image.Pending.Should().BeOfType<RunImageRestarting>().Which.NotBefore.Should().Be(T.AddMilliseconds(delayMs));
    }

    [Fact]
    public async Task A_cancel_during_the_backoff_of_a_run_that_never_parked_ends_it_as_its_failed_attempt_ended()
    {
        var machineWorld = Failing();
        var failed = await FailedFirstAttemptAsync(machineWorld);
        var cancelled = MachineCore.Apply(machineWorld.Program, machineWorld.Policy, failed.Image, new Cancel(), T.AddSeconds(30));
        var events = failed.Events.Concat(cancelled.Events).ToList();
        cancelled.Image.Ending.Should().Be(new RunImageEnding(RunImageEndingKind.Failed, cancelled.Image.Ending!.Failure));
        cancelled.Image.Ending.Failure!.Message.Should().Be("boom");
        cancelled.Image.Clock.Attempt.Should().Be(1);
        MachineCore.Decide(machineWorld.Program, machineWorld.Policy, cancelled.Image, T.AddSeconds(30)).Should().BeOfType<Finished>()
            .Which.Outcome.Should().BeOfType<MachineOutcome.Failed>();
        events.OfType<RunStarted>().Should().ContainSingle("the attempt the cancel came before never began");
        cancelled.Events.Should().BeEmpty("the failed attempt has already ended");
        MachineHistory.Steps(events, 1).Should().Equal(
            """a|script|Failed|boom|{"blockTypeId":"script","caughtBy":null,"message":"boom","nodeId":"a","policy":"FailWorkflow","timestampUtc":"2026-12-17T10:30:00\u002B00:00","type":"InvalidOperationException"}|{"In":"n"}|-""");
    }

    [Fact]
    public async Task A_cancel_during_the_backoff_after_a_faulted_wake_ends_the_resumed_attempt_cancelled()
    {
        var machineWorld = WaitPrograms.Faulting(NodeErrorPolicy.FailWorkflow);
        var image = MachineCore.Start(machineWorld.Linked, machineWorld.Policy, machineWorld.World.Begin(timeoutSeconds: 600, retry: LongBackoff), T).Image;
        image = MachineCore.Apply(machineWorld.Program, machineWorld.Policy, image, new LeafStarted(A), T).Image;
        image = MachineCore.Apply(machineWorld.Program, machineWorld.Policy, image,
            new LeafCompleted(RunImageValues.Canonicalize(machineWorld.Program, A, new Dictionary<string, object?> { ["Out"] = "a(n)" }).Json, null), T).Image;
        image = MachineCore.Apply(machineWorld.Program, machineWorld.Policy, image, new LeafStarted(W), T).Image;
        image = MachineCore.Apply(machineWorld.Program, machineWorld.Policy, image, new LeafWaits(new RunImageWaitTrigger(["k"], null, null), null), T).Image;
        var woke = T.AddMinutes(1);
        var faulted = MachineCore.Apply(machineWorld.Program, machineWorld.Policy, image,
            new WakeFailed(new MachineLeafError("block-failed", null, "the wake faults", "WorkflowResumedFaultException", null, false, false, true), woke, null), woke);
        var cancelled = MachineCore.Apply(machineWorld.Program, machineWorld.Policy, faulted.Image, new Cancel(), woke.AddSeconds(30));
        var finished = cancelled.Events.OfType<RunFinished>().Should().ContainSingle().Subject;
        cancelled.Image.Ending!.Kind.Should().Be(RunImageEndingKind.Cancelled);
        finished.Status.Should().Be(WorkflowExecutionStatus.Cancelled);
        finished.Message.Should().Be("Workflow execution was cancelled.");
        cancelled.Image.Clock.Attempt.Should().Be(2);
        finished.Attempt.Should().Be(2);
        MachineHistory.Steps(cancelled.Events, 2).Should().BeEmpty();
        MachineHistory.Log(cancelled.Events, 2).Should().BeEmpty();
        cancelled.Events.OfType<RunStarted>().Should().ContainSingle().Which.Should().Match<RunStarted>(
            begun => begun.Attempt == 2 && begun.Deadline == null, "no run timeout is armed for an attempt cancelled before it begins");
        cancelled.Events.OfType<NodeFinished>().Should().BeEmpty("the fault is not replayed before the attempt begins");
    }

    private static CoreWorld ThrowingAfterTheCancel(CancellationTokenSource caller)
    {
        var world = CoreWorld.Chain(["a", "b", "c"], cancellation: caller.Token);
        world.State.Behaviours["b"] = _ =>
        {
            caller.Cancel();
            throw new InvalidOperationException("thrown after the cancel");
        };
        return world;
    }

    [Fact]
    public async Task A_caller_cancel_while_a_leaf_runs_ends_the_run_cancelled_even_when_the_block_then_throws_and_the_run_may_retry()
    {
        using var caller = new CancellationTokenSource();
        var world = ThrowingAfterTheCancel(caller);

        var driven = await new MachineReferenceDriver(world.World.WithStart(world.Begin(retry: LongBackoff))).RunAsync();

        driven.Outcome.Should().BeOfType<MachineOutcome.Cancelled>();
        driven.Image.Clock.Attempt.Should().Be(1);
        driven.Events.OfType<RunFinished>().Should().ContainSingle().Which.Should().Match<RunFinished>(
            finished => finished.Status == WorkflowExecutionStatus.Cancelled && !finished.WillRetry);
        world.State.CallsOf("c").Should().Be(0);
    }

    [Fact]
    public async Task A_caller_cancel_while_a_leaf_runs_and_the_block_then_throws_a_failure_its_policy_leaves_to_the_run_records_no_step_for_that_node()
    {
        using var caller = new CancellationTokenSource();
        var world = ThrowingAfterTheCancel(caller);

        var driven = await new MachineReferenceDriver(world.World.WithStart(world.Begin(retry: LongBackoff))).RunAsync();

        var finished = driven.Events.OfType<RunFinished>().Should().ContainSingle().Subject;
        finished.Status.Should().Be(WorkflowExecutionStatus.Cancelled);
        finished.Message.Should().Be("Workflow execution was cancelled.");
        MachineHistory.Steps(driven.Events, 1).Should().Equal("""a|script|Succeeded||-|{"In":"n"}|{"Extra":"x","Out":"a(n)"}""");
        MachineHistory.Log(driven.Events, 1).Should().BeEmpty();
    }

    [Fact]
    public async Task No_run_deadline_is_enforced_during_the_backoff_of_a_run_that_never_parked_and_the_next_attempt_gets_its_own()
    {
        var world = Failing();
        var failed = await FailedFirstAttemptAsync(world, timeoutSeconds: 10);
        var begins = AttemptSteps.NotBeforeOf(failed.Image);

        failed.Image.Clock.Deadline.Should().BeNull();
        ((Action)(() => MachineCore.Apply(world.Program, world.Policy, failed.Image, new RunDeadlineReached(), T.AddMinutes(5))))
            .Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.DeadlineNotDue);
        MachineCore.Decide(world.Program, world.Policy, failed.Image, T.AddMinutes(5)).Should().Be(new Wait(null, MachineWaitKind.Attempt, begins));
        var begun = AttemptSteps.Begin(world.Program, world.Policy, failed.Image);
        begun.Image.Clock.Deadline.Should().Be(begins.AddSeconds(10));
        begun.Events.OfType<RunStarted>().Should().ContainSingle().Which.Should().Be(
            new RunStarted(begins, 2, begun.Image.ExecutionId, begun.Image.WorkflowId, begun.Image.RootVersionId, null, [], begun.Image.Clock.StartedAt, begins.AddSeconds(10), begins));
    }

    [Fact]
    public async Task An_attempt_that_begins_late_takes_its_run_deadline_and_the_windows_of_its_restored_regions_from_when_it_begins()
    {
        var (world, restarting, c) = await RestartingAfterAWakeInsideATimedLoopAsync();
        var late = AttemptSteps.NotBeforeOf(restarting).AddMinutes(10);

        var begun = MachineCore.Apply(world.Program, world.Policy, restarting, new RunRestarted(), late);

        restarting.Pending.Should().BeOfType<RunImageRestarting>();
        begun.Image.Clock.Deadline.Should().Be(late.AddSeconds(600));
        begun.Image.Frames.OfType<RunImageRegionFrame>().Single().Deadline.Should().Be(late.AddSeconds(60));
        begun.Events.OfType<RunStarted>().Single().At.Should().Be(late);
        MachineCore.Decide(world.Program, world.Policy, begun.Image, late).Should().BeOfType<InvokeLeaf>().Which.Node.Should().Be(c);
    }

    [Fact]
    public async Task A_region_deadline_that_passes_during_the_backoff_after_a_wake_is_refused_and_the_attempt_gets_a_fresh_window()
    {
        var (world, restarting, c) = await RestartingAfterAWakeInsideATimedLoopAsync();
        var held = restarting.Frames.OfType<RunImageRegionFrame>().Single();
        var notBefore = AttemptSteps.NotBeforeOf(restarting);
        var past = (held.Deadline!.Value > notBefore ? held.Deadline.Value : notBefore).AddMinutes(1);

        var apply = () => MachineCore.Apply(world.Program, world.Policy, restarting, new RegionDeadlineReached(held.Node.ToMachine()), past);

        apply.Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.RegionDeadlineNotDue);
        var begun = MachineCore.Apply(world.Program, world.Policy, restarting, new RunRestarted(), past).Image;
        begun.Frames.OfType<RunImageRegionFrame>().Single().Deadline.Should().Be(past.AddSeconds(60));
        MachineCore.Decide(world.Program, world.Policy, begun, past).Should().BeOfType<InvokeLeaf>().Which.Node.Should().Be(c);
    }

    private static async Task<(WaitWorld World, RunImage Restarting, MachineNodePath C)> RestartingAfterAWakeInsideATimedLoopAsync()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T);
        var state = new RecordingLedger();
        var plan = new WaitPlan().Trigger("w", ["k"]);
        var body = Canvas([Node("w", WaitBlock.DefaultTypeId), Lib("c", ScriptBlock.Id)], Edge("e0", "bin", "w"), Edge("e1", "w", "c", ("Out", "In")));
        var loop = Box("f", "ForLoop", [("To", 1), ("timeoutSeconds", 60)], Body(body));
        var world = new WaitWorld(CoreWorld.Custom(
            Graph([StartNode(), loop, Output()], [Edge("e0", "start", "f"), Edge("o1", "f", "out", ("Iterations", "Count"))]),
            Out(("Count", PortValueType.Int)), state, [new WaitBlock(state, plan, clock)], clock: clock), plan, clock);
        var image = MachineCore.Start(world.Linked, world.Policy, world.World.Begin(timeoutSeconds: 600, retry: new WorkflowRetryPolicy { MaxAttempts = 2, InitialDelayMs = 1000 }), T).Image;
        var (waiting, wait) = await MachineFaultedWakeTests.ToTheWaitIn(world, image, T, "w");
        waiting = MachineCore.Apply(world.Program, world.Policy, waiting, new LeafStarted(wait), T).Image;
        waiting = MachineCore.Apply(world.Program, world.Policy, waiting, new LeafWaits(new RunImageWaitTrigger(["k"], null, null), null), T).Image;
        var woke = T.AddHours(1);
        var woken = MachineCore.Apply(world.Program, world.Policy, waiting,
            new Woken(RunImageValues.Canonicalize(world.Program, wait, new Dictionary<string, object?> { ["Out"] = "x" }).Json, MachineWakeCause.Trigger, woke), woke).Image;
        var c = MachineCore.Decide(world.Program, world.Policy, woken, woke).Should().BeOfType<InvokeLeaf>().Subject.Node;
        woken = MachineCore.Apply(world.Program, world.Policy, woken, new LeafStarted(c), woke).Image;
        var restarting = MachineCore.Apply(world.Program, world.Policy, woken,
            new LeafFailed(new MachineLeafError("block-failed", null, "later", "InvalidOperationException", null, false, false, true), null), woke.AddSeconds(5)).Image;
        return (world, restarting, c);
    }
}
