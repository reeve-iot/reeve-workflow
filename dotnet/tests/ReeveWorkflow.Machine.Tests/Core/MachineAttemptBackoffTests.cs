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

    private static string Json(WorkflowRetryPolicy retry) =>
        System.Text.Json.JsonSerializer.Serialize(retry, CoreJson.Info<WorkflowRetryPolicy>(WorkflowGraphHelpers.JsonOptions));

    private static MachineOneXAttempt Segment((IReadOnlyList<WorkflowExecutionLogEntry> Log, IReadOnlyList<WorkflowExecutionStep> Steps) segment) =>
        new(1, [.. segment.Steps], [.. segment.Log], null, null);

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
    public async Task A_cancel_during_the_backoff_of_a_run_that_never_parked_ends_it_as_its_failed_attempt_ended_as_the_real_engine_does()
    {
        var machineWorld = Failing();
        var failed = await FailedFirstAttemptAsync(machineWorld);
        var cancelled = MachineCore.Apply(machineWorld.Program, machineWorld.Policy, failed.Image, new Cancel(), T.AddSeconds(30));
        var events = failed.Events.Concat(cancelled.Events).ToList();
        var oneXWorld = Failing();
        var engine = MachineOneXEngine.Create(oneXWorld.World.Root, oneXWorld.World.World.NewBlocks(), oneXWorld.World.World.Tracking, runRetryJson: Json(LongBackoff));
        using var caller = new CancellationTokenSource();
        engine.Journal.AfterSavingDetails = saved =>
        {
            if (saved == 1)
                caller.Cancel();
        };

        var started = engine.StartAsync(Parameters, caller.Token);
        await engine.PumpAsync(started);
        await started;

        var run = engine.Journal.Opened.Single();
        run.Status.Should().Be(WorkflowExecutionStatus.Failed, engine.Describe());
        engine.Failure.Should().NotBeNull().And.NotBeAssignableTo<OperationCanceledException>();
        var segments = engine.Journal.DetailsOf(run.Id);
        segments.Should().ContainSingle("1.x opens no entry for an attempt that never began");
        cancelled.Image.Ending.Should().Be(new RunImageEnding(RunImageEndingKind.Failed, cancelled.Image.Ending!.Failure));
        cancelled.Image.Ending.Failure!.Message.Should().Be("boom");
        cancelled.Image.Clock.Attempt.Should().Be(run.AttemptNumber);
        MachineCore.Decide(machineWorld.Program, machineWorld.Policy, cancelled.Image, T.AddSeconds(30)).Should().BeOfType<Finished>()
            .Which.Outcome.Should().BeOfType<MachineOutcome.Failed>();
        events.OfType<RunStarted>().Should().ContainSingle("the attempt the cancel came before never began");
        cancelled.Events.Should().BeEmpty("the failed attempt has already ended");
        MachineHistory.Steps(events, 1).Should().Equal(MachineHistory.Steps(Segment(segments[0])));
    }

    [Fact]
    public async Task A_cancel_during_the_backoff_after_a_faulted_wake_ends_the_resumed_segment_cancelled_as_the_real_engine_does()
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
        var oneXWorld = WaitPrograms.Faulting(NodeErrorPolicy.FailWorkflow);
        var engine = MachineOneXEngine.Create(oneXWorld.World.Root, oneXWorld.World.World.NewBlocks(), oneXWorld.World.World.Tracking, runTimeoutSeconds: 600, runRetryJson: Json(LongBackoff));
        var started = engine.StartAsync(Parameters);
        await engine.PumpAsync(started);
        await started;
        var run = engine.Journal.Opened.Single();
        oneXWorld.Clock.Advance(TimeSpan.FromMinutes(1));
        using var caller = new CancellationTokenSource();
        engine.Journal.AfterSavingDetails = saved =>
        {
            if (saved == 2)
                caller.Cancel();
        };

        var waking = engine.WakeAsync(new ReeveWorkflow.Core.Hosting.WorkflowSuspensionWake
        {
            ExecutionLogId = run.Id, Reason = ReeveWorkflow.Core.Hosting.WorkflowSuspensionWakeReasons.Trigger,
            Data = new Dictionary<string, object?> { ["data"] = "fault" },
        }, caller.Token);
        await engine.PumpAsync(waking);
        await waking;

        var ended = engine.Journal.Opened.Single();
        var segments = engine.Journal.DetailsOf(ended.Id);
        var finished = cancelled.Events.OfType<RunFinished>().Should().ContainSingle().Subject;
        ended.Status.Should().Be(WorkflowExecutionStatus.Cancelled, engine.Describe());
        cancelled.Image.Ending!.Kind.Should().Be(RunImageEndingKind.Cancelled);
        finished.Status.Should().Be(ended.Status);
        finished.Message.Should().Be(ended.ErrorMessage);
        cancelled.Image.Clock.Attempt.Should().Be(segments.Count - 1, "1.x saves one entry for each attempt of the resumed segment after the one of the park");
        finished.Attempt.Should().Be(cancelled.Image.Clock.Attempt);
        MachineHistory.Steps(cancelled.Events, 2).Should().Equal(MachineHistory.Steps(Segment(segments[^1])));
        MachineHistory.Log(cancelled.Events, 2).Should().Equal(MachineHistory.Log(Segment(segments[^1])));
        cancelled.Events.OfType<RunStarted>().Should().ContainSingle().Which.Should().Match<RunStarted>(
            begun => begun.Attempt == 2 && begun.Deadline == null, "1.x arms no run timeout for an attempt cancelled before it begins");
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

    private const string FailureAfterCallerCancel = ContainerPrograms.FailureAfterCallerCancel;

    private const string FailedAfterTheCancelStep =
        """b|script|Failed|thrown after the cancel|{"blockTypeId":"script","caughtBy":null,"message":"thrown after the cancel","nodeId":"b","policy":"FailWorkflow","type":"InvalidOperationException"}|{"In":"a(n)"}|-""";

    private const string FailedAfterTheCancelLog = "b|Error|Block 'Script' failed with error (FailWorkflow policy): thrown after the cancel";

    [Fact]
    public async Task A_caller_cancel_while_a_leaf_runs_and_the_block_then_throws_a_failure_its_policy_leaves_to_the_run_ends_the_run_cancelled_as_1x_does_and_records_no_failed_step_where_1x_records_one()
    {
        using var oneXCaller = new CancellationTokenSource();
        var seen = ThrowingAfterTheCancel(oneXCaller);
        var oneX = await MachineOneXRunner.RunAsync(seen.World.WithStart(seen.Begin(retry: LongBackoff)));
        using var caller = new CancellationTokenSource();
        var world = ThrowingAfterTheCancel(caller);

        var driven = await new MachineReferenceDriver(world.World.WithStart(world.Begin(retry: LongBackoff))).RunAsync();

        static bool OfB(string line) => line.StartsWith("b|", StringComparison.Ordinal);
        var finished = driven.Events.OfType<RunFinished>().Should().ContainSingle().Subject;
        oneX.Attempts.Should().HaveCount(driven.Image.Clock.Attempt);
        finished.Status.Should().Be(oneX.Last.Ending!.JournalStatus);
        finished.Message.Should().Be(oneX.Last.Ending.JournalMessage);
        var machineSteps = MachineHistory.Steps(driven.Events, 1);
        var machineLog = MachineHistory.Log(driven.Events, 1);
        var oneXSteps = MachineHistory.Steps(oneX.Attempts[0]);
        var oneXLog = MachineHistory.Log(oneX.Attempts[0]);
        machineSteps.Where(OfB).Should().BeEmpty($"{FailureAfterCallerCancel}: the machine records no step for 'b'");
        machineLog.Where(OfB).Should().BeEmpty($"{FailureAfterCallerCancel}: the machine logs nothing for 'b'");
        oneXSteps.Where(OfB).Should().Equal([FailedAfterTheCancelStep], $"{FailureAfterCallerCancel}: the 1.x step for 'b'");
        oneXLog.Where(OfB).Should().Equal([FailedAfterTheCancelLog], $"{FailureAfterCallerCancel}: the 1.x log for 'b'");
        machineSteps.Where(line => !OfB(line)).Should().Equal(oneXSteps.Where(line => !OfB(line)));
        machineLog.Where(line => !OfB(line)).Should().Equal(oneXLog.Where(line => !OfB(line)));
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
