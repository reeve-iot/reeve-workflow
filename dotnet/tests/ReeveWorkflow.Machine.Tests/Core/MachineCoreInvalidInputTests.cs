using AwesomeAssertions;
using static ReeveWorkflow.Machine.Tests.Core.CoreWorld;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineCoreInvalidInputTests
{
    private static readonly MachineNodePath A = MachineNodePath.Of("a");

    public enum Pending
    {
        None,
        Started,
        Waiting,
        Ended,
    }

    private static readonly MachineLeafError Error = new("block-failed", null, "boom", "InvalidOperationException", null, false, false, true);

    private static MachineInput Input(string name, CoreWorld world, Pending pending) => name switch
    {
        nameof(LeafStarted) => new LeafStarted(A),
        nameof(LeafCompleted) => new LeafCompleted(RunImageValues.Canonicalize(world.Program, A, new Dictionary<string, object?> { ["Out"] = "x" }).Json, null),
        nameof(LeafFailed) => new LeafFailed(Error, null),
        nameof(WakeFailed) => new WakeFailed(Error, Start, null),
        nameof(LeafTimedOut) => new LeafTimedOut(null),
        nameof(LeafWaits) => new LeafWaits(new RunImageWaitTrigger(["k"], null, TimeSpan.FromSeconds(10)), null),
        nameof(Woken) => new Woken(RunImageValues.Canonicalize(world.Program, A, new Dictionary<string, object?> { ["Out"] = "x" }).Json, MachineWakeCause.Trigger, Start),
        nameof(WaitTimedOut) => new WaitTimedOut(RunImageValues.Canonicalize(world.Program, A, new Dictionary<string, object?> { ["Out"] = "x" }).Json),
        nameof(RunDeadlineReached) => new RunDeadlineReached(),
        _ => new Cancel(),
    };

    private static RunImage ImageIn(CoreWorld world, Pending pending)
    {
        var image = MachineCore.Start(world.Program, world.Policy, world.Begin(), Start).Image;
        if (pending == Pending.None)
            return image;
        image = MachineCore.Apply(world.Program, world.Policy, image, new LeafStarted(A), Start).Image;
        if (pending == Pending.Started)
            return image;
        if (pending == Pending.Waiting)
            return MachineCore.Apply(world.Program, world.Policy, image, new LeafWaits(new RunImageWaitTrigger(["k"], null, TimeSpan.FromSeconds(10)), null), Start).Image;
        return MachineCore.Apply(world.Program, world.Policy, image, new Cancel(), Start).Image;
    }

    public static TheoryData<Pending, string, string?> Pairs()
    {
        const string not = MachineRules.InputNotExpected;
        string?[,] table =
        {
            { null, not, not, not, not, not, not, not, MachineRules.DeadlineNotDue, null },
            { null, null, null, not, MachineRules.TimeoutNotDue, null, not, not, MachineRules.DeadlineNotDue, null },
            { not, not, not, null, not, not, null, MachineRules.WaitNotDue, MachineRules.DeadlineNotDue, null },
            { not, not, not, not, not, not, not, not, not, null },
        };
        string[] inputs =
        [
            nameof(LeafStarted), nameof(LeafCompleted), nameof(LeafFailed), nameof(WakeFailed), nameof(LeafTimedOut), nameof(LeafWaits), nameof(Woken),
            nameof(WaitTimedOut), nameof(RunDeadlineReached), nameof(Cancel),
        ];
        var data = new TheoryData<Pending, string, string?>();
        foreach (var pending in Enum.GetValues<Pending>())
        {
            for (var column = 0; column < inputs.Length; column++)
                data.Add(pending, inputs[column], table[(int)pending, column == 0 ? 0 : column]);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Pairs))]
    public void Every_pair_of_pending_state_and_input_is_applied_or_refused_by_name(Pending pending, string input, string? refusal)
    {
        var world = WaitWorlds.Trigger(TimeSpan.FromSeconds(10)).World;
        var image = ImageIn(world, pending);
        var apply = () => MachineCore.Apply(world.Program, world.Policy, image, Input(input, world, pending), Start);

        if (refusal is null)
            apply.Should().NotThrow();
        else
            apply.Should().Throw<MachineStepException>().Which.Code.Should().Be(refusal);
    }

    [Fact]
    public void Inputs_naming_the_wrong_leaf_or_arriving_too_early_are_refused()
    {
        var world = Chain(["a", "b"]);
        var image = ImageIn(world, Pending.None);

        var wrongLeaf = () => MachineCore.Apply(world.Program, world.Policy, image, new LeafStarted(MachineNodePath.Of("b")), Start);
        var otherNode = () => MachineCore.Apply(world.Program, world.Policy,
            image with { Pending = new RunImageStarted(RunImageNodePath.Of(MachineNodePath.Of("b")), Start) },
            new LeafCompleted(RunImageValues.Canonicalize(world.Program, A, new Dictionary<string, object?>()).Json, null), Start);

        wrongLeaf.Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.ImagePendingMismatch);
        otherNode.Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.ImagePendingMismatch);
    }

    [Fact]
    public void An_image_of_another_program_is_refused_by_decide_and_apply()
    {
        var world = Chain(["a"]);
        var other = Chain(["a", "b"]);
        var image = ImageIn(other, Pending.None);

        var decide = () => MachineCore.Decide(world.Program, world.Policy, image, Start);
        var apply = () => MachineCore.Apply(world.Program, world.Policy, image, new Cancel(), Start);

        decide.Should().Throw<RunImageException>().Which.Code.Should().Be(RunImageRules.ProgramMismatch);
        apply.Should().Throw<RunImageException>().Which.Code.Should().Be(RunImageRules.ProgramMismatch);
    }
}
