using AwesomeAssertions;

namespace ReeveWorkflow.Machine.Tests.Core;

internal static class AttemptSteps
{
    public static MachineStep Begin(MachineProgram program, MachineBlockPolicy policy, RunImage image) =>
        MachineCore.Apply(program, policy, image, new RunRestarted(), NotBeforeOf(image));

    public static DateTimeOffset NotBeforeOf(RunImage image) => image.Pending.Should().BeOfType<RunImageRestarting>().Subject.NotBefore;

    public static (RunImage Image, IReadOnlyList<MachineEvent> Events) Through(MachineProgram program, MachineBlockPolicy policy, RunImage image, DateTimeOffset at)
    {
        var events = new List<MachineEvent>();
        while (true)
        {
            switch (MachineCore.Decide(program, policy, image, at))
            {
                case Wait { Kind: MachineWaitKind.Attempt, WakeAt: { } wake }:
                    at = wake;
                    break;
                case Advance advance:
                    var step = MachineCore.Apply(program, policy, image, advance.Input, at);
                    events.AddRange(step.Events);
                    image = step.Image;
                    break;
                default:
                    return (image, events);
            }
        }
    }
}
