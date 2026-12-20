namespace ReeveWorkflow.Machine;

internal static class MachineWaitDeadlines
{
    public static RunImage Rebase(MachineProgram program, MachineBlockPolicy policy, RunImage image, DateTimeOffset instant) => image with
    {
        Clock = image.Clock with { Deadline = RunDeadline(image, instant) },
        Frames = RebaseFrames(program, policy, image.Frames, instant),
    };

    public static IReadOnlyList<RunImageFrame> RebaseFrames(
        MachineProgram program, MachineBlockPolicy policy, IReadOnlyList<RunImageFrame> frames, DateTimeOffset instant) =>
        [.. frames.Select(frame => frame is RunImageRegionFrame { Deadline: not null } region ? RebaseRegion(program, policy, region, instant) : frame)];

    private static DateTimeOffset? RunDeadline(RunImage image, DateTimeOffset instant) =>
        image.Clock.Deadline is not null && image.Run.TimeoutSeconds is > 0 and var seconds ? instant + TimeSpan.FromSeconds(seconds) : image.Clock.Deadline;

    private static RunImageRegionFrame RebaseRegion(MachineProgram program, MachineBlockPolicy policy, RunImageRegionFrame frame, DateTimeOffset instant) =>
        MachineResilience.OfContainer(program.EvaluationOf(frame.Node.ToMachine()), policy).Timeout is { } timeout ? frame with { Deadline = instant + timeout } : frame;
}
