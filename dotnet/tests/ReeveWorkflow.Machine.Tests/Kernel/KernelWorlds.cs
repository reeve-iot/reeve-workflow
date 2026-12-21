using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Machine.Kernel;
using ReeveWorkflow.Machine.Testing;
using ReeveWorkflow.Machine.Tests.Core;

namespace ReeveWorkflow.Machine.Tests.Kernel;

internal static class KernelWorlds
{
    public static DateTimeOffset T => CoreWorld.Start;

    public static MachineWorld Of(CoreWorld world, params MachineDelivery[] deliveries) =>
        world.World.WithStart(world.Begin() with { UserId = world.Root.OwnerId }).WithDeliveries(deliveries);

    public static MachineWorld Of(WaitWorld world, params MachineDelivery[] deliveries) => Of(world.World, deliveries);

    public static MachineWorld Trigger(TimeSpan? timeout = null) => Of(WaitPrograms.Root((plan, _) => plan.Trigger("w", ["k"], timeout)));

    public static MachineWorld Chain() => Of(CoreWorld.Chain(["a", "b", "c"]));

    public static MachineWorld Sleep(int milliseconds) => Of(WaitPrograms.Sleep(milliseconds));

    public static MachineWorld Recheck(TimeSpan interval, TimeSpan? timeout = null) =>
        Of(WaitPrograms.Recheck("expr:${previous.a.Out} == \"never\"", interval, timeout));

    public static MachineWorld Predicate() => Of(WaitPrograms.Predicate());

    public static MachineRunDelivery Delivery(this KernelRig rig, string key = "k", long? sequence = null, IReadOnlyDictionary<string, object?>? variables = null) =>
        new(key, sequence ?? rig.Store.Row(rig.ExecutionId).WaitSequence, null, variables);

    public static async Task<(MachineRunStep Last, bool Promoted)> SettleAsync(this MachineRunKernel kernel, CancellationToken stop = default)
    {
        var promoted = false;
        for (var turn = 0; turn < 1000; turn++)
        {
            var step = await kernel.StepAsync(stop);
            promoted |= step.PromoteWorkflow;
            if (step is not MachineRunStep.Continue)
                return (step, promoted);
        }

        throw new InvalidOperationException("The kernel kept answering Continue.");
    }

    public static async Task<(MachineRunStep Last, IReadOnlyList<Exception> Failures)> SettleAllAsync(this MachineRunKernel kernel, CancellationToken stop = default)
    {
        var failures = new List<Exception>();
        for (var turn = 0; turn < 1000; turn++)
        {
            var step = await kernel.StepAsync(stop);
            failures.AddRange(step.Failures);
            if (step is not MachineRunStep.Continue)
                return (step, failures);
        }

        throw new InvalidOperationException("The kernel kept answering Continue.");
    }

    public static async Task<(MachineRunKernel Kernel, MachineRunStep Last)> ActiveAsync(this KernelRig rig)
    {
        var kernel = rig.NewKernel();
        var activation = await kernel.ActivateAsync(CancellationToken.None);
        if (activation is not MachineRunActivation.Step and not MachineRunActivation.Idle)
            throw new InvalidOperationException($"The kernel answered {activation} to the activation.");
        var last = activation is MachineRunActivation.Step ? (await kernel.SettleAsync()).Last : new MachineRunStep.Idle();
        return (kernel, last);
    }
}
