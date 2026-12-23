using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using ReeveWorkflow.Machine.Tests.Leaf;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;
using static ReeveWorkflow.Machine.Tests.Core.CallPrograms;
using static ReeveWorkflow.Machine.Tests.Core.ContainerPrograms;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class SubWorkflowCallObservablesTests
{
    [Fact]
    public async Task The_nodes_of_a_callee_write_no_debug_line()
    {
        var world = World(
            Graph([StartNode(), Lib("pre", CountBlock.Id), Call("call", A), Output()],
                [Edge("e0", "start", "pre", ("Name", "In")), Edge("e1", "pre", "call", ("Out", "Name")), Edge("o", "call", "out", ("Result", "Result"))]),
            CalleeOf(A, Callee()));

        var driven = await new MachineReferenceDriver(world.World.WithStart(world.Begin())).RunAsync();

        driven.Events.OfType<NodeLogged>().Should().BeEmpty();
        driven.Events.OfType<NodeFinished>().Should().Contain(finished => finished.Node.ToString() == "call/c@callee");
    }

    [Fact]
    public void A_block_that_is_not_registered_refuses_the_start_even_on_a_branch_that_is_never_taken()
    {
        var world = Of(
            [Lib("src2", "src"), Box("ife", "IfElse", Config(("Condition", false)), Branches(Quiet("t"), Canvas([])), declared: null), Output()],
            [Edge("e0", "start", "src2"), Edge("e1", "src2", "ife"), Edge("o1", "src2", "out", ("Text", "R"))], Out(("R", PortValueType.String)));
        var without = LeafWorld.BlocksWith(new SourceBlock());

        var refused = Record.Exception(() => { MachineCore.Start(world.Linked, MachineBlockPolicy.For(world.Program, without, world.Options) with { Compilation = world.Root.Compilation }, world.Begin(), CoreWorld.Start); });

        refused.Should().BeOfType<MachineStepException>().Which.Should().Match<MachineStepException>(ex => ex.Code == MachineRules.BlockNotRegistered
            && ex.Message == "No block is registered under 'count', which node 'ife/t@Then' runs. Register the block, or run the workflow where it is.");
    }

    [Fact]
    public async Task The_host_validator_is_asked_once_for_a_call_that_is_retried()
    {
        var asked = new List<int>();
        var world = MachineCallArgumentTests.HostWorldFor(new CountingValidator(asked), ("timeoutSeconds", 4), ("retryCount", 1), ("retryEnabled", true), ("retryBackoffSeconds", 1));
        HangFirst(world, "c");

        var driven = await new MachineReferenceDriver(world.World.WithStart(world.Begin())).RunAsync();

        driven.Events.OfType<CallEntered>().Should().HaveCount(2);
        asked.Should().HaveCount(1);
    }

    private sealed class CountingValidator(List<int> asked) : IWorkflowStartArgumentValidator
    {
        public ValueTask<IReadOnlyList<ReeveWorkflow.Core.Hosting.WorkflowValidationFinding>> ValidateAsync(
            ReeveWorkflow.Core.Hosting.WorkflowStartArgumentsRequest request, CancellationToken cancellationToken)
        {
            asked.Add(asked.Count + 1);
            return ValueTask.FromResult<IReadOnlyList<ReeveWorkflow.Core.Hosting.WorkflowValidationFinding>>([]);
        }
    }
}
