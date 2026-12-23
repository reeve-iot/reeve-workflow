using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Tests.Leaf;
using static ReeveWorkflow.Machine.Tests.Core.CoreWorld;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineLeafRunnerTests
{
    private static readonly MachineNodePath A = MachineNodePath.Of("a");

    private static async Task<(CoreWorld World, RunImage Image, InvokeLeaf Invoke)> ReadyAsync(CoreWorld world)
    {
        var image = MachineCore.Start(world.Linked, world.Policy, world.Begin(), Start).Image;
        var invoke = (InvokeLeaf)MachineCore.Decide(world.Program, world.Policy, image, Start);
        image = MachineCore.Apply(world.Program, world.Policy, image, new LeafStarted(invoke.Node), Start).Image;
        return await Task.FromResult((world, image, invoke));
    }

    private static Task<MachineInput> RunAsync(CoreWorld world, RunImage image, InvokeLeaf invoke, CancellationToken token = default) =>
        world.Runner.RunAsync(world.Program, image, invoke, world.NewServices(), token);

    [Fact]
    public async Task A_leaf_is_bound_from_the_image_run_and_answered_with_canonical_outputs_and_the_inputs_it_saw()
    {
        var world = Chain(["a", "b"]);
        var (_, image, a) = await ReadyAsync(world);
        image = MachineCore.Apply(world.Program, world.Policy, image, await RunAsync(world, image, a), Start).Image;
        var b = (InvokeLeaf)MachineCore.Decide(world.Program, world.Policy, image, Start);
        image = MachineCore.Apply(world.Program, world.Policy, image, new LeafStarted(b.Node), Start).Image;

        var answer = await RunAsync(world, image, b);

        var completed = answer.Should().BeOfType<LeafCompleted>().Subject;
        completed.Outputs["Out"].GetString().Should().Be("b(a(n))");
        completed.ObservedInputs!["In"].GetString().Should().Be("a(n)");
        image.LiveValues.Select(value => $"{value.Node.ToMachine()}.{value.Output}").Should().Equal("a.Out");
    }

    [Fact]
    public async Task A_leaf_that_runs_past_its_timeout_answers_timed_out_and_the_caller_cancelling_is_rethrown()
    {
        var world = Chain(["a"]);
        world.State.Hang("a");
        var (_, image, a) = await ReadyAsync(world);

        var timing = RunAsync(world, image, a);
        await world.State.Entered("a").WaitAsync();
        world.Clock.Advance(a.Timeout);

        (await timing).Should().BeOfType<LeafTimedOut>();

        using var cancel = new CancellationTokenSource();
        var cancelled = RunAsync(world, image, a, cancel.Token);
        await world.State.Entered("a").WaitAsync();
        await cancel.CancelAsync();
        await ((Func<Task>)(async () => await cancelled)).Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData("http", true)]
    [InlineData("cancelled", true)]
    [InlineData("rejected", true)]
    [InlineData("quiet", true)]
    [InlineData("plain", false)]
    public async Task A_failure_is_coded_and_classified_as_the_retry_policy_reads_it(string kind, bool retryable)
    {
        var world = Chain(["a"]);
        world.State.Throw("a", _ => kind switch
        {
            "http" => new HttpRequestException("net"),
            "cancelled" => new TaskCanceledException("own"),
            "rejected" => new Polly.Timeout.TimeoutRejectedException("own pipeline"),
            "quiet" => new OperationCanceledException("own"),
            _ => new InvalidOperationException("boom"),
        });
        var (_, image, a) = await ReadyAsync(world);

        var answer = await RunAsync(world, image, a);

        var error = answer.Should().BeOfType<LeafFailed>().Subject.Error;
        (error.Code, error.Retryable, error.EscapesPolicy).Should().Be(("block-failed", retryable, false));
    }

    [Fact]
    public async Task An_output_the_gate_refuses_fails_the_leaf_with_its_code_and_no_retry()
    {
        var world = Chain(["a"]);
        world.State.Behaviours["a"] = _ => Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?> { ["Out"] = 5 });
        var (_, image, a) = await ReadyAsync(world);

        var answer = await RunAsync(world, image, a);

        var error = answer.Should().BeOfType<LeafFailed>().Subject.Error;
        error.Code.Should().Be("block-output-type-mismatch");
        error.Retryable.Should().BeFalse();
    }

    [Theory]
    [InlineData("start")]
    [InlineData("missing")]
    public async Task A_node_that_is_no_leaf_of_the_program_is_refused_before_the_leaf_runs_and_records_nothing(string node)
    {
        var world = Chain(["a"]);
        var (_, image, a) = await ReadyAsync(world);

        var refused = () => RunAsync(world, image, a with { Node = MachineNodePath.Of(node) });

        (await refused.Should().ThrowAsync<MachineStepException>()).Which.Code.Should().Be(MachineRules.ContextNotALeaf);
        world.State.Entered("a").CurrentCount.Should().Be(0);
    }

    [Fact]
    public async Task An_image_of_another_program_is_refused_by_the_runner_instead_of_failing_the_leaf()
    {
        var world = Chain(["a"]);
        var other = Chain(["a", "b"]);
        var (_, image, a) = await ReadyAsync(world);
        var (_, foreign, _) = await ReadyAsync(other);

        var refused = () => RunAsync(world, foreign, a);

        (await refused.Should().ThrowAsync<RunImageException>()).Which.Code.Should().Be(RunImageRules.ProgramMismatch);
        image.Should().NotBeNull();
    }

    [Fact]
    public void A_runner_whose_options_have_no_time_provider_is_refused()
    {
        var world = Chain(["a"]);

        var refused = () => new MachineLeafRunner(
            world.Blocks, NullLoggerFactory.Instance, NullHelperResolver.Instance, new WorkflowGraphExecutorOptions(), TimeSpan.FromSeconds(5), null);

        refused.Should().Throw<ArgumentException>().WithParameterName("options");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void A_runner_whose_options_record_no_payload_bytes_is_refused(int bytes)
    {
        var world = Chain(["a"]);

        var refused = () => new MachineLeafRunner(
            world.Blocks, NullLoggerFactory.Instance, NullHelperResolver.Instance, new WorkflowGraphExecutorOptions { TimeProvider = world.Options.TimeProvider, MaxPayloadValueBytes = bytes },
            TimeSpan.FromSeconds(5), null);

        refused.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("options").WithMessage("*MaxPayloadValueBytes*");
    }

    [Fact]
    public async Task A_block_the_host_does_not_register_fails_the_run_whatever_the_node_policy()
    {
        var world = Chain(["a"]);
        var (_, image, a) = await ReadyAsync(world);
        var without = new MachineLeafRunner(
            LeafWorld.BlocksWith(), NullLoggerFactory.Instance, NullHelperResolver.Instance, world.Options, TimeSpan.FromSeconds(5), null);

        var answer = await without.RunAsync(world.Program, image, a, world.NewServices(), CancellationToken.None);

        var error = answer.Should().BeOfType<LeafFailed>().Subject.Error;
        error.Message.Should().Be("Block type 'script' is not available.");
        error.EscapesPolicy.Should().BeTrue();
    }

    [Fact]
    public void The_policy_reads_idempotence_and_names_from_the_host_and_leaves_out_what_is_not_registered()
    {
        var world = Chain(["a"], idempotent: false, retryOnly: false);

        var policy = world.Runner.PolicyFor(world.Program);

        policy.Should().BeEquivalentTo(new MachineBlockPolicy(false, new Dictionary<string, MachineBlockFacts>
        {
            [ScriptBlock.Id] = new("Script", false, false, false, false, false),
        }, null, WorkflowGraphExecutorOptions.DefaultMaxNodeOutputBytes, new WorkflowGraphExecutorOptions().MaxPayloadValueBytes));
        new MachineLeafRunner(LeafWorld.BlocksWith(), NullLoggerFactory.Instance, NullHelperResolver.Instance, world.Options, TimeSpan.FromSeconds(5), null)
            .PolicyFor(world.Program).Blocks.Should().BeEmpty();
    }
}
