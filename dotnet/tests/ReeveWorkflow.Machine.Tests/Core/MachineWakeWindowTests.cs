using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;
using static ReeveWorkflow.Machine.Tests.Core.ContainerPrograms;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineWakeWindowTests
{
    private static readonly DateTimeOffset T = CoreWorld.Start;

    private static readonly TimeSpan ReadTakes = TimeSpan.FromSeconds(20);

    private static readonly TimeSpan CheckTakes = TimeSpan.FromSeconds(4);

    private sealed class Helpers : IHelperResolver
    {
        public Func<CancellationToken, IReadOnlyDictionary<HelperPath, object?>> Read { get; set; } = _ => Value();

        public ValueTask<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>> CheckAsync(IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>>(paths.ToDictionary(path => path, _ => new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "String")));

        public ValueTask<IReadOnlyDictionary<HelperPath, object?>> ReadAsync(IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Read(cancellationToken));

        public static IReadOnlyDictionary<HelperPath, object?> Value(string value = "hv") => new Dictionary<HelperPath, object?> { [new HelperPath(["k"])] = value };

        public static Func<CancellationToken, IReadOnlyDictionary<HelperPath, object?>> TakingFourSecondsAfterThePark(FakeTimeProvider clock, DateTimeOffset holdsFrom) => token =>
        {
            if (clock.GetUtcNow() > T)
                clock.Advance(CheckTakes);
            token.ThrowIfCancellationRequested();
            return Value(clock.GetUtcNow() >= holdsFrom ? "hv" : "no");
        };

        public static Func<CancellationToken, IReadOnlyDictionary<HelperPath, object?>> SlowFrom(FakeTimeProvider clock, DateTimeOffset from, string before = "hv", string after = "hv") => token =>
        {
            if (clock.GetUtcNow() < from)
                return Value(before);
            clock.Advance(ReadTakes);
            token.ThrowIfCancellationRequested();
            return Value(after);
        };

        public static Func<CancellationToken, IReadOnlyDictionary<HelperPath, object?>> Slow(FakeTimeProvider clock) => token =>
        {
            clock.Advance(ReadTakes);
            token.ThrowIfCancellationRequested();
            return Value();
        };
    }

    private static WaitWorld TimedLoop(Helpers helpers, Action<WaitPlan, FakeTimeProvider> plan)
    {
        var clock = new FakeTimeProvider(T);
        var state = new RecordingLedger();
        var waitPlan = new WaitPlan();
        plan(waitPlan, clock);
        var wait = Node("w", WaitBlock.DefaultTypeId);
        CoreWorld.Configure(wait, ("Condition", "expr:${helper.k} == \"hv\""));
        var body = Canvas([wait, Lib("c", ScriptBlock.Id)], Edge("e0", "bin", "w"), Edge("e1", "w", "c", ("Out", "In")));
        var loop = Box("f", "ForLoop", [("To", 1), ("timeoutSeconds", 10)], Body(body));
        var world = CoreWorld.Custom(
            Graph([StartNode(), loop, Output()], [Edge("e0", "start", "f"), Edge("o1", "f", "out", ("Iterations", "Count"))]),
            Out(("Count", PortValueType.Int)), state, [new WaitBlock(state, waitPlan, clock)], clock: clock, helpers: helpers,
            compilation: new CompilationOptions { HelperResolver = helpers }.WithHelperChecks(
                new Dictionary<HelperPath, NamespacePathCheckAnswer> { [new HelperPath(["k"])] = new(NamespacePathCheck.Yes, "String") }));
        return new WaitWorld(world, waitPlan, clock);
    }

    private static async Task<RunImage> ParkedAsync(WaitWorld world, RunImageWaitSpec spec, WorkflowRetryPolicy? retry = null)
    {
        var image = MachineCore.Start(world.Program, world.Policy, world.World.Begin(timeoutSeconds: 60, retry: retry), T).Image;
        var (atWait, wait) = await MachineFaultedWakeTests.ToTheWaitIn(world, image, T, "w");
        var started = MachineCore.Apply(world.Program, world.Policy, atWait, new LeafStarted(wait), T).Image;
        return MachineCore.Apply(world.Program, world.Policy, started, new LeafWaits(spec, null), T).Image;
    }

    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(30);

    private static WaitWorld TimedOutAt30(Action<WaitPlan> plan, Func<FakeTimeProvider, Func<CancellationToken, IReadOnlyDictionary<HelperPath, object?>>> read)
    {
        var clock = new FakeTimeProvider(T);
        var helpers = new Helpers { Read = read(clock) };
        return WaitWorlds.Chain(
            ["a", "w", "b"], id => id == "w", (waits, _) => plan(waits),
            node =>
            {
                if (node.Id == "w")
                    CoreWorld.Configure(node, ("Condition", "expr:${helper.k} == \"hv\""));
            },
            clock: clock, helpers: helpers);
    }

    private static async Task<RunImage> ParkedWithoutDeadlinesAsync(WaitWorld world, RunImageWaitSpec spec)
    {
        var image = MachineCore.Start(world.Program, world.Policy, world.World.Begin(), T).Image;
        var (atWait, wait) = await MachineFaultedWakeTests.ToTheWaitIn(world, image, T, "w");
        var started = MachineCore.Apply(world.Program, world.Policy, atWait, new LeafStarted(wait), T).Image;
        return MachineCore.Apply(world.Program, world.Policy, started, new LeafWaits(spec, null), T).Image;
    }

    private static async Task<ParkEngineWorld> ParkedOnOneXAsync(WaitWorld world)
    {
        var helpers = world.World.World.NewHelpers();
        var engine = ParkEngineWorld.Create(
            world.World.Root, world.World.World.NewBlocks(), world.Clock, helpers: helpers,
            compilation: new CompilationOptions { HelperResolver = helpers }.WithHelperChecks(
                new Dictionary<HelperPath, NamespacePathCheckAnswer> { [new HelperPath(["k"])] = new(NamespacePathCheck.Yes, "String") }));
        var started = engine.StartAsync(new Dictionary<string, object?> { ["Name"] = "n" });
        await engine.PumpAsync(started);
        await started;
        return engine;
    }

    private static RunImageWaitRecheck RecheckTimedOutAt30 => new(TimeSpan.FromSeconds(10), new RunImageWaitCheck("Condition"), [], WaitTimeout);

    private static void TheWindowsStartAt(WaitWorld world, RunImage woken, DateTimeOffset applied)
    {
        woken.Clock.Deadline.Should().Be(applied.AddSeconds(60));
        woken.Frames.OfType<RunImageRegionFrame>().Single().Deadline.Should().Be(applied.AddSeconds(10));
        MachineCore.Decide(world.Program, world.Policy, woken, applied).Should().BeOfType<InvokeLeaf>().Which.Node.NodeId.Should().Be("c");
    }

    [Fact]
    public async Task A_wake_whose_outputs_take_longer_than_every_window_is_answered_and_the_windows_start_when_the_core_applies_it()
    {
        var helpers = new Helpers();
        var world = TimedLoop(helpers, (plan, _) => plan.Trigger("w", ["k"]));
        var waiting = await ParkedAsync(world, new RunImageWaitTrigger(["k"], null, null));
        var wakes = T.AddHours(1);
        world.Clock.Advance(wakes - T);
        helpers.Read = Helpers.Slow(world.Clock);

        var answer = await world.World.Runner.DeliverAsync(world.Program, waiting, new MachineWakeDelivery("k"), world.World.Process.Services, CancellationToken.None);
        var applied = world.Clock.GetUtcNow();
        var woken = MachineCore.Apply(world.Program, world.Policy, waiting, answer!, applied).Image;

        applied.Should().Be(wakes + ReadTakes);
        answer.Should().BeOfType<Woken>();
        TheWindowsStartAt(world, woken, applied);
    }

    [Fact]
    public async Task A_recheck_whose_check_takes_longer_than_every_window_is_answered_and_the_windows_start_when_the_core_applies_it()
    {
        var helpers = new Helpers();
        var world = TimedLoop(helpers, (plan, _) => plan.Recheck("w", TimeSpan.FromSeconds(10)));
        var waiting = await ParkedAsync(world, new RunImageWaitRecheck(TimeSpan.FromSeconds(10), new RunImageWaitCheck("Condition"), [], null));
        var checks = T.AddHours(1);
        world.Clock.Advance(checks - T);
        helpers.Read = Helpers.Slow(world.Clock);

        var answer = await world.World.Runner.ResumeAsync(world.Program, waiting, MachineDue.RecheckDue, world.World.Process.Services, CancellationToken.None);
        var applied = world.Clock.GetUtcNow();
        var woken = MachineCore.Apply(world.Program, world.Policy, waiting, answer!, applied).Image;

        (applied - checks).Should().BeGreaterThan(TimeSpan.FromSeconds(10));
        answer.Should().BeOfType<Woken>();
        TheWindowsStartAt(world, woken, applied);
    }

    [Fact]
    public async Task A_run_that_parked_and_fails_later_after_a_slow_wake_restarts_from_the_wake_and_a_cancel_in_that_backoff_ends_it_cancelled()
    {
        var helpers = new Helpers();
        var world = TimedLoop(helpers, (plan, _) => plan.Trigger("w", ["k"]));
        var waiting = await ParkedAsync(world, new RunImageWaitTrigger(["k"], null, null), new WorkflowRetryPolicy { MaxAttempts = 2, InitialDelayMs = 600_000 });
        world.Clock.Advance(TimeSpan.FromHours(1));
        helpers.Read = Helpers.Slow(world.Clock);
        var answer = await world.World.Runner.DeliverAsync(world.Program, waiting, new MachineWakeDelivery("k"), world.World.Process.Services, CancellationToken.None);
        var woke = world.Clock.GetUtcNow();
        var woken = MachineCore.Apply(world.Program, world.Policy, waiting, answer!, woke).Image;
        var c = MachineCore.Decide(world.Program, world.Policy, woken, woke).Should().BeOfType<InvokeLeaf>().Subject.Node;
        woken = MachineCore.Apply(world.Program, world.Policy, woken, new LeafStarted(c), woke).Image;
        var failedAt = woke.AddSeconds(5);

        var restarting = MachineCore.Apply(world.Program, world.Policy, woken,
            new LeafFailed(new MachineLeafError("block-failed", null, "later", "InvalidOperationException", null, false, false, true), null), failedAt).Image;
        var begun = AttemptSteps.Begin(world.Program, world.Policy, restarting);
        var cancelled = MachineCore.Apply(world.Program, world.Policy, restarting, new Cancel(), failedAt.AddSeconds(30)).Image;

        restarting.Pending.Should().BeOfType<RunImageRestarting>();
        restarting.Restart.Should().NotBeNull("the wake is the point the next attempt begins at");
        restarting.Ip.Should().Be(restarting.Restart!.Ip).And.NotBe(0);
        MachineCore.Decide(world.Program, world.Policy, begun.Image, AttemptSteps.NotBeforeOf(restarting)).Should().BeOfType<InvokeLeaf>().Which.Node.Should().Be(c);
        cancelled.Ending!.Kind.Should().Be(RunImageEndingKind.Cancelled);
    }

    [Fact]
    public async Task A_delivery_before_the_wait_times_out_whose_outputs_are_built_past_it_wakes_the_run_as_1x_does()
    {
        var delivered = T.AddSeconds(25);
        WaitWorld Create() => TimedOutAt30(plan => plan.Trigger("w", ["k"], WaitTimeout), clock => Helpers.SlowFrom(clock, delivered));
        var machineWorld = Create();
        var driven = await new MachineReferenceDriver(
            machineWorld.World.World.WithStart(machineWorld.World.Begin()).WithDeliveries([new MachineDelivery(delivered, "k")])).RunAsync();
        var oneXWorld = Create();
        var engine = await ParkedOnOneXAsync(oneXWorld);
        oneXWorld.Clock.Advance(delivered - T);
        var waking = engine.WakeAsync(new ReeveWorkflow.Core.Hosting.WorkflowSuspensionWake
        {
            ExecutionLogId = engine.Journal.Opened.Single().Id, Reason = ReeveWorkflow.Core.Hosting.WorkflowSuspensionWakeReasons.Trigger,
        });
        await engine.PumpAsync(waking);
        await waking;
        var runs = new WaitRuns(driven, engine, machineWorld);

        var machine = WaitDifferential.MachineLines(runs);
        var oneX = WaitDifferential.OneXLines(runs);
        runs.Machine.Events.OfType<NodeWoke>().Should().ContainSingle().Which.Should().Match<NodeWoke>(
            woke => woke.Cause == MachineWakeCause.Trigger && woke.At == delivered + ReadTakes && woke.At > T + WaitTimeout);
        runs.Machine.Outcome.Should().BeOfType<Completed>();
        runs.OneX.Journal.Opened.Single().Status.Should().Be(WorkflowExecutionStatus.Succeeded, runs.OneX.Describe());
        machine.Steps.Should().Equal(oneX.Steps);
        machine.Log.Should().Equal(oneX.Log);
    }

    [Fact]
    public async Task A_recheck_asked_before_the_wait_times_out_that_holds_after_it_wakes_the_run()
    {
        var asked = T.AddSeconds(20);
        var world = TimedOutAt30(plan => plan.Recheck("w", TimeSpan.FromSeconds(10), timeout: WaitTimeout), clock => Helpers.SlowFrom(clock, asked, before: "no"));
        var waiting = await ParkedWithoutDeadlinesAsync(world, RecheckTimedOutAt30);
        world.Clock.Advance(asked - T);

        var answer = await world.World.Runner.ResumeAsync(world.Program, waiting, MachineDue.RecheckDue, world.World.Process.Services, CancellationToken.None);
        var applied = world.Clock.GetUtcNow();
        var woken = MachineCore.Apply(world.Program, world.Policy, waiting, answer!, applied).Image;

        answer.Should().BeOfType<Woken>().Which.Should().Match<Woken>(wake => wake.Cause == MachineWakeCause.Poll && wake.AskedAt == asked);
        applied.Should().BeAfter(T + WaitTimeout);
        woken.Pending.Should().NotBeOfType<RunImageWaiting>();
        MachineCore.Decide(world.Program, world.Policy, woken, applied).Should().BeOfType<InvokeLeaf>().Which.Node.NodeId.Should().Be("b");
    }

    [Fact]
    public async Task A_recheck_asked_before_the_wait_times_out_that_does_not_hold_is_taken_and_the_timeout_is_due_after_it()
    {
        var asked = T.AddSeconds(20);
        var world = TimedOutAt30(plan => plan.Recheck("w", TimeSpan.FromSeconds(10), timeout: WaitTimeout), clock => Helpers.SlowFrom(clock, asked, before: "no", after: "no"));
        var waiting = await ParkedWithoutDeadlinesAsync(world, RecheckTimedOutAt30);
        world.Clock.Advance(asked - T);

        var answer = await world.World.Runner.ResumeAsync(world.Program, waiting, MachineDue.RecheckDue, world.World.Process.Services, CancellationToken.None);
        var applied = world.Clock.GetUtcNow();
        var rechecked = MachineCore.Apply(world.Program, world.Policy, waiting, answer!, applied).Image;

        answer.Should().Be(new WaitRechecked(asked));
        applied.Should().BeAfter(T + WaitTimeout);
        rechecked.Pending.Should().BeOfType<RunImageWaiting>();
        MachineCore.Decide(world.Program, world.Policy, rechecked, applied).Should().BeOfType<ResumeLeaf>().Which.Due.Should().Be(MachineDue.TimedOut);
    }

    [Fact]
    public async Task An_answer_asked_after_the_wait_timed_out_is_refused_and_one_asked_outside_the_wait_is_refused_by_name()
    {
        var world = TimedOutAt30(plan => plan.Recheck("w", TimeSpan.FromSeconds(10), timeout: WaitTimeout), clock => _ => Helpers.Value("no"));
        var waiting = await ParkedWithoutDeadlinesAsync(world, RecheckTimedOutAt30);
        var applied = T.AddSeconds(40);

        var late = () => MachineCore.Apply(world.Program, world.Policy, waiting, new WaitRechecked(T + WaitTimeout), applied);
        var beforeThePark = () => MachineCore.Apply(world.Program, world.Policy, waiting, new WaitRechecked(T.AddSeconds(-1)), applied);
        var afterTheApply = () => MachineCore.Apply(world.Program, world.Policy, waiting, new WaitRechecked(applied.AddTicks(1)), applied);
        var faultedWithoutTheAsk = () => MachineCore.Apply(world.Program, world.Policy, waiting,
            new LeafFailed(new MachineLeafError("block-failed", null, "the wake faults", "WorkflowResumedFaultException", null, false, false, true), null), applied);
        var onALeafThatDoesNotWait = () => MachineCore.Apply(world.Program, world.Policy, AtTheFirstLeaf(world),
            new LeafFailed(new MachineLeafError("block-failed", null, "boom", "InvalidOperationException", null, false, false, true), null, AskedAt: T), T);

        late.Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.WaitAlreadyTimedOut);
        beforeThePark.Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.WakeAskedOutsideTheWait);
        afterTheApply.Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.WakeAskedOutsideTheWait);
        onALeafThatDoesNotWait.Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.WakeAskedOutsideTheWait);
        faultedWithoutTheAsk.Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.WakeAskedOutsideTheWait);
        MachineCore.Apply(world.Program, world.Policy, waiting, new WaitRechecked(T.AddSeconds(29)), applied).Image.Pending.Should().BeOfType<RunImageWaiting>();
    }

    private static RunImage AtTheFirstLeaf(WaitWorld world)
    {
        var image = MachineCore.Start(world.Program, world.Policy, world.World.Begin(), T).Image;
        var invoke = MachineCore.Decide(world.Program, world.Policy, image, T).Should().BeOfType<InvokeLeaf>().Subject;
        return MachineCore.Apply(world.Program, world.Policy, image, new LeafStarted(invoke.Node), T).Image;
    }

    [Fact]
    public async Task A_recheck_that_takes_time_is_asked_again_an_interval_after_the_last_check_began_and_times_out_as_1x_does_with_its_passes_at_their_fixed_rate()
    {
        WaitWorld Create() => TimedOutAt30(
            plan => plan.Recheck("w", TimeSpan.FromSeconds(10), timeout: WaitTimeout), clock => Helpers.TakingFourSecondsAfterThePark(clock, T.AddSeconds(25)));
        var machineWorld = Create();
        var driven = await new MachineReferenceDriver(machineWorld.World.World.WithStart(machineWorld.World.Begin())).RunAsync();
        var oneXWorld = Create();
        var engine = await ParkedOnOneXAsync(oneXWorld);
        foreach (var pass in new[] { 10, 20, 30 })
        {
            oneXWorld.Clock.Advance(T.AddSeconds(pass) - oneXWorld.Clock.GetUtcNow());
            var passing = engine.PassAsync();
            await engine.PumpAsync(passing);
            await passing;
        }

        var runs = new WaitRuns(driven, engine, machineWorld);

        var machine = WaitDifferential.MachineLines(runs);
        var oneX = WaitDifferential.OneXLines(runs);
        driven.Events.OfType<NodeWoke>().Should().ContainSingle().Which.Cause.Should().Be(MachineWakeCause.Timeout);
        driven.Outcome.Should().BeOfType<Completed>();
        engine.Journal.Opened.Single().Status.Should().Be(WorkflowExecutionStatus.Succeeded, engine.Describe());
        machine.Steps.Should().Equal(oneX.Steps);
        machine.Log.Should().Equal(oneX.Log);
    }

    [Fact]
    public async Task A_recheck_answered_after_its_next_check_was_due_is_asked_again_at_once_and_one_asked_before_it_was_due_is_refused()
    {
        var world = TimedOutAt30(plan => plan.Recheck("w", TimeSpan.FromSeconds(10)), clock => _ => Helpers.Value("no"));
        var waiting = await ParkedWithoutDeadlinesAsync(world, new RunImageWaitRecheck(TimeSpan.FromSeconds(10), new RunImageWaitCheck("Condition"), [], null));
        var asked = T.AddSeconds(5);
        var answered = T.AddSeconds(17);

        var rechecked = MachineCore.Apply(world.Program, world.Policy, waiting, new WaitRechecked(asked), answered).Image;

        rechecked.Pending.Should().BeOfType<RunImageWaiting>().Which.NextCheck.Should().Be(asked.AddSeconds(10));
        MachineCore.Decide(world.Program, world.Policy, rechecked, answered).Should().BeOfType<ResumeLeaf>().Which.Due.Should().Be(MachineDue.RecheckDue);
        MachineCore.Decide(world.Program, world.Policy, MachineCore.Apply(world.Program, world.Policy, waiting, new WaitRechecked(asked), asked.AddSeconds(1)).Image, asked.AddSeconds(1))
            .Should().BeOfType<Wait>().Which.WakeAt.Should().Be(asked.AddSeconds(10));
        var askedBeforeItWasDue = () => MachineCore.Apply(world.Program, world.Policy, rechecked, new WaitRechecked(asked.AddSeconds(9)), answered);
        askedBeforeItWasDue.Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.WaitNotDue);
        var polledBeforeItWasDue = () => MachineCore.Apply(world.Program, world.Policy, rechecked,
            new Woken(RunImageValues.Canonicalize(world.Program, MachineNodePath.Of("w"), new Dictionary<string, object?> { ["Out"] = "x" }).Json, MachineWakeCause.Poll, asked.AddSeconds(9)), answered);
        polledBeforeItWasDue.Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.WaitNotDue);
    }

    [Fact]
    public async Task A_resume_asked_before_its_recheck_or_its_time_is_due_is_refused_by_the_runner_and_an_answer_asked_before_it_by_the_core()
    {
        var world = TimedOutAt30(plan => plan.Recheck("w", TimeSpan.FromSeconds(10)), clock => _ => Helpers.Value("no"));
        var recheck = await ParkedWithoutDeadlinesAsync(world, new RunImageWaitRecheck(TimeSpan.FromSeconds(10), new RunImageWaitCheck("Condition"), [], null));
        var rechecked = MachineCore.Apply(world.Program, world.Policy, recheck, new WaitRechecked(T), T).Image;
        var until = await ParkedWithoutDeadlinesAsync(world, new RunImageWaitUntil(T.AddSeconds(10), 10_000));
        var fault = new MachineLeafError("block-failed", null, "the wake faults", "WorkflowResumedFaultException", null, false, false, true);
        var outputs = RunImageValues.Canonicalize(world.Program, MachineNodePath.Of("w"), new Dictionary<string, object?> { ["Out"] = "x" });
        var later = T.AddSeconds(12);

        var recheckTooEarly = () => world.World.Runner.ResumeAsync(world.Program, rechecked, MachineDue.RecheckDue, world.World.Process.Services, CancellationToken.None);
        var untilTooEarly = () => world.World.Runner.ResumeAsync(world.Program, until, MachineDue.UntilReached, world.World.Process.Services, CancellationToken.None);
        var failureOfAnEarlyRecheck = () => MachineCore.Apply(world.Program, world.Policy, rechecked, new LeafFailed(fault, null, MachineDue.RecheckDue, T.AddSeconds(5)), later);
        var failureOfAnEarlyTime = () => MachineCore.Apply(world.Program, world.Policy, until, new LeafFailed(fault, null, MachineDue.UntilReached, T.AddSeconds(5)), later);
        var wakeOfAnEarlyTime = () => MachineCore.Apply(world.Program, world.Policy, until, new Woken(outputs.Json, MachineWakeCause.Until, T.AddSeconds(5)), later);
        var untilDueAsARecheck = () => MachineCore.Apply(world.Program, world.Policy, until, new LeafFailed(fault, null, MachineDue.RecheckDue, T.AddSeconds(11)), later);
        var recheckDueAsAnUntil = () => MachineCore.Apply(world.Program, world.Policy, rechecked, new LeafFailed(fault, null, MachineDue.UntilReached, T.AddSeconds(11)), later);

        (await recheckTooEarly.Should().ThrowAsync<MachineStepException>()).Which.Code.Should().Be(MachineRules.WaitNotDue);
        (await untilTooEarly.Should().ThrowAsync<MachineStepException>()).Which.Code.Should().Be(MachineRules.WaitNotDue);
        failureOfAnEarlyRecheck.Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.WaitNotDue);
        failureOfAnEarlyTime.Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.WaitNotDue);
        wakeOfAnEarlyTime.Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.WaitNotDue);
        recheckDueAsAnUntil.Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.InputNotExpected);
        untilDueAsARecheck.Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.InputNotExpected);
        MachineCore.Apply(world.Program, world.Policy, rechecked, new LeafFailed(fault, null, MachineDue.RecheckDue, T.AddSeconds(10)), later)
            .Events.OfType<NodeFinished>().Should().ContainSingle();
        MachineCore.Apply(world.Program, world.Policy, until, new LeafFailed(fault, null, MachineDue.UntilReached, T.AddSeconds(10)), later)
            .Events.OfType<NodeFinished>().Should().ContainSingle();
    }
}
