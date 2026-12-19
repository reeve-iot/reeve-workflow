namespace ReeveWorkflow.Machine;

internal static class MachineWaitDeadlines
{
    public static RunImage Rebase(MachineProgram program, MachineBlockPolicy policy, RunImage image, DateTimeOffset instant) => image with
    {
        Clock = image.Clock with { Deadline = RunDeadline(image, instant) },
        Frames = [.. image.Frames.Select(frame => frame is RunImageRegionFrame { Deadline: not null } region ? RebaseRegion(program, policy, region, instant) : frame)],
    };

    public static IReadOnlyList<RunImageFrame> RebaseFrames(
        MachineProgram program, MachineBlockPolicy policy, IReadOnlyList<RunImageFrame> frames, DateTimeOffset instant) =>
        [.. frames.Select(frame => frame is RunImageRegionFrame { Deadline: not null } region ? RebaseRegion(program, policy, region, instant) : frame)];

    public static DateTimeOffset? Earliest(MachineProgram program, MachineBlockPolicy policy, RunImage image, DateTimeOffset instant)
    {
        var rebased = Rebase(program, policy, image, instant);
        return rebased.Frames.OfType<RunImageRegionFrame>().Select(frame => frame.Deadline).Append(rebased.Clock.Deadline)
            .Where(deadline => deadline is not null).Min();
    }

    private static DateTimeOffset? RunDeadline(RunImage image, DateTimeOffset instant) =>
        image.Clock.Deadline is not null && image.Run.TimeoutSeconds is > 0 and var seconds ? instant + TimeSpan.FromSeconds(seconds) : image.Clock.Deadline;

    private static RunImageRegionFrame RebaseRegion(MachineProgram program, MachineBlockPolicy policy, RunImageRegionFrame frame, DateTimeOffset instant) =>
        MachineResilience.OfContainer(program.EvaluationOf(frame.Node.ToMachine()), policy).Timeout is { } timeout ? frame with { Deadline = instant + timeout } : frame;
}
