using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;
using static ReeveWorkflow.Machine.Tests.Core.CoreWorld;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineHarnessLibraryTests
{
    public static TheoryData<string> LibraryNames() => [.. M4Programs.Names.Where(name => name.StartsWith("library: ", StringComparison.Ordinal))];

    [Theory]
    [MemberData(nameof(LibraryNames))]
    public async Task A_library_program_ends_the_way_its_scenario_says_it_does(string name)
    {
        var world = M4Programs.Of(name).Create();

        var run = await new MachineReferenceDriver(world).RunAsync();

        LibraryPrograms.Outcomes.Should().ContainKey(name);
        MachineCanonical.Outcome(run.Outcome).Should().StartWith(LibraryPrograms.Outcomes[name]);
    }

    [Fact]
    public void Every_library_scenario_states_how_it_ends()
    {
        LibraryPrograms.Outcomes.Keys.Should().BeEquivalentTo(M4Programs.Names.Where(name => name.StartsWith("library: ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_wait_for_duration_of_an_hour_waits_on_the_system_clock_so_both_sides_refuse_it_and_neither_ends_green_or_timed_out()
    {
        var scenario = new MachineScenario("a wait that uses the system clock", () => CoreWorld.Custom(
            Graph(
                [StartNode(), Node("w", "WaitForDuration", new Dictionary<string, object?> { ["DurationMs"] = 3_600_000 }), Node("out", WorkflowGraphHelpers.WorkflowOutputBlockTypeId)],
                [Edge("e0", "start", "w"), Edge("o1", "w", "out", ("Completed", "Done"))]),
            Signature(inputs: [("Name", PortValueType.String, false)], outputs: [("Done", PortValueType.Boolean, false)])).World);
        var machineCodes = new List<string>();
        var oneXCodes = new List<string>();

        for (var run = 0; run < 20; run++)
        {
            var machine = await FluentActions.Awaiting(() => new MachineReferenceDriver(scenario.Create()).RunAsync()).Should().ThrowAsync<MachineDriverException>();
            var oneX = await FluentActions.Awaiting(() => MachineOneXRunner.RunAsync(scenario.Create())).Should().ThrowAsync<MachineDriverException>();
            machineCodes.Add(machine.Which.Code);
            oneXCodes.Add(oneX.Which.Code);
        }

        machineCodes.Should().OnlyContain(code => code == MachineDriverRules.LeftThePump || code == MachineDriverRules.LeafStuck);
        oneXCodes.Should().OnlyContain(code => code == MachineDriverRules.LeftThePump || code == MachineDriverRules.OneXStuck);
    }

    [Fact]
    public async Task A_secret_input_shows_masked_in_the_step_and_its_stored_value_is_in_no_event_and_no_image()
    {
        var world = M4Programs.Of("library: secret inputs masked in the step").Create();

        var run = await new MachineReferenceDriver(world).RunAsync();

        var inputs = run.Events.OfType<NodeFinished>().Single(step => step.Node.NodeId == "a").Inputs!;
        MachineCanonical.Json(inputs["Key"]).Should().Be("""{"k":"***","p":"plain"}""");
        var everything = string.Concat(MachineCanonical.Events(run.Events)) + string.Concat(run.Steps.Select(step => MachineCanonical.Image(step.Image)));
        everything.Should().NotContain("AAA");
    }

    [Fact]
    public async Task A_cancel_from_outside_ends_the_run_cancelled_at_the_leaf_that_was_running()
    {
        var world = M4Programs.Of("library: an external cancel").Create();

        var run = await new MachineReferenceDriver(world).RunAsync();

        run.Outcome.Should().BeOfType<MachineOutcome.Cancelled>();
        run.Events.OfType<NodeStarted>().Select(started => started.Node.NodeId).Should().Equal("a", "b");
        run.Events.OfType<RunFinished>().Single().Message.Should().Be("Workflow execution was cancelled.");
    }

    [Fact]
    public async Task A_block_that_cancels_and_then_returns_normally_completes_its_leaf_and_the_run_ends_cancelled_before_the_next_one()
    {
        var world = M4Programs.Of("library: a cancel and then a normal return").Create();

        var run = await new MachineReferenceDriver(world).RunAsync();

        run.Outcome.Should().BeOfType<MachineOutcome.Cancelled>();
        run.Events.OfType<NodeFinished>().Select(step => step.Node.NodeId).Should().Equal("a", "b");
        run.Events.OfType<NodeStarted>().Select(started => started.Node.NodeId).Should().Equal("a", "b");
    }

    [Fact]
    public async Task A_failure_after_a_caller_cancel_that_the_node_default_catches_at_the_last_node_completes_the_run_with_the_default()
    {
        var world = M4Programs.Of("a caller cancel and then a failure ContinueWithDefault catches, at the last node").Create();

        var run = await new MachineReferenceDriver(world).RunAsync();

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        run.Events.OfType<NodeFinished>().Should().Contain(step => step.Node.NodeId == "b" && step.Status == WorkflowExecutionStepStatus.Succeeded && step.Error != null);
        run.Events.OfType<RunFinished>().Single().Status.Should().Be(WorkflowExecutionStatus.Succeeded);
    }

    [Fact]
    public async Task A_failure_after_a_caller_cancel_that_the_node_default_catches_with_a_node_after_it_ends_the_run_cancelled_before_that_node()
    {
        var world = M4Programs.Of("a caller cancel and then a failure ContinueWithDefault catches, with a node after it").Create();

        var run = await new MachineReferenceDriver(world).RunAsync();

        run.Outcome.Should().BeOfType<MachineOutcome.Cancelled>();
        run.Events.OfType<NodeFinished>().Select(step => step.Node.NodeId).Should().Equal("a", "b");
        run.Events.OfType<NodeStarted>().Select(started => started.Node.NodeId).Should().Equal("a", "b");
    }
}
