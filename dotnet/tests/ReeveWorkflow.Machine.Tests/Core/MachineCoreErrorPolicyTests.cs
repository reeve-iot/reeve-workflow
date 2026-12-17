using System.Text.Json;
using AwesomeAssertions;
using ReeveWorkflow.Core.Model;
using static ReeveWorkflow.Machine.Tests.Core.CoreWorld;

using ReeveWorkflow.Machine.Testing;
namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineCoreErrorPolicyTests
{
    public enum Failure
    {
        BlockThrows,
        RequiredInputAbsent,
        OutputOfWrongType,
        OutputTooLarge,
    }

    public static TheoryData<NodeErrorPolicy, Failure> Matrix()
    {
        var data = new TheoryData<NodeErrorPolicy, Failure>();
        foreach (var policy in Enum.GetValues<NodeErrorPolicy>())
        {
            foreach (var failure in Enum.GetValues<Failure>())
                data.Add(policy, failure);
        }

        return data;
    }

    internal static CoreWorld WorldOf(NodeErrorPolicy policy, Failure failure)
    {
        void Tune(WorkflowNodeDefinition node)
        {
            if (node.Id == "a" && failure == Failure.RequiredInputAbsent)
                node.ErrorPolicy = new NodeErrorConfig(NodeErrorPolicy.ContinueWithDefault, "{}");
            if (node.Id == "b")
                node.ErrorPolicy = new NodeErrorConfig(policy, policy == NodeErrorPolicy.ContinueWithDefault ? """{"Out":"fallback"}""" : null);
        }

        var world = Chain(["a", "b", "c"], Tune, requiredIn: failure == Failure.RequiredInputAbsent,
            maxOutputBytes: failure == Failure.OutputTooLarge ? 64 : 1 << 20);
        switch (failure)
        {
            case Failure.BlockThrows:
                world.State.Throw("b", _ => new InvalidOperationException("boom"));
                break;
            case Failure.RequiredInputAbsent:
                world.State.Throw("a", _ => new InvalidOperationException("a fails first"));
                break;
            case Failure.OutputOfWrongType:
                world.State.Behaviours["b"] = _ => Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?> { ["Out"] = 5 });
                break;
            case Failure.OutputTooLarge:
                world.State.Behaviours["b"] = _ => Task.FromResult<IReadOnlyDictionary<string, object?>>(
                    new Dictionary<string, object?> { ["Out"] = new string('x', 200) });
                break;
        }

        return world;
    }

    [Theory]
    [MemberData(nameof(Matrix))]
    public async Task Every_error_policy_answers_every_failure_as_the_1x_walk_does(NodeErrorPolicy policy, Failure failure)
    {
        var oneX = await MachineOneXRunner.RunAsync(WorldOf(policy, failure).World);
        var world = WorldOf(policy, failure);

        var machine = await new MachineReferenceDriver(world.World).RunAsync(world.Begin());

        CoreComparison.ShouldAgree(oneX, machine);
        oneX.Attempts[0].Steps.Should().NotBeEmpty();
        machine.Events.OfType<NodeFinished>().Should().HaveCount(oneX.Attempts[0].Steps.Count);
    }

    [Fact]
    public async Task EmitError_writes_the_error_object_1x_writes()
    {
        var oneX = await MachineOneXRunner.RunAsync(WorldOf(NodeErrorPolicy.EmitError, Failure.BlockThrows).World);
        var world = WorldOf(NodeErrorPolicy.EmitError, Failure.BlockThrows);

        var machine = await new MachineReferenceDriver(world.World).RunAsync(world.Begin());

        var written = machine.Events.OfType<NodeFinished>().Single(step => step.Node.NodeId == "b").Outputs!["_error"];
        var expected = (IReadOnlyDictionary<string, object?>)oneX.NodeOutputs!["b"]["_error"]!;
        foreach (var field in new[] { "message", "blockTypeId", "exceptionType", "nodeId", "code" })
            written.GetProperty(field).GetString().Should().Be((string?)expected[field], field);
        written.GetProperty("timestampUtc").GetDateTimeOffset().Should().Be(CoreWorld.Start);
    }

    [Fact]
    public async Task ContinueWithDefault_keeps_the_default_outputs_as_live_canonical_values()
    {
        var world = WorldOf(NodeErrorPolicy.ContinueWithDefault, Failure.BlockThrows);

        var machine = await new MachineReferenceDriver(world.World).RunAsync(world.Begin());

        CoreComparison.Result(machine.Outcome).Should().Be("c(fallback)");
        machine.Events.OfType<NodeFinished>().Single(step => step.Node.NodeId == "b").Outputs!["Out"].GetString().Should().Be("fallback");
    }

    [Fact]
    public async Task A_failed_default_ends_the_run_as_1x_does()
    {
        void Tune(WorkflowNodeDefinition node)
        {
            if (node.Id == "b")
                node.ErrorPolicy = new NodeErrorConfig(NodeErrorPolicy.ContinueWithDefault, """{"Out":"x"}""");
        }

        var seen = Chain(["a", "b"], Tune);
        seen.State.Throw("b", _ => new InvalidOperationException("boom"));
        var oneX = await MachineOneXRunner.RunAsync(seen.World);
        var world = Chain(["a", "b"], Tune);
        world.State.Throw("b", _ => new InvalidOperationException("boom"));

        var machine = await new MachineReferenceDriver(world.World).RunAsync(world.Begin());

        MachineHistory.Steps(machine.Events, 1).Should().Equal(MachineHistory.Steps(oneX.Attempts[0]));
    }
}
