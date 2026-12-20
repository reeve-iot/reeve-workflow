using AwesomeAssertions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using static ReeveWorkflow.Machine.Tests.Core.CoreWorld;

using ReeveWorkflow.Machine.Testing;
namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineCoreFlowTests
{
    [Fact]
    public async Task A_run_walks_its_leaves_and_answers_what_the_1x_walk_answers()
    {
        var oneX = await MachineOneXRunner.RunAsync(Chain(["a", "b", "c"]).World);
        var world = Chain(["a", "b", "c"]);

        var machine = await new MachineReferenceDriver(world.World).RunAsync(world.Begin());

        CoreComparison.ShouldAgree(oneX, machine);
        CoreComparison.Result(machine.Outcome).Should().Be("c(b(a(n)))");
        world.State.CallLog().Should().Equal("a", "b", "c");
    }

    [Fact]
    public void Start_settles_on_the_first_leaf_and_says_how_the_run_began()
    {
        var world = Chain(["a", "b"]);

        var step = MachineCore.Start(world.Program, world.Policy, world.Begin(timeoutSeconds: 100), Start);

        step.Image.Ip.Should().Be(0);
        step.Image.Clock.Should().Be(new RunImageClock(Start, Start.AddSeconds(100), 1, 1));
        step.Image.Run.Should().Be(new RunImageRunPolicy(100, 1, 0, RunImageBackoff.Fixed));
        step.Image.Pending.Should().BeOfType<RunImageNotPending>();
        step.Image.Ending.Should().BeNull();
        step.Events.Should().ContainSingle().Which.Should().Be(
            new RunStarted(Start, 1, ExecutionId, world.Compiled.WorkflowId, world.Program.Versions[0].VersionId, null, [], Start, Start.AddSeconds(100), null));
        MachineCore.Decide(world.Program, world.Policy, step.Image, Start)
            .Should().Be(new InvokeLeaf(MachineNodePath.Of("a"), ScriptBlock.Id, TimeSpan.FromSeconds(30), 0, false));
    }

    [Fact]
    public void A_run_without_a_timeout_has_no_deadline_and_a_leaf_gets_the_shorter_of_its_timeout_and_the_time_left()
    {
        var world = Chain(["a"], node => Configure(node, ("timeoutSeconds", 50)));

        var untimed = MachineCore.Start(world.Program, world.Policy, world.Begin(), Start).Image;
        var timed = MachineCore.Start(world.Program, world.Policy, world.Begin(timeoutSeconds: 20), Start).Image;

        untimed.Clock.Deadline.Should().BeNull();
        ((InvokeLeaf)MachineCore.Decide(world.Program, world.Policy, untimed, Start)).Timeout.Should().Be(TimeSpan.FromSeconds(50));
        ((InvokeLeaf)MachineCore.Decide(world.Program, world.Policy, timed, Start.AddSeconds(5))).Timeout.Should().Be(TimeSpan.FromSeconds(15));
        MachineCore.Start(world.Program, world.Policy, world.Begin(timeoutSeconds: 0), Start).Image.Clock.Deadline.Should().BeNull();
    }

    [Fact]
    public void Start_refuses_a_retry_delay_longer_than_one_day_in_the_words_of_1x()
    {
        var world = Chain(["a"], node => Configure(node, ("retryBackoffSeconds", 90000)));

        var refusal = () => MachineCore.Start(world.Program, world.Policy, world.Begin(), Start);

        var thrown = refusal.Should().Throw<MachineStepException>().Which;
        thrown.Code.Should().Be(MachineRules.ResilienceNotApplicable);
        thrown.Message.Should().Contain("sets 'retryBackoffSeconds' to 90000").And.Contain("longest retry delay this engine can apply is 86400 seconds");
    }

    [Fact]
    public void Start_refuses_a_retry_delay_no_instant_can_hold()
    {
        var world = Chain(["a"], node => Configure(node, ("retryBackoffSeconds", 80000), ("retryCount", int.MaxValue)));

        var refusal = () => MachineCore.Start(world.Program, world.Policy, world.Begin(), Start);

        refusal.Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.ResilienceNotApplicable);
    }

    [Fact]
    public void Start_refuses_a_block_the_policy_does_not_know()
    {
        var world = Chain(["a"]);

        var refusal = () => MachineCore.Start(
            world.Program, new MachineBlockPolicy(true, new Dictionary<string, MachineBlockFacts>(), null, WorkflowGraphExecutorOptions.DefaultMaxNodeOutputBytes, new WorkflowGraphExecutorOptions().MaxPayloadValueBytes), world.Begin(), Start);

        refusal.Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.BlockNotRegistered);
    }

    [Fact]
    public async Task A_run_with_a_skipped_node_steps_over_it_and_logs_it_as_1x_does()
    {
        void Tune(WorkflowNodeDefinition node)
        {
            if (node.Id == "a")
                node.ErrorPolicy = new NodeErrorConfig(NodeErrorPolicy.Skip);
        }

        var seen = Chain(["a", "b", "c"], Tune);
        seen.State.Throw("a", _ => new InvalidOperationException("boom"));
        var oneX = await MachineOneXRunner.RunAsync(seen.World);
        var world = Chain(["a", "b", "c"], Tune);
        world.State.Throw("a", _ => new InvalidOperationException("boom"));

        var machine = await new MachineReferenceDriver(world.World).RunAsync(world.Begin());

        CoreComparison.ShouldAgree(oneX, machine);
        world.State.CallLog().Should().Equal("a");
        CoreComparison.Result(machine.Outcome).Should().BeNull();
    }

    [Fact]
    public void Skipped_nodes_are_data_in_the_image_and_decide_never_rests_on_one()
    {
        var world = Chain(["a", "b", "c"], node =>
        {
            if (node.Id == "a")
                node.ErrorPolicy = new NodeErrorConfig(NodeErrorPolicy.Skip);
        });
        var started = MachineCore.Start(world.Program, world.Policy, world.Begin(), Start).Image;
        var running = MachineCore.Apply(world.Program, world.Policy, started, new LeafStarted(MachineNodePath.Of("a")), Start).Image;
        var error = new MachineLeafError("block-failed", null, "boom", "InvalidOperationException", null, false, false, true);

        var step = MachineCore.Apply(world.Program, world.Policy, running, new LeafFailed(error, null), Start);

        step.Image.Ending.Should().NotBeNull();
        step.Events.OfType<NodeLogged>().Select(entry => entry.Message).Should().Contain("Node skipped due to upstream error policy.");
        var unsettled = running with { Skipped = [RunImageNodePath.Of(MachineNodePath.Of("a"))], Pending = new RunImageNotPending() };
        var refusal = () => MachineCore.Decide(world.Program, world.Policy, unsettled, Start);
        refusal.Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.ImageNotSettled);
    }
}
