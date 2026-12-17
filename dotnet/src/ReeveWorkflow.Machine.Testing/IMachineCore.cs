namespace ReeveWorkflow.Machine.Testing;

internal interface IMachineCore
{
    MachineStep Start(MachineProgram program, MachineBlockPolicy policy, MachineRunStart start, DateTimeOffset now);

    MachineAction Decide(MachineProgram program, MachineBlockPolicy policy, RunImage image, DateTimeOffset now);

    MachineStep Apply(MachineProgram program, MachineBlockPolicy policy, RunImage image, MachineInput input, DateTimeOffset now);
}

internal sealed class MachineCoreAdapter : IMachineCore
{
    public static MachineCoreAdapter Instance { get; } = new();

    public static Func<IMachineCore> Factory { get; } = () => Instance;

    public MachineStep Start(MachineProgram program, MachineBlockPolicy policy, MachineRunStart start, DateTimeOffset now) =>
        MachineCore.Start(program, policy, start, now);

    public MachineAction Decide(MachineProgram program, MachineBlockPolicy policy, RunImage image, DateTimeOffset now) =>
        MachineCore.Decide(program, policy, image, now);

    public MachineStep Apply(MachineProgram program, MachineBlockPolicy policy, RunImage image, MachineInput input, DateTimeOffset now) =>
        MachineCore.Apply(program, policy, image, input, now);
}
