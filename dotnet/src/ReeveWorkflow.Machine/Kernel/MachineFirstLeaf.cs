namespace ReeveWorkflow.Machine.Kernel;

internal static class MachineFirstLeaf
{
    public static RunImage? Started(MachineProgram program, MachineBlockPolicy policy, RunImage image)
    {
        var at = image.Clock.StartedAt;
        if (MachineCore.Decide(program, policy, image, at) is not InvokeLeaf invoke || !MayRunAgain(program, policy, invoke.Node))
            return null;
        var step = MachineCore.Apply(program, policy, image, new LeafStarted(invoke.Node), at);
        return step.Events is [NodeStarted] ? step.Image : null;
    }

    public static RunImage? Withdrawn(MachineProgram program, MachineBlockPolicy policy, RunImage image) =>
        image.Pending is RunImageStarted started && MayRunAgain(program, policy, started.Node.ToMachine())
            ? image with { Pending = new RunImageNotPending(), LeafStates = [.. image.LeafStates.Where(state => state.Node != started.Node)] }
            : null;

    private static bool MayRunAgain(MachineProgram program, MachineBlockPolicy policy, MachineNodePath node) =>
        program.LeafOf(node) is { } leaf && policy.IsIdempotent(leaf);
}
