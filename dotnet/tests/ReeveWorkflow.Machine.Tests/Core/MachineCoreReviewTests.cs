using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Tests.Leaf;
using ReeveWorkflow.Machine.Tests.Support;
using static ReeveWorkflow.Machine.Tests.Core.CoreWorld;

using ReeveWorkflow.Machine.Testing;
namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineCoreReviewTests
{
    private static readonly MachineNodePath A = MachineNodePath.Of("a");

    internal sealed class Helpers(FakeTimeProvider clock, TimeSpan advance, Exception? fail = null) : IHelperResolver
    {
        public ValueTask<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>> CheckAsync(
            IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>>(
                paths.ToDictionary(path => path, _ => new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "String")));

        public ValueTask<IReadOnlyDictionary<HelperPath, object?>> ReadAsync(
            IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken)
        {
            clock.Advance(advance);
            return fail is null
                ? ValueTask.FromResult<IReadOnlyDictionary<HelperPath, object?>>(paths.ToDictionary(path => path, _ => (object?)"hv"))
                : ValueTask.FromException<IReadOnlyDictionary<HelperPath, object?>>(fail);
        }
    }

    private sealed class NoPaths : IExpressionNamespaceStaticCheck
    {
        public string Namespace => "ctx";

        public NamespacePathCheckAnswer CheckWithKeyType(IReadOnlyList<string> segments) => NamespacePathCheckAnswer.No;
    }

    private static HashSet<string> Keys(RunImage image) => [.. image.LiveValues.Select(value => $"{value.Node.ToMachine()}.{value.Output}")];

    private static (CoreWorld World, RunImage Image, InvokeLeaf Invoke) Ready(CoreWorld world, int? timeoutSeconds = null)
    {
        var image = MachineCore.Start(world.Linked, world.Policy, world.Begin(timeoutSeconds: timeoutSeconds), Start).Image;
        var invoke = (InvokeLeaf)MachineCore.Decide(world.Program, world.Policy, image, Start);
        image = MachineCore.Apply(world.Program, world.Policy, image, new LeafStarted(invoke.Node), Start).Image;
        return (world, image, invoke);
    }

    private static CoreWorld WithHelper(IHelperResolver helpers, FakeTimeProvider clock, Action<WorkflowNodeDefinition>? tune = null) =>
        Chain(["a"], node =>
        {
            Configure(node, ("Other", "expr:${helper.k}"));
            tune?.Invoke(node);
        }, helpers: helpers, clock: clock);

    [Fact]
    public async Task Two_skips_that_fan_into_one_node_leave_the_node_in_the_skipped_set_once_as_1x_does()
    {
        var oneX = await MachineOneXRunner.RunAsync(MachineCoreDrivenTests.FanIn().World);
        var world = MachineCoreDrivenTests.FanIn();
        var image = MachineCore.Start(world.Linked, world.Policy, world.Begin(), Start).Image;
        var error = new MachineLeafError("block-failed", null, "boom", "InvalidOperationException", null, false, false, true);
        foreach (var node in new[] { "a", "b" })
        {
            image = MachineCore.Apply(world.Program, world.Policy, image, new LeafStarted(MachineNodePath.Of(node)), Start).Image;
            image = MachineCore.Apply(world.Program, world.Policy, image, new LeafFailed(error, null), Start).Image;
            image = RunImageSerializer.Deserialize(RunImageSerializer.Serialize(image).Utf8Json);
        }

        var machine = await new MachineReferenceDriver(MachineCoreDrivenTests.FanIn().World).RunAsync(world.Begin());

        image.Skipped.Should().Equal(RunImageNodePath.Of(MachineNodePath.Of("c")));
        MachineHistory.Steps(machine.Events, 1).Should().Equal(MachineHistory.Steps(oneX.Attempts[0]));
        MachineHistory.Log(machine.Events, 1).Should().Equal(MachineHistory.Log(oneX.Attempts[0]));
    }

    [Fact]
    public void The_skipped_set_is_the_sorted_union_of_what_each_skip_adds()
    {
        var world = MachineCoreDrivenTests.FanIn();
        var image = MachineCore.Start(world.Linked, world.Policy, world.Begin(), Start).Image;
        var error = new MachineLeafError("block-failed", null, "boom", "InvalidOperationException", null, false, false, true);
        image = MachineCore.Apply(world.Program, world.Policy, image, new LeafStarted(A), Start).Image;

        var afterA = MachineCore.Apply(world.Program, world.Policy, image, new LeafFailed(error, null), Start).Image;

        var afterB = MachineCore.Apply(world.Program, world.Policy,
            MachineCore.Apply(world.Program, world.Policy, afterA, new LeafStarted(MachineNodePath.Of("b")), Start).Image,
            new LeafFailed(error, null), Start).Image;

        afterA.Skipped.Should().Equal(RunImageNodePath.Of(MachineNodePath.Of("c")));
        afterB.Skipped.Should().Equal(RunImageNodePath.Of(MachineNodePath.Of("c")));
        afterB.Ip.Should().Be(world.Program.IndexOf("d"));
    }

    [Fact]
    public async Task A_timeout_that_is_exhausted_keeps_the_inputs_the_leaf_ran_with_as_1x_does()
    {
        void Tune(WorkflowNodeDefinition node)
        {
            if (node.Id == "b")
            {
                Configure(node, ("timeoutSeconds", 5), ("retryEnabled", false));
                node.ErrorPolicy = new NodeErrorConfig(NodeErrorPolicy.Skip);
            }
        }

        var seen = Chain(["a", "b"], Tune);
        seen.State.Hang("b");
        var oneX = await MachineOneXRunner.RunAsync(seen.World);
        var world = Chain(["a", "b"], Tune);
        world.State.Hang("b");

        var machine = await new MachineReferenceDriver(world.World).RunAsync(world.Begin());

        MachineHistory.Steps(machine.Events, 1).Should().Equal(MachineHistory.Steps(oneX.Attempts[0]));
        machine.Events.OfType<NodeFinished>().Single(step => step.Node.NodeId == "b").Inputs!["In"].GetString().Should().Be("a(n)");
    }

    [Fact]
    public void A_run_image_missing_a_member_of_the_current_format_is_refused()
    {
        var world = Chain(["a"]);
        var (_, image, _) = Ready(world);
        var json = JsonNode.Parse(RunImageSerializer.Serialize(image).Utf8Json)!.AsObject();
        var variants = new Action<JsonObject>[]
        {
            root => root.Remove("run"),
            root => root["pending"]!.AsObject().Remove("at"),
            root => root["leafStates"]![0]!.AsObject().Remove("startedAt"),
        };

        foreach (var cut in variants)
        {
            var copy = JsonNode.Parse(json.ToJsonString())!.AsObject();
            cut(copy);
            var read = () => RunImageSerializer.Deserialize(copy.ToJsonString());
            read.Should().Throw<RunImageException>().Which.Code.Should().Be(RunImageRules.FormatUnknown);
        }
    }

    [Fact]
    public async Task The_leaf_timer_is_what_is_left_of_the_run_deadline_after_the_binding_took_its_time()
    {
        var clock = new FakeTimeProvider(Start);
        var world = WithHelper(new Helpers(clock, TimeSpan.FromSeconds(6)), clock);
        DateTimeOffset? cancelledAt = null;
        world.State.Behaviours["a"] = async call =>
        {
            call.Token.Register(() => cancelledAt = clock.GetUtcNow());
            await Task.Delay(Timeout.InfiniteTimeSpan, call.Token);
            return new Dictionary<string, object?>();
        };
        var (_, image, invoke) = Ready(world, timeoutSeconds: 10);

        var running = world.Runner.RunAsync(world.Program, image, invoke, world.NewServices(), CancellationToken.None);
        await world.State.Entered("a").WaitAsync();
        clock.Advance(TimeSpan.FromSeconds(4));
        clock.Advance(TimeSpan.FromSeconds(6));

        (await running).Should().BeOfType<LeafTimedOut>();
        cancelledAt.Should().Be(Start.AddSeconds(10));
    }

    [Fact]
    public async Task A_host_lookup_that_is_cancelled_while_the_caller_is_not_fails_the_leaf_and_a_cancelled_caller_is_obeyed()
    {
        var failing = new WorkflowExpressionNamespace("ctx", 1, new NoPaths(),
            (_, _) => throw new OperationCanceledException("the lookup gave up"));
        var world = Chain(["a"], namespaces: [failing]);
        var (_, image, invoke) = Ready(world);

        var answer = await world.Runner.RunAsync(world.Program, image, invoke, world.NewServices(), CancellationToken.None);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var obeyed = () => world.Runner.RunAsync(world.Program, image, invoke, world.NewServices(), cancelled.Token);

        var error = answer.Should().BeOfType<LeafFailed>().Subject.Error;
        (error.Code, error.EscapesPolicy, error.Retryable, error.ExceptionType)
            .Should().Be(("block-failed", false, true, nameof(OperationCanceledException)));
        await obeyed.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_helper_read_that_fails_or_is_cancelled_while_the_caller_is_not_is_the_refusal_1x_makes_and_the_step_keeps_its_inputs()
    {
        var failures = new Exception[] { new TaskCanceledException("the read gave up"), new HttpRequestException("the read gave up") };
        foreach (var failure in failures)
        {
            var clock = new FakeTimeProvider(Start);
            var world = WithHelper(new Helpers(clock, TimeSpan.Zero, failure), clock, node =>
            {
                node.ErrorPolicy = new NodeErrorConfig(NodeErrorPolicy.Skip);
                Configure(node, ("retryCount", 0));
            });
            var (_, image, invoke) = Ready(world);

            var answer = await world.Runner.RunAsync(world.Program, image, invoke, world.NewServices(), CancellationToken.None);
            var step = MachineCore.Apply(world.Program, world.Policy, image, answer, Start);

            var error = answer.Should().BeOfType<LeafFailed>().Subject.Error;
            var expected = WorkflowNodeInputs.HelperReadFailure(((MachineLeaf)world.Program.Instructions[0]).Compiled, failure);
            (error.Code, error.Category, error.Message, error.ExceptionType, error.EscapesPolicy, error.Retryable)
                .Should().Be((WorkflowFailureCoding.Of(expected).Code, WorkflowFailureCoding.Of(expected).Category, expected.Message,
                    nameof(ExpressionEvaluationException), false, failure is OperationCanceledException));
            error.Message.Should().StartWith("Reading helper values for node 'a' failed: ").And.Contain(failure.GetType().Name);
            step.Events.OfType<NodeFinished>().Single().Inputs!["In"].GetString().Should().Be("n");
        }

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var clockOfCancelled = new FakeTimeProvider(Start);
        var cancelledWorld = WithHelper(new Helpers(clockOfCancelled, TimeSpan.Zero, new TaskCanceledException("gave up")), clockOfCancelled);
        var (_, readyImage, readyInvoke) = Ready(cancelledWorld);
        var obeyed = () => cancelledWorld.Runner.RunAsync(cancelledWorld.Program, readyImage, readyInvoke, cancelledWorld.NewServices(), cancelled.Token);
        await obeyed.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_host_lookup_that_times_out_is_attempted_again_by_the_run_retry_policy()
    {
        var failing = new WorkflowExpressionNamespace("ctx", 1, new NoPaths(),
            (_, _) => throw new OperationCanceledException("the lookup gave up"));
        var world = Chain(["a"], namespaces: [failing]);
        var retry = new WorkflowRetryPolicy { MaxAttempts = 2, InitialDelayMs = 0 };

        var machine = await new MachineReferenceDriver(world.World).RunAsync(world.Begin(retry: retry));

        machine.Outcome.Should().BeOfType<MachineOutcome.Failed>().Which.Failure.ExceptionType.Should().Be(nameof(OperationCanceledException));
        machine.Events.OfType<RunStarted>().Should().HaveCount(2);
    }

    [Fact]
    public async Task A_leaf_whose_run_deadline_passed_while_it_was_bound_never_reaches_its_block()
    {
        var clock = new FakeTimeProvider(Start);
        var world = WithHelper(new Helpers(clock, TimeSpan.FromSeconds(10)), clock);
        var (_, image, invoke) = Ready(world, timeoutSeconds: 10);

        var answer = await world.Runner.RunAsync(world.Program, image, invoke, world.NewServices(), CancellationToken.None);

        answer.Should().BeOfType<LeafTimedOut>().Which.ObservedInputs!["In"].GetString().Should().Be("n");
        world.State.CallsOf("a").Should().Be(0);
        MachineCore.Apply(world.Program, world.Policy, image, answer, clock.GetUtcNow()).Image.Ending!.Kind.Should().Be(RunImageEndingKind.TimedOut);
    }

    [Theory]
    [InlineData("definition")]
    [InlineData("suspend")]
    public async Task A_failure_1x_never_attempts_again_is_not_attempted_again(string kind)
    {
        var world = Chain(["a", "b"]);
        world.State.Throw("b", _ => kind == "definition"
            ? new InvalidWorkflowDefinitionException("the block cannot run this")
            : new WorkflowSuspendException(new SuspendResult(WorkflowSuspensionKind.Sleep, "{}", Start)));
        var retry = new WorkflowRetryPolicy { MaxAttempts = 3, InitialDelayMs = 0 };

        var machine = await new MachineReferenceDriver(world.World).RunAsync(world.Begin(retry: retry));

        machine.Outcome.Should().BeOfType<MachineOutcome.Failed>();
        machine.Events.OfType<RunStarted>().Should().ContainSingle();
        world.State.CallsOf("a").Should().Be(1);
    }

    [Fact]
    public async Task A_block_that_is_not_registered_is_logged_before_the_run_fails_as_1x_logs_it()
    {
        var world = Chain(["a"]);
        var oneX = await MachineOneXRunner.RunAsync(world.World, blocks: LeafWorld.BlocksWith());
        var bare = new MachineLeafRunner(LeafWorld.BlocksWith(), NullLoggerFactory.Instance, NullHelperResolver.Instance, world.Options, TimeSpan.FromSeconds(5));
        var (_, image, invoke) = Ready(world);

        var failed = await bare.RunAsync(world.Program, image, invoke, world.NewServices(), CancellationToken.None);
        var step = MachineCore.Apply(world.Program, world.Policy, image, failed, Start);

        oneX.Last.Failure.Should().BeOfType<InvalidBlockTypeException>();
        MachineHistory.Log(step.Events, 1).Should().Equal(MachineHistory.Log(oneX.Attempts[0])).And.Equal("a|Error|Block type 'script' not found.");
        step.Events.Last().Should().BeOfType<RunFinished>();
        step.Events.OfType<NodeFinished>().Should().BeEmpty();
    }

    [Fact]
    public void A_program_that_holds_a_try_exit_with_no_enter_is_refused_by_name_when_it_is_built()
    {
        var world = Chain(["a"]);
        var stray = TryPrograms.Of("try: Try completes, Catch is skipped and Finally runs").World().Program.Instructions.OfType<MachineTryExit>().First();
        var instructions = new MachineInstruction[] { world.Program.Instructions[0], stray, world.Program.Instructions[1] };

        var build = () => new MachineProgram(world.Program.Versions, instructions, instructions.Select(_ => new MachineLiveness([], [])).ToList());

        build.Should().Throw<MachineLoweringException>().Which.Code.Should().Be(MachineLoweringRules.TryLayoutMalformed);
    }

    [Fact]
    public void An_image_keeps_exactly_the_values_a_later_leaf_reads()
    {
        var world = Chain(["a", "b", "c"]);
        var (_, image, a) = Ready(world);
        var outputs = RunImageValues.Canonicalize(world.Program, A, new Dictionary<string, object?> { ["Out"] = "x", ["Extra"] = "y" });

        var afterA = MachineCore.Apply(world.Program, world.Policy, image, new LeafCompleted(outputs.Json, null), Start).Image;

        a.Node.Should().Be(A);
        Keys(afterA).Should().BeEquivalentTo(["a.Out"]);
        Keys(MachineCore.Start(world.Linked, world.Policy, world.Begin(), Start).Image).Should().BeEmpty();
    }

    [Fact]
    public void A_resumed_leaf_past_the_run_deadline_is_a_timeout_not_a_second_run()
    {
        var world = Chain(["a"]);
        var (_, image, _) = Ready(world, timeoutSeconds: 10);
        var resumed = RunImageSerializer.Deserialize(RunImageSerializer.Serialize(image).Utf8Json);

        var action = MachineCore.Decide(world.Program, world.Policy, resumed, Start.AddSeconds(10));

        action.Should().Be(new Advance(new RunDeadlineReached()));
        MachineCore.Decide(world.Program, world.Policy, resumed, Start.AddSeconds(9)).Should().BeOfType<InvokeLeaf>();
    }

    [Fact]
    public void A_failure_that_escapes_the_policy_after_the_deadline_is_a_timeout_not_a_failure()
    {
        var world = Chain(["a"]);
        var (_, image, _) = Ready(world, timeoutSeconds: 10);
        var escapes = new MachineLeafError("block-failed", null, "gone", "InvalidBlockTypeException", null, false, true, true);

        var step = MachineCore.Apply(world.Program, world.Policy, image, new LeafFailed(escapes, null), Start.AddSeconds(10));

        step.Image.Ending!.Kind.Should().Be(RunImageEndingKind.TimedOut);
        step.Events.Should().ContainSingle().Which.Should().BeOfType<RunFinished>().Which.Status.Should().Be(WorkflowExecutionStatus.TimedOut);
    }

    [Fact]
    public async Task A_helper_value_reaches_the_block_and_never_the_image_and_a_secret_is_masked_in_the_inputs_the_runner_reports()
    {
        var clock = new FakeTimeProvider(Start);
        var world = WithHelper(new Helpers(clock, TimeSpan.Zero), clock, node => Configure(node, ("Key", new Dictionary<string, string> { ["k"] = "enc:AAA" })));
        var services = new ServiceCollection().AddSingleton<IWorkflowSecretCodec>(new RevealingCodec()).BuildServiceProvider();
        var (_, image, invoke) = Ready(world);

        var answer = await world.Runner.RunAsync(world.Program, image, invoke, services, CancellationToken.None);
        var completed = answer.Should().BeOfType<LeafCompleted>().Subject;
        var after = MachineCore.Apply(world.Program, world.Policy, image, completed, Start).Image;

        world.State.LastInputs["a"]["Other"].Should().Be("hv");
        completed.ObservedInputs!["Other"].GetString().Should().Be("hv");
        completed.ObservedInputs["Key"].GetProperty("k").GetString().Should().Be(WorkflowSecretEntries.Masked);
        foreach (var persisted in new[] { image, after })
            System.Text.Encoding.UTF8.GetString(RunImageSerializer.Serialize(persisted).Utf8Json).Should().NotContain("hv").And.NotContain("AAA");
    }
}
