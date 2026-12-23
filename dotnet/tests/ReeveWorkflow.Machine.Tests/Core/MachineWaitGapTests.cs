using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;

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

    [Fact]
    public async Task Delivered_data_does_not_overwrite_how_the_wake_says_the_wait_ended()
    {
        var world = CoreWorld.Custom(
            Graph([StartNode(), Node("w", EchoWait.Id), Node("out", WorkflowGraphHelpers.WorkflowOutputBlockTypeId)], [Edge("e0", "start", "w"), Edge("e1", "w", "out", ("Outcome", "Result"))]),
            Support.MachineFixtures.ChainSignature, extraBlocks: [new EchoWait()]);
        var run = MachineReferenceDriver.Begin(world.World.WithStart(world.Begin()), new MachineDriverOptions(), MachineCoreAdapter.Factory, null, 0);
        run.Start(world.Begin());
        await run.ContinueAsync(2, CancellationToken.None);

        var answer = await world.Runner.DeliverAsync(
            world.Program, run.Image,
            new MachineWakeDelivery("k", new Dictionary<string, object?> { ["outcome"] = "timed_out", ["_resumeReason"] = "poll" }),
            world.Process.Services, CancellationToken.None);

        var outputs = answer.Should().BeOfType<Woken>().Subject.Outputs;
        (outputs["Outcome"].GetString(), outputs["_resumeReason"].GetString()).Should().Be(("satisfied", "trigger"));
    }

    private sealed class EchoWait : IWorkflowBlockFactory, IWorkflowBlockPlugin, IWorkflowLeafWaits
    {
        public const string Id = "echo-wait";

        public string BlockTypeId => Id;

        public string DisplayName => Id;

        public string Description => "";

        public string Category => "test";

        public bool CanSuspend => true;

        public IReadOnlyCollection<BlockPortDefinition> Inputs => [];

        public IReadOnlyCollection<BlockPortDefinition> Outputs =>
        [
            new("Outcome", "Outcome", PortValueType.String, false),
            new("_resumeReason", "Reason", PortValueType.String, false),
        ];

        public IWorkflowBlockPlugin Create() => this;

        public Task<WorkflowLeafAnswer> ExecuteOrWaitAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
            Task.FromResult(WorkflowLeafAnswer.Wait(new WorkflowWaitTrigger(["k"], null, null, null)));

        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
            throw new WorkflowBlockNotExecutableException(Id);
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

        var answer = (await Deliver(data)).Should().BeOfType<WakeFailed>().Subject;
        var applied = MachineCore.Apply(world.Program, world.Policy, image, answer, world.Clock.GetUtcNow());

        (answer.Error.ExceptionType, answer.Error.EscapesPolicy).Should().Be((nameof(WorkflowResumedFaultException), false), "the machine wraps what the block's resumed outputs throw as a fault of the node");
        applied.Image.Ending!.Kind.Should().Be(RunImageEndingKind.Failed);
    }

    [Fact]
    public async Task A_block_whose_resumed_outputs_give_up_or_fault_fails_the_node_and_a_cancelled_caller_is_obeyed()
    {
        var world = WaitWorlds.Trigger(null, "w");
        var image = await WaitingAsync(world, steps: 2);
        MachineInput? Answer(string data) => world.World.Runner.DeliverAsync(
            world.Program, image, new MachineWakeDelivery("k", new Dictionary<string, object?> { ["data"] = data }), world.World.Process.Services, CancellationToken.None).GetAwaiter().GetResult();

        var cancelled = Answer("cancel").Should().BeOfType<WakeFailed>().Subject.Error;
        var faulted = Answer("fault").Should().BeOfType<WakeFailed>().Subject.Error;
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
    public async Task A_sleep_whose_outputs_the_cap_refuses_fails_the_node_at_the_park()
    {
        var machineWorld = WaitPrograms.Sleep(5000, maxOutputBytes: 30);

        var driven = await new MachineReferenceDriver(machineWorld.World.World.WithStart(machineWorld.World.Begin())).RunAsync();

        driven.Outcome.Should().BeOfType<MachineOutcome.Failed>();
        MachineHistory.Steps(driven.Events, 1).Where(line => line.StartsWith("s|", StringComparison.Ordinal)).Should().Equal(
            """s|WaitForDuration|Failed|block-output-too-large: the outputs of node 's' are larger than the 30-byte limit on one node's outputs.|{"blockTypeId":"WaitForDuration","caughtBy":null,"message":"block-output-too-large: the outputs of node \u0027s\u0027 are larger than the 30-byte limit on one node\u0027s outputs.","nodeId":"s","policy":"FailWorkflow","timestampUtc":"2026-12-17T10:30:00\u002B00:00","type":"WorkflowNodeOutputTooLargeException"}|{"DurationMs":5000}|-""");
        driven.Events.OfType<NodeWaiting>().Should().BeEmpty("the machine fails the node before it waits");
        driven.Events.OfType<NodeFinished>().Single(finished => finished.Node.NodeId == "s").At.Should().Be(T);
        machineWorld.Clock.GetUtcNow().Should().Be(T, "the machine's clock never moved");
    }
}
