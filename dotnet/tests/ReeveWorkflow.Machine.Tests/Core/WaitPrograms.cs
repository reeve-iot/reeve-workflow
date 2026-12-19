using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;
using static ReeveWorkflow.Machine.Tests.Core.ContainerPrograms;

namespace ReeveWorkflow.Machine.Tests.Core;

internal static class WaitPrograms
{
    public static WaitWorld Root(Action<WaitPlan, FakeTimeProvider> plan, Action<WorkflowNodeDefinition>? tune = null, string[]? nodes = null, Func<string, bool>? waits = null) =>
        WaitWorlds.Chain(nodes ?? ["a", "w", "b"], waits ?? (id => id == "w"), plan, tune);

    public static WaitWorld ForLoop(int iterations, Action<WaitPlan, FakeTimeProvider> plan, params (string Key, object Value)[] loopConfig)
    {
        var clock = new FakeTimeProvider(CoreWorld.Start);
        var state = new RecordingLedger();
        var waitPlan = new WaitPlan();
        plan(waitPlan, clock);
        var body = Canvas([Node("w", WaitBlock.DefaultTypeId)], Edge("e0", "bin", "w"));
        var loop = Box("f", "ForLoop", [("To", iterations), .. loopConfig], Body(body));
        var world = CoreWorld.Custom(
            Graph([StartNode(), loop, Output()], [Edge("e0", "start", "f"), Edge("o1", "f", "out", ("Iterations", "Count"))]),
            Out(("Count", PortValueType.Int)), state, [new WaitBlock(state, waitPlan, clock)], clock: clock);
        return new WaitWorld(world, waitPlan, clock);
    }
}
