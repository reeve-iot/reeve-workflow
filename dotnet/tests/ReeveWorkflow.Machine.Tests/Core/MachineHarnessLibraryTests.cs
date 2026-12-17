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
    public async Task A_wait_for_duration_that_is_not_zero_does_not_wait_on_the_world_clock_and_both_sides_refuse_it_as_stuck()
    {
        var scenario = new MachineScenario("a wait that uses the system clock", () => CoreWorld.Custom(
            Graph(
                [StartNode(), Node("w", "WaitForDuration", new Dictionary<string, object?> { ["DurationMs"] = 50 }), Node("out", WorkflowGraphHelpers.WorkflowOutputBlockTypeId)],
                [Edge("e0", "start", "w"), Edge("o1", "w", "out", ("Completed", "Done"))]),
            Signature(inputs: [("Name", PortValueType.String, false)], outputs: [("Done", PortValueType.Boolean, false)])).World);

        var machine = await FluentActions.Awaiting(() => new MachineReferenceDriver(scenario.Create()).RunAsync()).Should().ThrowAsync<MachineDriverException>();
        var oneX = await FluentActions.Awaiting(() => MachineOneXRunner.RunAsync(scenario.Create())).Should().ThrowAsync<MachineDriverException>();

        machine.Which.Code.Should().Be(MachineDriverRules.LeafStuck);
        oneX.Which.Code.Should().Be(MachineDriverRules.OneXStuck);
    }

    [Fact]
    public async Task A_cancel_from_outside_ends_the_run_cancelled_at_the_leaf_that_was_running()
    {
        var world = M4Programs.Of("library: an external cancel").Create();

        var run = await new MachineReferenceDriver(world).RunAsync();

        run.Outcome.Should().BeOfType<Cancelled>();
        run.Events.OfType<NodeStarted>().Select(started => started.Node.NodeId).Should().Equal("a", "b");
        run.Events.OfType<RunFinished>().Single().Message.Should().Be("Workflow execution was cancelled.");
    }
}
