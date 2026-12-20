using AwesomeAssertions;
using static ReeveWorkflow.Machine.Tests.Core.CoreWorld;

using ReeveWorkflow.Machine.Testing;
namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class RunImageCoreFieldsTests
{
    [Fact]
    public async Task The_ending_the_run_policy_and_the_leaf_times_survive_a_round_trip_through_json()
    {
        var world = Chain(["a", "b"]);
        world.State.Throw("b", _ => new InvalidOperationException("boom"));
        var started = MachineCore.Start(world.Program, world.Policy, world.Begin(timeoutSeconds: 30), Start).Image;
        var running = MachineCore.Apply(world.Program, world.Policy, started, new LeafStarted(MachineNodePath.Of("a")), Start).Image;

        var midway = RunImageSerializer.Deserialize(RunImageSerializer.Serialize(running).Utf8Json);
        var ended = (await new MachineReferenceDriver(world.World).RunAsync(world.Begin(timeoutSeconds: 30))).Image;
        var endedAgain = RunImageSerializer.Deserialize(RunImageSerializer.Serialize(ended).Utf8Json);

        midway.Pending.Should().Be(new RunImageStarted(RunImageNodePath.Of(MachineNodePath.Of("a")), Start));
        midway.LeafStates.Should().ContainSingle().Which.Should().Be(
            new RunImageLeafState(RunImageNodePath.Of(MachineNodePath.Of("a")), 0, null, Start.AddSeconds(30), Start));
        midway.Run.Should().Be(new RunImageRunPolicy(30, 1, 0, RunImageBackoff.Fixed));
        endedAgain.Ending.Should().Be(new RunImageEnding(
            RunImageEndingKind.Failed, new RunImageFailure("block-failed", null, "boom", "b", ScriptBlock.Id, "InvalidOperationException")));
    }
}
