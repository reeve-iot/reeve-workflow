using System.Runtime.CompilerServices;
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

    [Fact]
    public async Task EmitError_writes_the_error_object()
    {
        var world = WorldOf(NodeErrorPolicy.EmitError, Failure.BlockThrows);

        var machine = await new MachineReferenceDriver(world.World).RunAsync(world.Begin());

        var written = machine.Events.OfType<NodeFinished>().Single(step => step.Node.NodeId == "b").Outputs!["_error"];
        written.EnumerateObject().Select(field => (field.Name, field.Value.GetString())).Should().Equal(
            ("message", "boom"), ("blockTypeId", "script"), ("exceptionType", "InvalidOperationException"), ("nodeId", "b"),
            ("timestampUtc", "2026-12-17T10:30:00+00:00"), ("code", "block-failed"));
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
    public async Task A_failed_nodes_stack_trace_names_the_method_that_threw()
    {
        var world = Chain(["a"]);
        world.State.Behaviours["a"] = _ => ThrowFromTheBlocksMethod();

        var machine = await new MachineReferenceDriver(world.World).RunAsync(world.Begin());

        machine.Events.OfType<NodeFinished>().Single(step => step.Node.NodeId == "a").Error!.StackTrace
            .Should().Contain(nameof(ThrowFromTheBlocksMethod));
    }

    [Fact]
    public async Task A_stack_trace_longer_than_the_history_holds_is_cut()
    {
        var world = Chain(["a"]);
        world.State.Behaviours["a"] = _ =>
        {
            Descend(400);
            return Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());
        };

        var machine = await new MachineReferenceDriver(world.World).RunAsync(world.Begin());

        var trace = machine.Events.OfType<NodeFinished>().Single(step => step.Node.NodeId == "a").Error!.StackTrace!;
        trace.Should().HaveLength(8000).And.Contain(nameof(Descend));
    }

    private static Task<IReadOnlyDictionary<string, object?>> ThrowFromTheBlocksMethod() => throw new InvalidOperationException("boom");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Descend(int depth) => depth == 0 ? throw new InvalidOperationException("deep") : Descend(depth - 1) + 1;
}
