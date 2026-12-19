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

    private sealed class Helpers : IHelperResolver
    {
        public Func<CancellationToken, IReadOnlyDictionary<HelperPath, object?>> Read { get; set; } = _ => Value();

        public ValueTask<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>> CheckAsync(IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>>(paths.ToDictionary(path => path, _ => new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "String")));

        public ValueTask<IReadOnlyDictionary<HelperPath, object?>> ReadAsync(IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Read(cancellationToken));

        public static IReadOnlyDictionary<HelperPath, object?> Value() => new Dictionary<HelperPath, object?> { [new HelperPath(["k"])] = "hv" };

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
        return MachineCore.Apply(world.Program, world.Policy, started, new LeafWaits(spec), T).Image;
    }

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
            new LeafFailed(new MachineLeafError("block-failed", null, "later", "InvalidOperationException", null, false, false, true)), failedAt).Image;
        var begun = AttemptSteps.Begin(world.Program, world.Policy, restarting);
        var cancelled = MachineCore.Apply(world.Program, world.Policy, restarting, new Cancel(), failedAt.AddSeconds(30)).Image;

        restarting.Pending.Should().BeOfType<RunImageRestarting>();
        restarting.Restart.Should().NotBeNull("the wake is the point the next attempt begins at");
        restarting.Ip.Should().Be(restarting.Restart!.Ip).And.NotBe(0);
        MachineCore.Decide(world.Program, world.Policy, begun.Image, AttemptSteps.NotBeforeOf(restarting)).Should().BeOfType<InvokeLeaf>().Which.Node.Should().Be(c);
        cancelled.Ending!.Kind.Should().Be(RunImageEndingKind.Cancelled);
    }
}
