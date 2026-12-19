using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineWaitGapTests
{
    private static readonly DateTimeOffset T = CoreWorld.Start;

    private static readonly MachineNodePath W = MachineNodePath.Of("w");

    private sealed class Helpers : IHelperResolver
    {
        public Func<CancellationToken, Task<IReadOnlyDictionary<HelperPath, object?>>> Read { get; set; } = _ => Task.FromResult<IReadOnlyDictionary<HelperPath, object?>>(new Dictionary<HelperPath, object?>());

        public ValueTask<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>> CheckAsync(IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>>(paths.ToDictionary(path => path, _ => new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "String")));

        public async ValueTask<IReadOnlyDictionary<HelperPath, object?>> ReadAsync(IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            await Read(cancellationToken).ConfigureAwait(false);

        public static Task<IReadOnlyDictionary<HelperPath, object?>> Value(string value) =>
            Task.FromResult<IReadOnlyDictionary<HelperPath, object?>>(new Dictionary<HelperPath, object?> { [new HelperPath(["k"])] = value });

        public static async Task<IReadOnlyDictionary<HelperPath, object?>> Hang(CancellationToken token)
        {
            var done = new TaskCompletionSource<IReadOnlyDictionary<HelperPath, object?>>();
            using var registration = token.Register(() => done.TrySetCanceled(token));
            return await done.Task.ConfigureAwait(false);
        }
    }

    private sealed class NoPaths : IExpressionNamespaceStaticCheck
    {
        public string Namespace => "ctx";

        public NamespacePathCheckAnswer CheckWithKeyType(IReadOnlyList<string> segments) => NamespacePathCheckAnswer.No;
    }

    private sealed class Quiet : IExpressionNamespaceResolver
    {
        public string Namespace => "ctx";

        public ResolveResult Resolve(string[] segments) => ResolveResult.Failed();
    }

    private static WaitWorld Rechecking(Helpers helpers, TimeSpan? timeout = null, IReadOnlyCollection<string>? keys = null) => WaitWorlds.Chain(
        ["w"], _ => true, (plan, _) => plan.Recheck("w", TimeSpan.FromSeconds(10), keys, timeout),
        node => CoreWorld.Configure(node, ("Condition", "expr:${helper.k} == \"hv\"")), helpers: helpers);

    private static async Task<RunImage> WaitingAsync(WaitWorld world, MachineRunStart? start = null, int steps = 2)
    {
        start ??= world.World.Begin();
        var run = MachineReferenceDriver.Begin(world.World.World.WithStart(start), new MachineDriverOptions(), MachineCoreAdapter.Factory, null, 0);
        run.Start(start);
        await run.ContinueAsync(steps, CancellationToken.None);
        run.Image.Pending.Should().BeOfType<RunImageWaiting>();
        return run.Image;
    }

    [Fact]
    public async Task A_recheck_whose_helper_read_hangs_past_the_window_answers_that_it_ran_out_and_the_core_applies_the_deadline()
    {
        var helpers = new Helpers { Read = _ => Helpers.Value("hv") };
        var world = Rechecking(helpers);
        var start = world.World.Begin(timeoutSeconds: 60);
        var image = await WaitingAsync(world, start);
        helpers.Read = Helpers.Hang;

        var answer = await MachineReferenceDriver.RunRunnerAsync(
            world.World.World, "the recheck", () => world.World.Runner.ResumeAsync(world.Program, image, MachineDue.RecheckDue, world.World.Process.Services, CancellationToken.None));

        var ranOut = answer.Should().BeOfType<WakeRanOut>().Subject;
        ranOut.StartedAt.Should().Be(T);
        world.Clock.GetUtcNow().Should().Be(T.AddSeconds(60));
        var applied = MachineCore.Apply(world.Program, world.Policy, image, ranOut, world.Clock.GetUtcNow());
        MachineCore.Decide(world.Program, world.Policy, applied.Image, world.Clock.GetUtcNow()).Should().Be(new Finished(new TimedOut(60)));
    }

    [Fact]
    public async Task A_recheck_whose_helper_read_gives_up_on_its_own_is_asked_again_and_a_delivery_leaves_the_wait_as_it_is()
    {
        var helpers = new Helpers { Read = _ => Helpers.Value("hv") };
        var world = Rechecking(helpers, keys: ["dep"]);
        var image = await WaitingAsync(world);
        helpers.Read = _ => throw new OperationCanceledException("the read gave up");

        var due = await world.World.Runner.ResumeAsync(world.Program, image, MachineDue.RecheckDue, world.World.Process.Services, CancellationToken.None);
        var delivered = await world.World.Runner.DeliverAsync(world.Program, image, new MachineWakeDelivery("dep"), world.World.Process.Services, CancellationToken.None);

        due.Should().BeOfType<WaitRechecked>();
        delivered.Should().BeNull();
    }

    [Theory]
    [InlineData("rethrow")]
    [InlineData("suspended")]
    public async Task A_block_whose_resumed_outputs_throw_what_no_error_policy_may_handle_fails_the_node_and_the_core_takes_the_answer(string data)
    {
        var world = WaitWorlds.Trigger(null, "w");
        var image = await WaitingAsync(world, steps: 2);
        Task<MachineInput?> Deliver(string data) => world.World.Runner.DeliverAsync(
            world.Program, image, new MachineWakeDelivery("k", new Dictionary<string, object?> { ["data"] = data }), world.World.Process.Services, CancellationToken.None);

        var answer = (await Deliver(data)).Should().BeOfType<LeafFailed>().Subject;
        var applied = MachineCore.Apply(world.Program, world.Policy, image, answer, world.Clock.GetUtcNow());

        (answer.Error.ExceptionType, answer.Error.EscapesPolicy).Should().Be((nameof(WorkflowResumedFaultException), false), "1.x wraps what the block's resumed outputs throw as a fault of the node");
        applied.Image.Ending!.Kind.Should().Be(RunImageEndingKind.Failed);
    }

    [Fact]
    public async Task On_the_real_engine_a_cancellation_while_a_wake_builds_its_outputs_leaves_the_row_taken_and_the_run_stranded()
    {
        var world = WaitWorlds.Trigger(null, "w");
        var engine = ParkEngineWorld.Create(world.World.Root, world.World.World.NewBlocks(), world.Clock);
        var started = engine.StartAsync(new Dictionary<string, object?> { ["Name"] = "n" });
        await engine.PumpAsync(started);
        await started;
        var run = engine.Journal.Opened.Single();
        world.Clock.Advance(TimeSpan.FromMinutes(1));

        var waking = engine.WakeAsync(new ReeveWorkflow.Core.Hosting.WorkflowSuspensionWake
        {
            ExecutionLogId = run.Id, Reason = ReeveWorkflow.Core.Hosting.WorkflowSuspensionWakeReasons.Trigger,
            Data = new Dictionary<string, object?> { ["data"] = "cancel" },
        });
        await engine.PumpAsync(waking);
        var taken = await waking;
        var pass = engine.PassAsync();
        await engine.PumpAsync(pass);
        await pass;

        taken.Should().Be(0, "the waker reports the wake as not taken");
        engine.Suspensions.Rows.Should().ContainSingle().Which.Should().Match<ParkSuspensions.Row>(
            row => row.Status != ReeveWorkflow.Core.Model.WorkflowSuspensionStatus.Suspended && row.TakeCount == 1, "the row stays taken");
        engine.Journal.Opened.Single().Status.Should().Be(ReeveWorkflow.Core.Model.WorkflowExecutionStatus.Running, engine.Describe());
        engine.Journal.DetailsOf(run.Id).SelectMany(segment => segment.Steps).Should().ContainSingle("only the park was recorded; the node never finished");
    }

    [Fact]
    public async Task A_block_whose_resumed_outputs_give_up_or_fault_fails_the_node_and_a_cancelled_caller_is_obeyed()
    {
        var world = WaitWorlds.Trigger(null, "w");
        var image = await WaitingAsync(world, steps: 2);
        MachineInput? Answer(string data) => world.World.Runner.DeliverAsync(
            world.Program, image, new MachineWakeDelivery("k", new Dictionary<string, object?> { ["data"] = data }), world.World.Process.Services, CancellationToken.None).GetAwaiter().GetResult();

        var cancelled = Answer("cancel").Should().BeOfType<LeafFailed>().Subject.Error;
        var faulted = Answer("fault").Should().BeOfType<LeafFailed>().Subject.Error;
        using var stop = new CancellationTokenSource();
        await stop.CancelAsync();
        var obeyed = () => world.World.Runner.DeliverAsync(
            world.Program, image, new MachineWakeDelivery("k", new Dictionary<string, object?> { ["data"] = "ok" }), world.World.Process.Services, stop.Token);

        (cancelled.Code, cancelled.Retryable, cancelled.EscapesPolicy).Should().Be(("block-failed", false, false));
        faulted.ExceptionType.Should().Be("WorkflowResumedFaultException");
        await obeyed.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_host_lookup_that_fails_while_a_wake_is_prepared_is_refused_by_name_and_a_recheck_is_asked_again_instead()
    {
        var failing = false;
        var space = new WorkflowExpressionNamespace("ctx", 1, new NoPaths(),
            (_, _) => failing ? throw new InvalidOperationException("the directory is down") : Task.FromResult<IExpressionNamespaceResolver>(new Quiet()));
        var trigger = WaitWorlds.Chain(["w"], _ => true, (plan, _) => plan.Trigger("w", ["k"], TimeSpan.FromSeconds(30)), namespaces: [space]);
        var recheck = WaitWorlds.Chain(
            ["w"], _ => true, (plan, _) => plan.Recheck("w", TimeSpan.FromSeconds(10)), node => CoreWorld.Configure(node, ("Condition", "expr:1 == 1")), namespaces: [space]);
        var triggerImage = await WaitingAsync(trigger);
        var recheckImage = await WaitingAsync(recheck);
        failing = true;
        trigger.Clock.Advance(TimeSpan.FromSeconds(30));

        var timedOut = () => trigger.World.Runner.ResumeAsync(trigger.Program, triggerImage, MachineDue.TimedOut, trigger.World.Process.Services, CancellationToken.None);
        var again = await recheck.World.Runner.ResumeAsync(recheck.Program, recheckImage, MachineDue.RecheckDue, recheck.World.Process.Services, CancellationToken.None);

        (await timedOut.Should().ThrowAsync<MachineStepException>()).Which.Code.Should().Be(MachineRules.WakeLookupFailed);
        again.Should().BeOfType<WaitRechecked>();
    }

    [Fact]
    public async Task A_sleep_whose_outputs_the_cap_refuses_fails_the_node_at_the_park_where_1x_fails_it_after_the_sleep()
    {
        var machineWorld = WaitPrograms.Sleep(5000, maxOutputBytes: 30);
        var driven = await new MachineReferenceDriver(machineWorld.World.World.WithStart(machineWorld.World.Begin())).RunAsync();
        var oneXWorld = WaitPrograms.Sleep(5000, maxOutputBytes: 30);
        var oneX = await MachineOneXRunner.RunAsync(oneXWorld.World.World);

        var machineStep = driven.Events.OfType<NodeFinished>().Single(finished => finished.Node.NodeId == "s");
        var machineLines = MachineHistory.Steps(driven.Events, 1).Where(line => line.StartsWith("s|", StringComparison.Ordinal)).ToList();
        var oneXLines = MachineHistory.Steps(oneX.Attempts[0]).Where(line => line.StartsWith("s|", StringComparison.Ordinal)).ToList();

        driven.Outcome.Should().BeOfType<Failed>();
        oneX.Outputs.Should().BeNull();
        machineLines.Should().Equal(oneXLines, "the step lines of the sleep node are the same on both sides");
        machineLines.Should().ContainSingle().Which.Should().StartWith("s|WaitForDuration|Failed|block-output-too-large: the outputs");
        driven.Events.OfType<NodeWaiting>().Should().BeEmpty("the machine fails the node before it waits");
        machineStep.At.Should().Be(T);
        (oneXWorld.Clock.GetUtcNow() - T).Should().BeGreaterThan(TimeSpan.FromSeconds(4.9), "1.x sleeps its 5 s and fails the node when the outputs come out");
        machineWorld.Clock.GetUtcNow().Should().Be(T, "the machine's clock never moved");
    }
}
