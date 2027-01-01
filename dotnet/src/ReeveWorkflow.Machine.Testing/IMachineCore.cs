namespace ReeveWorkflow.Machine.Testing;

internal interface IMachineCore
{
    MachineStep Start(MachineLinkedStart linked, MachineBlockPolicy policy, MachineRunStart start, DateTimeOffset now);

    MachineAction Decide(MachineProgram program, MachineBlockPolicy policy, RunImage image, DateTimeOffset now, DateTimeOffset? checkedAt);

    MachineStep Apply(MachineProgram program, MachineBlockPolicy policy, RunImage image, MachineInput input, DateTimeOffset now);
}

internal sealed class MachineCoreAdapter : IMachineCore
{
    public static MachineCoreAdapter Instance { get; } = new();

    public static Func<IMachineCore> Factory { get; } = () => Instance;

    public MachineStep Start(MachineLinkedStart linked, MachineBlockPolicy policy, MachineRunStart start, DateTimeOffset now) =>
        MachineCore.Start(linked, policy, start, now);

    public MachineAction Decide(MachineProgram program, MachineBlockPolicy policy, RunImage image, DateTimeOffset now, DateTimeOffset? checkedAt) =>
        MachineCore.Decide(program, policy, image, now, checkedAt);

    public MachineStep Apply(MachineProgram program, MachineBlockPolicy policy, RunImage image, MachineInput input, DateTimeOffset now) =>
        MachineCore.Apply(program, policy, image, input, now);
}
