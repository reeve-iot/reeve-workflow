using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests.Core;

internal sealed record WaitScenario(
    string Name, Func<WaitWorld> Create, IReadOnlyList<MachineDelivery> Deliveries, IReadOnlyCollection<string>? DurableSleeps = null, ReeveWorkflow.Core.Model.WorkflowRetryPolicy? Retry = null)
{
    public MachineWorld Started(WaitWorld world) =>
        world.World.World.WithStart(world.World.Begin(retry: Retry) with { UserId = world.World.Root.OwnerId }).WithDeliveries(Deliveries);

    public async Task<(MachineDriveResult Machine, WaitWorld World)> DriveAsync()
    {
        var world = Create();
        var driven = await new MachineReferenceDriver(Started(world)).RunAsync();
        return (driven, world);
    }
}
