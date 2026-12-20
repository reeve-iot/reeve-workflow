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
    private sealed class Holder
    {
        public MachineOneXEngine? World { get; set; }
    }

    private static CoreWorld Mutating(Holder holder, Action<MachineOneXEngine> change, NodeErrorConfig? policy = null)
    {
        var world = World(
            Graph([StartNode(), Lib("pre", CountBlock.Id), Call("call", A, policy), Output()],
                [Edge("e0", "start", "pre", ("Name", "In")), Edge("e1", "pre", "call", ("Out", "Name")), Edge("o", "call", "out", ("Result", "Result"))]),
            CalleeOf(A, Callee()));
        world.State.Behaviours["pre"] = call =>
        {
            change(holder.World!);
            return Task.FromResult(CountBlock.Default(call, call.Inputs));
        };
        return world;
    }

    private static async Task<MachineOneXEngineRuns> OneX(Action<MachineOneXEngine> change)
    {
        var holder = new Holder();
        var oneXWorld = Mutating(holder, change);
        return await MachineOneXEngine.RunAsync(oneXWorld.Root, oneXWorld.Blocks, oneXWorld.Begin().Parameters,
            new MachineOneXEngineOptions { Clock = oneXWorld.World.Tracking, Ledger = oneXWorld.State, Setup = world => holder.World = world });
    }

    [Fact]
    public async Task The_child_writes_the_two_debug_lines_for_each_of_its_nodes_and_the_machine_writes_none()
    {
        var machineWorld = Mutating(new Holder(), _ => { });
        var driven = await new MachineReferenceDriver(machineWorld.World.WithStart(machineWorld.Begin())).RunAsync();
        var oneX = await OneX(_ => { });

        MachineHistory.Log(oneX.Runs[1]).Should().Equal("c|Debug|Executing block 'Count'", "c|Debug|Block 'Count' completed with 3 outputs.");
        MachineHistory.Log(oneX.Runs[0]).Should().BeEmpty();
        driven.Events.OfType<NodeLogged>().Should().BeEmpty();
        driven.Events.OfType<NodeFinished>().Should().Contain(finished => finished.Node.ToString() == "call/c@callee");
    }

    [Fact]
    public async Task A_callee_deleted_after_the_start_fails_the_call_in_1x()
    {
        var oneX = await OneX(world => world.Delete(A));

        oneX.Failure!.Message.Should().Be($"Workflow '{A}' was not found.");
    }

    [Fact]
    public async Task A_callee_unpublished_after_the_start_fails_the_call_in_1x_even_though_its_version_is_pinned()
    {
        var oneX = await OneX(world => world.Unpublish(A));

        oneX.Failure!.Message.Should().Be("Workflow has no published version.");
    }

    [Fact]
    public async Task Safe_mode_switched_on_during_the_run_refuses_the_next_call_in_1x()
    {
        var oneX = await OneX(world => world.SafeMode = true);

        oneX.Failure!.Message.Should().Be($"Sub-workflow '{A}' was not started: skipped (execution_suspended).");
    }

    [Fact]
    public async Task Import_warnings_set_on_the_callee_after_the_start_fail_the_call_in_1x()
    {
        var oneX = await OneX(world => world.ImportWarnings(A));

        oneX.Failure!.Message.Should().Be(
            "Workflow cannot be executed because it has import references this host could not resolve. "
            + "Edit the workflow to fix the references, or re-import with the correct mappings.");
    }

    [Fact]
    public async Task A_block_that_is_not_registered_fails_1x_only_when_its_node_runs_and_refuses_the_start_of_the_machine()
    {
        var world = Of(
            [Lib("src2", "src"), Box("ife", "IfElse", Config(("Condition", false)), Branches(Quiet("t"), Canvas([])), declared: null), Output()],
            [Edge("e0", "start", "src2"), Edge("e1", "src2", "ife"), Edge("o1", "src2", "out", ("Text", "R"))], Out(("R", PortValueType.String)));
        var without = LeafWorld.BlocksWith(new SourceBlock());

        var oneX = await MachineOneXRunner.RunAsync(world.World, without);
        var refused = Record.Exception(() => { MachineCore.Start(world.Linked, MachineBlockPolicy.For(world.Program, without, world.Options) with { Compilation = world.Root.Compilation }, world.Begin(), CoreWorld.Start); });

        oneX.Last.Failure.Should().BeNull("the branch with the missing block is never taken");
        refused.Should().BeOfType<MachineStepException>().Which.Should().Match<MachineStepException>(ex => ex.Code == MachineRules.BlockNotRegistered
            && ex.Message == "No block is registered under 'count', which node 'ife/t@Then' runs. Register the block, or run the workflow where it is.");
    }

    [Fact]
    public async Task The_host_validator_is_asked_again_for_each_attempt_of_a_retried_call_in_1x_and_once_in_the_machine()
    {
        var machineAsked = new List<int>();
        var oneXAsked = new List<int>();
        var machineValidator = new CountingValidator(machineAsked);
        var oneXValidator = new CountingValidator(oneXAsked);
        CoreWorld Build(IWorkflowStartArgumentValidator validator)
        {
            var world = MachineCallArgumentTests.HostWorldFor(validator, ("timeoutSeconds", 4), ("retryCount", 1), ("retryEnabled", true), ("retryBackoffSeconds", 1));
            HangFirst(world, "c");
            return world;
        }

        var machineWorld = Build(machineValidator);
        var driven = await new MachineReferenceDriver(machineWorld.World.WithStart(machineWorld.Begin())).RunAsync();
        var oneXWorld = Build(oneXValidator);
        var oneX = await MachineOneXEngine.RunAsync(oneXWorld.Root, oneXWorld.Blocks, oneXWorld.Begin().Parameters,
            new MachineOneXEngineOptions { Clock = oneXWorld.World.Tracking, Ledger = oneXWorld.State, Compilation = MachineCallArgumentTests.HostCompilation, Validator = oneXValidator });

        oneX.Advances.Should().Equal([TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(4) + FirstBackoffOfOneSecond], "the call times out at 4 s and is retried after its jittered backoff of 1 s");
        driven.Events.OfType<CallEntered>().Should().HaveCount(2);
        machineAsked.Should().HaveCount(1);
        oneXAsked.Should().HaveCount(2);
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
