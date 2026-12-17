using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;
using static ReeveWorkflow.Machine.Tests.Core.CoreWorld;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineCoreStartTests
{
    private static CoreWorld Sleeping(params string[] durable) => Custom(
        Graph(
            [StartNode(), Node("w", "WaitForDuration", new Dictionary<string, object?> { ["DurationMs"] = 0 }), Node("out", WorkflowGraphHelpers.WorkflowOutputBlockTypeId)],
            [Edge("e0", "start", "w"), Edge("o1", "w", "out", ("Completed", "Done"))]),
        Signature(inputs: [("Name", PortValueType.String, false)], outputs: [("Done", PortValueType.Boolean, false)]), durableSleeps: durable);

    private static Action<WorkflowNodeDefinition> Tuned(params (string Key, object Value)[] config) => node =>
    {
        if (node.Id == "b")
            Configure(node, config);
    };

    [Fact]
    public void Start_refuses_a_block_the_host_lists_as_a_durable_sleep_before_any_block_runs_and_names_the_lowering_that_is_missing()
    {
        var world = Sleeping("WaitForDuration");

        var start = () => MachineCore.Start(world.Program, world.Policy, world.Begin(), Start);

        var refusal = start.Should().Throw<MachineStepException>().Which;
        refusal.Code.Should().Be(MachineRules.DurableSleepNotLowered).And.Be("machine_durable_sleep_not_lowered");
        refusal.Message.Should().Contain("'WaitForDuration'").And.Contain("'w'").And.Contain("M9").And.Contain("1.x executor");
        world.State.CallLog().Should().BeEmpty();
    }

    [Fact]
    public void Start_takes_a_wait_for_duration_the_host_does_not_list_and_reads_the_list_from_the_executor_options()
    {
        var listed = Sleeping("WaitForDuration");
        var unlisted = Sleeping("Sleep");

        MachineCore.Start(unlisted.Program, unlisted.Policy, unlisted.Begin(), Start).Image.Ip.Should().BeGreaterThanOrEqualTo(0);
        listed.Policy.Blocks["WaitForDuration"].IsDurableSleep.Should().BeTrue();
        unlisted.Policy.Blocks["WaitForDuration"].IsDurableSleep.Should().BeFalse();
        listed.Options.DurableSleepBlockTypeIds.Should().Equal("WaitForDuration");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-30)]
    public void A_node_timeout_of_zero_or_less_is_not_refused_because_1x_applies_it_as_one_second(int timeoutSeconds)
    {
        var world = Chain(["a", "b"], Tuned(("timeoutSeconds", timeoutSeconds), ("retryEnabled", false)));

        var started = MachineCore.Start(world.Program, world.Policy, world.Begin(), Start).Image;
        var running = MachineCore.Apply(world.Program, world.Policy, started, new LeafStarted(MachineNodePath.Of("a")), Start).Image;
        var outputs = RunImageValues.Canonicalize(world.Program, MachineNodePath.Of("a"), new Dictionary<string, object?> { ["Out"] = "x" });

        var done = MachineCore.Apply(world.Program, world.Policy, running, new LeafCompleted(outputs), Start).Image;

        MachineCore.Decide(world.Program, world.Policy, done, Start).Should().BeOfType<InvokeLeaf>().Which.Timeout.Should().Be(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void A_negative_retry_backoff_is_not_refused_because_1x_applies_it_as_no_backoff()
    {
        var world = Chain(["a"], node =>
        {
            if (node.Id == "a")
                Configure(node, ("retryCount", 2), ("retryBackoffSeconds", -5));
        });
        var started = MachineCore.Start(world.Program, world.Policy, world.Begin(), Start).Image;
        var running = MachineCore.Apply(world.Program, world.Policy, started, new LeafStarted(MachineNodePath.Of("a")), Start).Image;

        var failed = MachineCore.Apply(
            world.Program, world.Policy, running,
            new LeafFailed(new MachineLeafError("block-failed", null, "net", "HttpRequestException", null, true, false, true)), Start).Image;

        MachineCore.Decide(world.Program, world.Policy, failed, Start).Should().BeOfType<InvokeLeaf>().Which.RetryAttempt.Should().Be(1);
    }
}
