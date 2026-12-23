using AwesomeAssertions;
using Polly;
using Polly.Retry;
using ReeveWorkflow.Core.Model;
using static ReeveWorkflow.Machine.Tests.Core.CoreWorld;

using ReeveWorkflow.Machine.Testing;
namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineCoreRetryTests
{
    private static Action<WorkflowNodeDefinition> Node(string id, NodeErrorPolicy policy, params (string Key, object Value)[] config) => node =>
    {
        if (node.Id != id)
            return;
        node.ErrorPolicy = new NodeErrorConfig(policy);
        Configure(node, config);
    };

    private static async Task<(MachineDriveResult Machine, CoreWorld World)> DriveAsync(
        Action<RecordingLedger> script, Action<WorkflowNodeDefinition> tune, bool idempotent = true)
    {
        var world = Chain(["a", "b", "c"], tune, idempotent: idempotent);
        script(world.State);
        var machine = await new MachineReferenceDriver(world.World).RunAsync(world.Begin());
        return (machine, world);
    }

    [Fact]
    public async Task A_retryable_failure_is_retried_until_it_succeeds()
    {
        var (machine, world) = await DriveAsync(
            state => state.Throw("b", call => call < 3 ? new HttpRequestException("net") : null),
            Node("b", NodeErrorPolicy.FailWorkflow, ("retryCount", 3), ("retryBackoffSeconds", 0)));

        CoreComparison.Result(machine.Outcome).Should().Be("c(b(a(n)))");
        world.State.CallsOf("b").Should().Be(3);
        MachineHistory.Log(machine.Events, 1).Should().Contain("b|Warning|Retrying block 'Script' (attempt 1/3) due to: net");
    }

    [Fact]
    public async Task A_retry_warning_over_the_entry_limit_is_cut_to_4000_characters()
    {
        var (machine, _) = await DriveAsync(
            state => state.Throw("b", call => call < 2 ? new HttpRequestException(new string('x', 5000)) : null),
            Node("b", NodeErrorPolicy.FailWorkflow, ("retryCount", 2), ("retryBackoffSeconds", 0)));

        machine.Events.OfType<NodeLogged>().Where(entry => entry.Message.StartsWith("Retrying block", StringComparison.Ordinal))
            .Should().ContainSingle().Which.Message.Should().HaveLength(4000);
    }

    [Fact]
    public async Task Exhausted_retries_fall_to_the_error_policy_with_the_last_error()
    {
        var (machine, world) = await DriveAsync(
            state => state.Throw("b", call => new HttpRequestException($"net {call}")),
            Node("b", NodeErrorPolicy.EmitError, ("retryCount", 2), ("retryBackoffSeconds", 0)));

        machine.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        world.State.CallsOf("b").Should().Be(3);
        machine.Events.OfType<NodeFinished>().Single(step => step.Node.NodeId == "b").Outputs!["_error"].GetProperty("message").GetString().Should().Be("net 3");
    }

    [Fact]
    public async Task A_failure_the_policy_does_not_retry_is_not_retried()
    {
        var (machine, world) = await DriveAsync(
            state => state.Throw("b", _ => new InvalidOperationException("boom")),
            Node("b", NodeErrorPolicy.FailWorkflow, ("retryCount", 3), ("retryBackoffSeconds", 0)));

        machine.Outcome.Should().BeOfType<MachineOutcome.Failed>().Which.Failure.Message.Should().Be("boom");
        world.State.CallsOf("b").Should().Be(1);
    }

    [Theory]
    [InlineData(true, null, 3)]
    [InlineData(false, null, 1)]
    [InlineData(false, true, 3)]
    [InlineData(true, false, 1)]
    public async Task Retry_is_on_for_idempotent_blocks_unless_the_node_says_otherwise(bool idempotent, bool? retryEnabled, int calls)
    {
        (string, object)[] config = retryEnabled is { } enabled
            ? [("retryCount", 2), ("retryBackoffSeconds", 0), ("retryEnabled", enabled)]
            : [("retryCount", 2), ("retryBackoffSeconds", 0)];
        var (_, world) = await DriveAsync(
            state => state.Throw("b", _ => new HttpRequestException("net")), Node("b", NodeErrorPolicy.Skip, config), idempotent);

        world.State.CallsOf("b").Should().Be(calls);
    }

    [Fact]
    public async Task A_node_that_sets_a_count_without_a_retrying_block_is_told_once()
    {
        var (machine, _) = await DriveAsync(
            state => state.Throw("b", _ => new HttpRequestException("net")),
            Node("b", NodeErrorPolicy.Skip, ("retryCount", 2)), idempotent: false);

        MachineHistory.Log(machine.Events, 1).Should().ContainSingle(entry => entry.Contains("Retry count 2 is not used"));
    }

    [Fact]
    public async Task A_node_timeout_is_a_failure_with_the_timeout_text()
    {
        var (machine, world) = await DriveAsync(
            state => state.Hang("b"), Node("b", NodeErrorPolicy.FailWorkflow, ("timeoutSeconds", 5), ("retryEnabled", false)));

        var failure = machine.Outcome.Should().BeOfType<MachineOutcome.Failed>().Subject.Failure;
        failure.Message.Should().Be("The operation didn't complete within the allowed timeout of '00:00:05'.");
        failure.ExceptionType.Should().Be("TimeoutRejectedException");
        world.State.CallsOf("b").Should().Be(1);
    }

    [Fact]
    public async Task A_timeout_burns_a_retry_and_each_attempt_has_the_whole_timeout()
    {
        var (machine, world) = await DriveAsync(
            state => state.Hang("b"),
            Node("b", NodeErrorPolicy.Skip, ("timeoutSeconds", 5), ("retryCount", 2), ("retryBackoffSeconds", 0)));

        machine.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        world.State.CallsOf("b").Should().Be(3);
        world.World.Clock.GetUtcNow().Should().Be(CoreWorld.Start.AddSeconds(15));
    }

    [Fact]
    public async Task A_block_that_cancels_itself_is_a_retryable_failure_under_its_policy()
    {
        var world = Chain(["a", "b", "c"], Node("b", NodeErrorPolicy.ContinueWithDefault, ("retryCount", 1), ("retryBackoffSeconds", 0)));
        world.State.Throw("b", _ => new TaskCanceledException("the block's own client timed out"));

        var machine = await new MachineReferenceDriver(world.World).RunAsync(world.Begin());

        world.State.CallsOf("b").Should().Be(2);
        machine.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        machine.Events.OfType<NodeFinished>().Single(step => step.Node.NodeId == "b").Error!.ErrorJson.Should().Contain("TaskCanceledException");
    }

    [Fact]
    public void A_retry_waits_for_its_backoff_which_doubles_and_decide_answers_a_wait_until_it_is_due()
    {
        var world = Chain(["a"], Node("a", NodeErrorPolicy.FailWorkflow, ("retryCount", 3), ("retryBackoffSeconds", 2)));
        var image = MachineCore.Start(world.Linked, world.Policy, world.Begin(), Start).Image;
        var failure = new LeafFailed(new MachineLeafError("block-failed", null, "net", "HttpRequestException", null, true, false, true), null);
        var path = MachineNodePath.Of("a");

        var now = Start;
        foreach (var expectedDelay in new[] { 2, 4, 8 })
        {
            image = MachineCore.Apply(world.Program, world.Policy, image, new LeafStarted(path), now).Image;
            image = MachineCore.Apply(world.Program, world.Policy, image, failure, now).Image;
            var wait = MachineCore.Decide(world.Program, world.Policy, image, now).Should().BeOfType<Wait>().Subject;
            wait.Kind.Should().Be(MachineWaitKind.Backoff);
            wait.Spec.Should().BeNull("a retry backoff waits for no leaf");
            wait.WakeAt.Should().Be(now.AddSeconds(expectedDelay));
            var early = () => MachineCore.Apply(world.Program, world.Policy, image, new LeafStarted(path), now.AddSeconds(expectedDelay - 1));
            early.Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.LeafNotDue);
            now = now.AddSeconds(expectedDelay);
            MachineCore.Decide(world.Program, world.Policy, image, now).Should().BeOfType<InvokeLeaf>();
        }

        image = MachineCore.Apply(world.Program, world.Policy, image, new LeafStarted(path), now).Image;
        var last = MachineCore.Apply(world.Program, world.Policy, image, failure, now);
        last.Image.Ending!.Kind.Should().Be(RunImageEndingKind.Failed);
    }

    [Fact]
    public async Task The_backoff_is_the_delay_Polly_computes_without_jitter()
    {
        const double baseSeconds = 0.001;
        var polly = new List<TimeSpan>();
        var pipeline = new ResiliencePipelineBuilder<int>().AddRetry(new RetryStrategyOptions<int>
        {
            ShouldHandle = args => new ValueTask<bool>(args.Outcome.Exception is HttpRequestException),
            MaxRetryAttempts = 4,
            BackoffType = DelayBackoffType.Exponential,
            UseJitter = false,
            Delay = TimeSpan.FromSeconds(baseSeconds),
            OnRetry = args =>
            {
                polly.Add(args.RetryDelay);
                return default;
            },
        }).Build();
        await pipeline.ExecuteAsync<int>(_ => throw new HttpRequestException("net")).AsTask().ContinueWith(_ => { });
        var world = Chain(["a"], Node("a", NodeErrorPolicy.FailWorkflow, ("retryCount", 4), ("retryBackoffSeconds", baseSeconds)));
        var image = MachineCore.Start(world.Linked, world.Policy, world.Begin(), Start).Image;
        var failure = new LeafFailed(new MachineLeafError("block-failed", null, "net", "HttpRequestException", null, true, false, true), null);
        var path = MachineNodePath.Of("a");

        var machine = new List<TimeSpan>();
        var now = Start;
        for (var retry = 0; retry < 4; retry++)
        {
            image = MachineCore.Apply(world.Program, world.Policy, image, new LeafStarted(path), now).Image;
            image = MachineCore.Apply(world.Program, world.Policy, image, failure, now).Image;
            var due = image.LeafStates.Single().NotBefore!.Value;
            machine.Add(due - now);
            now = due;
        }

        machine.Should().Equal(polly);
    }
}
