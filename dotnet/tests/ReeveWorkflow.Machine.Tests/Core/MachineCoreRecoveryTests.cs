using AwesomeAssertions;
using static ReeveWorkflow.Machine.Tests.Core.CoreWorld;

using ReeveWorkflow.Machine.Testing;
namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineCoreRecoveryTests
{
    private static async Task<(CoreWorld World, RunImage Crashed)> CrashedInsideAsync(bool idempotent)
    {
        var world = Chain(["a", "b", "c"], idempotent: idempotent);
        var image = MachineCore.Start(world.Linked, world.Policy, world.Begin(), Start).Image;
        var a = (InvokeLeaf)MachineCore.Decide(world.Program, world.Policy, image, Start);
        image = MachineCore.Apply(world.Program, world.Policy, image, new LeafStarted(a.Node), Start).Image;
        image = MachineCore.Apply(world.Program, world.Policy, image, await MachineReferenceDriver.RunLeafAsync(world.World, world.Process, image, a), Start).Image;
        var b = (InvokeLeaf)MachineCore.Decide(world.Program, world.Policy, image, Start);
        image = MachineCore.Apply(world.Program, world.Policy, image, new LeafStarted(b.Node), Start).Image;
        await MachineReferenceDriver.RunLeafAsync(world.World, world.Process, image, b);
        return (world, RunImageSerializer.Deserialize(RunImageSerializer.Serialize(image).Utf8Json));
    }

    [Fact]
    public async Task A_resumed_idempotent_leaf_runs_again_once_and_the_run_finishes()
    {
        var (world, crashed) = await CrashedInsideAsync(idempotent: true);
        var later = Start.AddSeconds(5);

        var action = MachineCore.Decide(world.Program, world.Policy, crashed, later);

        action.Should().Be(new InvokeLeaf(MachineNodePath.Of("b"), ScriptBlock.Id, TimeSpan.FromSeconds(30), 0, true));
        var step = MachineCore.Apply(world.Program, world.Policy, crashed, new LeafStarted(MachineNodePath.Of("b")), later);
        step.Events.OfType<NodeStarted>().Single().Recovered.Should().BeTrue();
        world.Clock.SetUtcNow(later);
        var resumed = await FinishAsync(world, step.Image);
        resumed.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        world.State.CallsOf("a").Should().Be(1);
        world.State.CallsOf("b").Should().Be(2);
        world.State.CallsOf("c").Should().Be(1);
    }

    private static async Task<MachineDriveResult> FinishAsync(CoreWorld world, RunImage image)
    {
        var events = new List<MachineEvent>();
        for (var guard = 0; guard < 20; guard++)
        {
            var now = world.Clock.GetUtcNow();
            switch (MachineCore.Decide(world.Program, world.Policy, image, now))
            {
                case Finished finished:
                    return new MachineDriveResult(finished.Outcome, events, image, []);
                case InvokeLeaf invoke:
                    if (image.Pending is RunImageNotPending)
                        image = MachineCore.Apply(world.Program, world.Policy, image, new LeafStarted(invoke.Node), now).Image;
                    var input = await MachineReferenceDriver.RunLeafAsync(world.World, world.Process, image, invoke);
                    image = MachineCore.Apply(world.Program, world.Policy, image, input, now).Image;
                    break;
            }
        }

        throw new InvalidOperationException("The run did not end.");
    }

    [Fact]
    public async Task A_resumed_leaf_that_is_not_idempotent_ends_the_run_and_nothing_runs_twice()
    {
        var (world, crashed) = await CrashedInsideAsync(idempotent: false);
        crashed = crashed with { Run = new RunImageRunPolicy(null, 3, 10, RunImageBackoff.Fixed) };

        var action = MachineCore.Decide(world.Program, world.Policy, crashed, Start);
        var step = MachineCore.Apply(world.Program, world.Policy, crashed, ((Advance)action).Input, Start);

        var failure = step.Events.OfType<RunFinished>().Single();
        failure.WillRetry.Should().BeFalse();
        failure.Failure!.Code.Should().Be("block_not_idempotent_during_recovery");
        failure.Failure.Message.Should().Be("block_not_idempotent_during_recovery: b");
        MachineCore.Decide(world.Program, world.Policy, step.Image, Start).Should().BeOfType<Finished>();
        step.Events.OfType<NodeFinished>().Should().BeEmpty();
        world.State.CallsOf("b").Should().Be(1);
        step.Image.Clock.Attempt.Should().Be(1);
    }

    [Fact]
    public async Task A_non_idempotent_leaf_cannot_be_started_again()
    {
        var (world, crashed) = await CrashedInsideAsync(idempotent: false);

        var again = () => MachineCore.Apply(world.Program, world.Policy, crashed, new LeafStarted(MachineNodePath.Of("b")), Start);

        again.Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.RecoveryNotIdempotent);
    }
}
