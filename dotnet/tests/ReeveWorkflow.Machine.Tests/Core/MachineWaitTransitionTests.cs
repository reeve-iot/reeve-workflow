using AwesomeAssertions;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;
using ReeveWorkflow.Machine.Tests.Leaf;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineWaitTransitionTests
{
    private static readonly DateTimeOffset Start = CoreWorld.Start;

    private static readonly MachineNodePath W = MachineNodePath.Of("w");

    private static readonly RunImageWaitTrigger Keys = new(["k"], null, null);

    private static WaitWorld Single(Action<WaitPlan, Microsoft.Extensions.Time.Testing.FakeTimeProvider>? plan = null) =>
        WaitWorlds.Chain(["w"], _ => true, plan ?? ((waits, _) => waits.Trigger("w", ["k"])));

    private static RunImage Running(WaitWorld world, MachineRunStart? start = null, DateTimeOffset? at = null)
    {
        var image = MachineCore.Start(world.Program, world.Policy, start ?? world.World.Begin(), Start).Image;
        return MachineCore.Apply(world.Program, world.Policy, image, new LeafStarted(W), at ?? Start).Image;
    }

    private static RunImage Waiting(WaitWorld world, RunImageWaitSpec spec, MachineRunStart? start = null, IReadOnlyDictionary<string, object?>? observed = null) =>
        MachineCore.Apply(world.Program, world.Policy, Running(world, start), new LeafWaits(spec, observed), Start).Image;

    private static RunImageCanonicalValues Out(WaitWorld world, string text) =>
        RunImageValues.Canonicalize(world.Program, W, new Dictionary<string, object?> { ["Out"] = text });

    [Fact]
    public void A_wait_is_entered_with_the_start_the_masked_inputs_and_the_park_log_and_clears_the_leaf_timeout()
    {
        var world = Single();
        var running = Running(world);

        var step = MachineCore.Apply(world.Program, world.Policy, running, new LeafWaits(Keys, new Dictionary<string, object?> { ["In"] = "x" }), Start.AddSeconds(2));

        var waiting = step.Image.Pending.Should().BeOfType<RunImageWaiting>().Subject;
        (waiting.Since, waiting.NextCheck, waiting.ObservedJson).Should().Be((Start.AddSeconds(2), null, """{"In":"x"}"""));
        step.Image.LeafStates.Single().Deadline.Should().BeNull();
        step.Events.OfType<NodeLogged>().Single().Message.Should().Be("Block 'Wait' requested suspension.");
        step.Events.OfType<NodeWaiting>().Single().Spec.Should().Be(Keys);
        step.Events.OfType<NodeFinished>().Should().BeEmpty();
    }

    [Fact]
    public void A_leaf_that_reports_a_wait_after_the_run_deadline_has_come_ends_the_run_timed_out_instead_of_waiting()
    {
        var world = Single();
        var running = Running(world, world.World.Begin(timeoutSeconds: 5));

        var step = MachineCore.Apply(world.Program, world.Policy, running, new LeafWaits(Keys), Start.AddSeconds(6));

        MachineCore.Decide(world.Program, world.Policy, step.Image, Start.AddSeconds(6)).Should().Be(new Finished(new TimedOut(5)));
        step.Events.OfType<NodeWaiting>().Should().BeEmpty();
    }

    [Theory]
    [InlineData("blank")]
    [InlineData("unsorted")]
    [InlineData("repeated")]
    [InlineData("nokey")]
    [InlineData("timeout")]
    [InlineData("host")]
    public void A_wait_spec_that_is_not_canonical_is_refused_by_name(string flaw)
    {
        var world = Single();
        RunImageWaitSpec spec = flaw switch
        {
            "blank" => new RunImageWaitTrigger([" "], null, null),
            "unsorted" => new RunImageWaitTrigger(["b", "a"], null, null),
            "repeated" => new RunImageWaitTrigger(["a", "a"], null, null),
            "nokey" => new RunImageWaitTrigger([], null, TimeSpan.FromSeconds(1)),
            "timeout" => new RunImageWaitTrigger(["k"], null, TimeSpan.Zero),
            _ => new RunImageWaitTrigger(["k"], null, null, """{ "a" : 1 }"""),
        };

        var apply = () => MachineCore.Apply(world.Program, world.Policy, Running(world), new LeafWaits(spec), Start);

        apply.Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.WaitSpecInvalid);
    }

    [Fact]
    public void Decide_wakes_a_timeout_before_a_recheck_and_holds_a_wait_until_the_earliest_instant_that_can_end_it()
    {
        var world = Single();
        var spec = new RunImageWaitRecheck(TimeSpan.FromSeconds(10), new RunImageWaitCheck("Condition"), [], TimeSpan.FromSeconds(25));
        var waiting = Waiting(world, spec);

        var first = MachineCore.Decide(world.Program, world.Policy, waiting, Start);
        var rechecked = MachineCore.Apply(world.Program, world.Policy, waiting, new WaitRechecked(), Start).Image;
        var held = MachineCore.Decide(world.Program, world.Policy, rechecked, Start.AddSeconds(3));
        var both = MachineCore.Decide(world.Program, world.Policy, rechecked with { Pending = ((RunImageWaiting)rechecked.Pending) with { NextCheck = Start.AddSeconds(25) } }, Start.AddSeconds(25));

        first.Should().Be(new ResumeLeaf(W, WaitBlock.DefaultTypeId, MachineDue.RecheckDue));
        held.Should().BeOfType<Wait>().Which.WakeAt.Should().Be(Start.AddSeconds(10));
        both.Should().Be(new ResumeLeaf(W, WaitBlock.DefaultTypeId, MachineDue.TimedOut));
    }

    [Fact]
    public void A_contract_until_waits_for_its_time_and_a_sleep_completes_itself_with_the_outputs_it_parked_with()
    {
        var world = Single();
        var until = Waiting(world, new RunImageWaitUntil(Start.AddSeconds(30), 30_000));
        var sleep = WaitWorlds.Chain(["s"], _ => false, null, null, null, ["script"]);

        MachineCore.Decide(world.Program, world.Policy, until, Start.AddSeconds(10)).Should().BeOfType<Wait>().Which.WakeAt.Should().Be(Start.AddSeconds(30));
        MachineCore.Decide(world.Program, world.Policy, until, Start.AddSeconds(30)).Should().Be(new ResumeLeaf(W, WaitBlock.DefaultTypeId, MachineDue.UntilReached));
        sleep.Policy.Blocks["script"].IsDurableSleep.Should().BeTrue();
    }

    [Fact]
    public void No_deadline_is_enforced_while_a_contract_block_waits_and_each_is_enforced_while_a_sleep_does()
    {
        var world = Single();
        var parked = Waiting(world, Keys, world.World.Begin(timeoutSeconds: 5));
        var late = Start.AddHours(1);

        MachineCore.Decide(world.Program, world.Policy, parked, late).Should().BeOfType<Wait>().Which.WakeAt.Should().BeNull();
        var runDeadline = () => MachineCore.Apply(world.Program, world.Policy, parked, new RunDeadlineReached(), late);
        runDeadline.Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.DeadlineNotDue);
    }

    [Fact]
    public void The_run_deadline_starts_again_from_the_wake()
    {
        var wakes = Start.AddHours(1);
        var chain = WaitWorlds.Chain(["w", "b"], id => id == "w", (plan, _) => plan.Trigger("w", ["k"]));
        var image = MachineCore.Apply(chain.Program, chain.Policy, Running(chain, chain.World.Begin(timeoutSeconds: 60)), new LeafWaits(Keys), Start).Image;

        var after = MachineCore.Apply(chain.Program, chain.Policy, image, new Woken(Out(chain, "w(satisfied)"), MachineWakeCause.Trigger), wakes);

        after.Image.Clock.Deadline.Should().Be(wakes.AddSeconds(60));
    }

    private static async Task<RunImage> WaitingInLoopAsync(WaitWorld world)
    {
        var start = world.World.Begin();
        var run = MachineReferenceDriver.Begin(world.World.World.WithStart(start), new MachineDriverOptions(), MachineCoreAdapter.Factory, null, 0);
        run.Start(start);
        await run.ContinueAsync(4, CancellationToken.None);
        return run.Image;
    }

    private static readonly MachineNodePath LoopLeaf = MachineNodePath.Of(new MachineNodeSegment("f", null), new MachineNodeSegment("w", "Body"));

    [Fact]
    public async Task A_region_deadline_starts_again_from_the_wake()
    {
        var world = WaitPrograms.ForLoop(1, (plan, _) => plan.Trigger("w", ["k"]), ("timeoutSeconds", 10));
        var image = await WaitingInLoopAsync(world);
        var path = LoopLeaf;
        var frame = image.Frames.OfType<RunImageRegionFrame>().Single();
        frame.Deadline.Should().Be(Start.AddSeconds(10));
        var wakes = Start.AddHours(1);

        MachineCore.Decide(world.Program, world.Policy, image, wakes).Should().BeOfType<Wait>();
        var failed = MachineCore.Apply(world.Program, world.Policy, image, new LeafFailed(new MachineLeafError("block-failed", null, "boom", "InvalidOperationException", null, false, false, true)), wakes).Image;
        failed.Ending.Should().NotBeNull("a faulted wake ends the wait, and the node fails under its policy");
        var woken = MachineCore.Apply(world.Program, world.Policy, image, new Woken(RunImageValues.Canonicalize(world.Program, path, new Dictionary<string, object?> { ["Out"] = "x" }), MachineWakeCause.Trigger), wakes);
        woken.Image.Frames.Should().BeEmpty("the loop has run its one iteration and left");
    }

    [Fact]
    public async Task A_wake_that_runs_out_applies_the_deadline_that_stood_when_the_call_began()
    {
        var world = WaitPrograms.ForLoop(1, (plan, _) => plan.Trigger("w", ["k"]), ("timeoutSeconds", 10));
        var image = await WaitingInLoopAsync(world);
        var began = Start.AddHours(1);

        var early = () => MachineCore.Apply(world.Program, world.Policy, image, new WakeRanOut(began), began.AddSeconds(5));
        var step = MachineCore.Apply(world.Program, world.Policy, image, new WakeRanOut(began), began.AddSeconds(10));

        early.Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.TimeoutNotDue);
        step.Events.OfType<NodeFinished>().Should().Contain(finished => finished.Node.NodeId == "f" && finished.Status == WorkflowExecutionStepStatus.Failed);
    }

    [Fact]
    public void A_run_retry_after_a_wake_restarts_from_the_wake_with_a_fresh_budget_and_does_not_run_the_woken_node_again()
    {
        var world = WaitWorlds.Chain(["a", "w", "b"], id => id == "w", (plan, _) => plan.Trigger("w", ["k"]));
        var retry = new WorkflowRetryPolicy { MaxAttempts = 2, InitialDelayMs = 0 };
        var a = MachineNodePath.Of("a");
        var b = MachineNodePath.Of("b");
        var image = MachineCore.Start(world.Program, world.Policy, world.World.Begin(retry: retry), Start).Image;
        image = MachineCore.Apply(world.Program, world.Policy, image, new LeafStarted(a), Start).Image;
        image = MachineCore.Apply(world.Program, world.Policy, image, new LeafFailed(new MachineLeafError("block-failed", null, "x", "InvalidOperationException", null, false, false, true)), Start).Image;
        image.Pending.Should().BeOfType<RunImageRestarting>();
        image.Restart.Should().BeNull();
        image = AttemptSteps.Begin(world.Program, world.Policy, image).Image;
        image.Clock.Attempt.Should().Be(2, "the first segment restarts at the start");
        image = MachineCore.Apply(world.Program, world.Policy, image, new LeafStarted(a), Start).Image;
        image = MachineCore.Apply(world.Program, world.Policy, image, new LeafCompleted(RunImageValues.Canonicalize(world.Program, a, new Dictionary<string, object?> { ["Out"] = "a" })), Start).Image;
        image = MachineCore.Apply(world.Program, world.Policy, image, new LeafStarted(W), Start).Image;
        image = MachineCore.Apply(world.Program, world.Policy, image, new LeafWaits(Keys), Start).Image;
        var wakes = Start.AddMinutes(1);
        image = MachineCore.Apply(world.Program, world.Policy, image, new Woken(Out(world, "w(satisfied)"), MachineWakeCause.Trigger), wakes).Image;
        image.Restart.Should().NotBeNull();
        image.Clock.SegmentFirstAttempt.Should().Be(2);

        image = MachineCore.Apply(world.Program, world.Policy, image, new LeafStarted(b), wakes).Image;
        var failed = MachineCore.Apply(world.Program, world.Policy, image, new LeafFailed(new MachineLeafError("block-failed", null, "y", "InvalidOperationException", null, false, false, true)), wakes);

        failed.Image.Pending.Should().BeOfType<RunImageRestarting>();
        failed.Image.Ending.Should().BeNull("the segment has a fresh budget of two attempts");
        MachineCore.Decide(world.Program, world.Policy, failed.Image, wakes).Should().Be(new Advance(new RunRestarted()));
        failed.Image.LiveValues.Select(value => value.Node.ToMachine().NodeId).Should().Contain("w");
        image = AttemptSteps.Begin(world.Program, world.Policy, failed.Image).Image;
        image.Clock.Attempt.Should().Be(3);
        MachineCore.Decide(world.Program, world.Policy, image, wakes).Should().BeOfType<InvokeLeaf>().Which.Node.Should().Be(b);

        image = MachineCore.Apply(world.Program, world.Policy, image, new LeafStarted(b), wakes).Image;
        var exhausted = MachineCore.Apply(world.Program, world.Policy, image, new LeafFailed(new MachineLeafError("block-failed", null, "z", "InvalidOperationException", null, false, false, true)), wakes);
        exhausted.Image.Ending!.Kind.Should().Be(RunImageEndingKind.Failed);
        exhausted.Image.Restart.Should().BeNull();
    }

    [Fact]
    public void A_restart_point_exists_only_for_a_run_with_a_run_retry()
    {
        var world = WaitWorlds.Chain(["w", "b"], id => id == "w", (plan, _) => plan.Trigger("w", ["k"]));
        var image = MachineCore.Apply(world.Program, world.Policy, Running(world), new LeafWaits(Keys), Start).Image;

        var woken = MachineCore.Apply(world.Program, world.Policy, image, new Woken(Out(world, "w(satisfied)"), MachineWakeCause.Trigger), Start.AddMinutes(1)).Image;

        woken.Restart.Should().BeNull();
        woken.Clock.SegmentFirstAttempt.Should().Be(1);
    }

    [Fact]
    public void A_failure_while_waiting_ends_the_wait_and_the_node_fails_under_its_policy_with_the_inputs_the_park_recorded()
    {
        var world = Single();
        var waiting = Waiting(world, Keys, observed: new Dictionary<string, object?> { ["In"] = "seen" });

        var step = MachineCore.Apply(world.Program, world.Policy, waiting, new LeafFailed(new MachineLeafError(
            "expression-runtime-error", null, "boom", "WorkflowResumedFaultException", null, false, false, true)), Start.AddMinutes(1));

        var finished = step.Events.OfType<NodeFinished>().Single();
        finished.Status.Should().Be(WorkflowExecutionStepStatus.Failed);
        finished.Inputs.Should().ContainKey("In");
        step.Events.OfType<NodeWoke>().Should().BeEmpty();
    }

    [Fact]
    public async Task Every_wake_of_a_loop_starts_the_region_window_again_not_only_the_first()
    {
        var world = WaitPrograms.ForLoop(3, (plan, _) => plan.Trigger("w", ["k"]), ("timeoutSeconds", 10));
        var deliveries = new[] { 1, 2, 3 }.Select(hour => new MachineDelivery(Start.AddHours(hour), "k")).ToList();

        var run = await new MachineReferenceDriver(world.World.World.WithStart(world.World.Begin()).WithDeliveries(deliveries)).RunAsync();

        var wakes = run.Steps.Where(step => step.Input is Woken).ToList();
        wakes.Should().HaveCount(3);
        wakes[0].Image.Frames.OfType<RunImageRegionFrame>().Single().Deadline.Should().Be(Start.AddHours(1).AddSeconds(10));
        wakes[1].Image.Frames.OfType<RunImageRegionFrame>().Single().Deadline.Should().Be(Start.AddHours(2).AddSeconds(10));
        wakes[2].Image.Frames.Should().BeEmpty();
        run.Outcome.Should().BeOfType<Completed>();
    }

    [Fact]
    public async Task A_retry_after_the_second_of_two_waits_restarts_at_that_wake_and_neither_wait_runs_again()
    {
        var world = WaitWorlds.Chain(["w1", "w2", "b"], id => id != "b", (plan, _) => plan.Trigger("w1", ["k1"]).Trigger("w2", ["k2"]));
        world.State.Throw("b", call => call < 3 ? new InvalidOperationException("again") : null);
        var retry = new WorkflowRetryPolicy { MaxAttempts = 3, InitialDelayMs = 0 };
        var deliveries = new[] { new MachineDelivery(Start.AddMinutes(1), "k1"), new MachineDelivery(Start.AddMinutes(2), "k2") };

        var run = await new MachineReferenceDriver(world.World.World.WithStart(world.World.Begin(retry: retry)).WithDeliveries(deliveries)).RunAsync();

        run.Outcome.Should().BeOfType<Completed>();
        world.State.CallsOf("w1").Should().Be(1);
        world.State.CallsOf("w2").Should().Be(1);
        world.State.CallsOf("b").Should().Be(3);
        run.Events.OfType<RunStarted>().Should().HaveCount(3);
        run.Image.Restart.Should().BeNull();
    }

    [Fact]
    public async Task A_failure_before_the_first_wake_restarts_the_whole_run_and_the_wait_runs_again()
    {
        var world = WaitWorlds.Chain(["a", "w", "b"], id => id == "w", (plan, _) => plan.Trigger("w", ["k"]));
        world.State.Throw("a", call => call < 2 ? new InvalidOperationException("again") : null);
        var retry = new WorkflowRetryPolicy { MaxAttempts = 2, InitialDelayMs = 0 };

        var run = await new MachineReferenceDriver(world.World.World.WithStart(world.World.Begin(retry: retry)).WithDeliveries([new MachineDelivery(Start.AddMinutes(1), "k")])).RunAsync();

        run.Outcome.Should().BeOfType<Completed>();
        world.State.CallsOf("a").Should().Be(2);
        world.State.CallsOf("w").Should().Be(1);
    }

    private static readonly MachineLeafError Escapes = new("block-failed", null, "boom", "BoomException", null, false, true, true);

    private static async Task<(WaitWorld World, RunImage Image)> WaitingInTryAsync()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(Start);
        var state = new RecordingLedger();
        var plan = new WaitPlan().Trigger("w1", ["k"]).Trigger("w2", ["k"]);
        var body = ContainerPrograms.Canvas(
            [Node("w1", WaitBlock.DefaultTypeId), Node("w2", WaitBlock.DefaultTypeId)],
            Edge("e0", "bin", "w1"), Edge("e1", "w1", "w2"), Edge("o", "w2", "bout", ("Out", "v")));
        var tryCatch = TryPrograms.Try("tc", body, TryPrograms.Part("k"), TryPrograms.Part("f"), null, ("timeoutSeconds", 20));
        var graph = Graph(
            [StartNode(), tryCatch, ContainerPrograms.Output()],
            [Edge("e0", "start", "tc"), Edge("o1", "tc", "out", ("v", "V"))]);
        var core = CoreWorld.Custom(
            graph, ContainerPrograms.Out(("V", ReeveWorkflow.Abstractions.PortValueType.String)), state,
            [new SourceBlock(), new CountBlock(state, true), new WaitBlock(state, plan, clock)], clock: clock);
        var world = new WaitWorld(core, plan, clock);
        var start = core.Begin(retry: new WorkflowRetryPolicy { MaxAttempts = 2, InitialDelayMs = 0 });
        for (var step = 1; step < 20; step++)
        {
            var run = MachineReferenceDriver.Begin(core.World.WithStart(start), new MachineDriverOptions(), MachineCoreAdapter.Factory, null, 0);
            run.Start(start);
            await run.ContinueAsync(step, CancellationToken.None);
            if (run.Image.Pending is RunImageWaiting)
                return (world, run.Image);
        }

        throw new InvalidOperationException("The run never waits.");
    }

    private static readonly MachineNodePath InTry1 = MachineNodePath.Of(new MachineNodeSegment("tc", null), new MachineNodeSegment("w1", "Try"));

    private static readonly MachineNodePath InTry2 = MachineNodePath.Of(new MachineNodeSegment("tc", null), new MachineNodeSegment("w2", "Try"));

    [Fact]
    public async Task A_run_retry_after_a_wake_inside_a_try_restores_the_handler_and_starts_the_region_window_again()
    {
        var (world, image) = await WaitingInTryAsync();
        var wakes = Start.AddHours(1);
        var out1 = RunImageValues.Canonicalize(world.Program, InTry1, new Dictionary<string, object?> { ["Out"] = "x" });
        image = MachineCore.Apply(world.Program, world.Policy, image, new Woken(out1, MachineWakeCause.Trigger), wakes).Image;
        image.Restart.Should().NotBeNull();
        image = MachineCore.Apply(world.Program, world.Policy, image, new LeafStarted(InTry2), wakes).Image;

        var restarted = MachineCore.Apply(world.Program, world.Policy, image, new LeafFailed(Escapes), wakes.AddSeconds(5)).Image;

        var begins = restarted.Clock.AttemptNotBefore!.Value;
        var begun = AttemptSteps.Begin(world.Program, world.Policy, restarted).Image;

        restarted.Handlers.Should().HaveCount(1);
        begun.Handlers.Should().HaveCount(1);
        begun.Frames.OfType<RunImageRegionFrame>().Single().Deadline.Should().Be(begins.AddSeconds(20));
        begun.Clock.Attempt.Should().Be(2);
    }

    [Fact]
    public void A_retry_backoff_counts_from_the_last_wake_so_the_first_retry_after_a_wake_waits_as_long_as_the_first_retry_of_the_run()
    {
        var world = WaitWorlds.Chain(["a", "w", "b"], id => id == "w", (plan, _) => plan.Trigger("w", ["k"]));
        var retry = new WorkflowRetryPolicy { MaxAttempts = 4, InitialDelayMs = 1000, BackoffStrategy = "exponential" };
        var a = MachineNodePath.Of("a");
        var b = MachineNodePath.Of("b");
        var image = MachineCore.Start(world.Program, world.Policy, world.World.Begin(retry: retry), Start).Image;
        image = MachineCore.Apply(world.Program, world.Policy, image, new LeafStarted(a), Start).Image;
        var first = MachineCore.Apply(world.Program, world.Policy, image, new LeafFailed(Escapes), Start);
        var delayOfFirst = first.Events.OfType<RunFinished>().Single().NextAttemptNotBefore!.Value - Start;
        image = AttemptSteps.Begin(world.Program, world.Policy, first.Image).Image;
        var resumed = Start.AddMinutes(1);
        image = MachineCore.Apply(world.Program, world.Policy, image, new LeafStarted(a), resumed).Image;
        image = MachineCore.Apply(world.Program, world.Policy, image, new LeafCompleted(RunImageValues.Canonicalize(world.Program, a, new Dictionary<string, object?> { ["Out"] = "a" })), resumed).Image;
        image = MachineCore.Apply(world.Program, world.Policy, image, new LeafStarted(W), resumed).Image;
        image = MachineCore.Apply(world.Program, world.Policy, image, new LeafWaits(Keys), resumed).Image;
        var wakes = resumed.AddHours(1);
        image = MachineCore.Apply(world.Program, world.Policy, image, new Woken(Out(world, "w(satisfied)"), MachineWakeCause.Trigger), wakes).Image;
        image = MachineCore.Apply(world.Program, world.Policy, image, new LeafStarted(b), wakes).Image;

        var second = MachineCore.Apply(world.Program, world.Policy, image, new LeafFailed(Escapes), wakes);

        (second.Events.OfType<RunFinished>().Single().NextAttemptNotBefore!.Value - wakes).Should().Be(delayOfFirst);
    }

    [Fact]
    public async Task A_region_deadline_input_is_refused_while_the_run_waits_even_when_its_stored_deadline_has_passed()
    {
        var world = WaitPrograms.ForLoop(1, (plan, _) => plan.Trigger("w", ["k"]), ("timeoutSeconds", 10));
        var image = await WaitingInLoopAsync(world);

        var apply = () => MachineCore.Apply(world.Program, world.Policy, image, new RegionDeadlineReached(MachineNodePath.Of("f")), Start.AddHours(1));

        apply.Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.RegionDeadlineNotDue);
    }

    [Fact]
    public async Task A_run_deadline_that_comes_during_a_sleep_ends_the_run_at_the_deadline_not_at_the_end_of_the_sleep()
    {
        var world = WaitPrograms.Sleep(5000);

        var run = await new MachineReferenceDriver(world.World.World.WithStart(world.World.Begin(timeoutSeconds: 2))).RunAsync();

        run.Outcome.Should().BeOfType<TimedOut>();
        run.Events.OfType<RunFinished>().Single().At.Should().Be(Start.AddSeconds(2));
    }
}
