using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Core.Compilation;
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

    public static WaitWorld ForLoopWithUnusedRetryCount(int iterations, Action<WaitPlan, FakeTimeProvider> plan)
    {
        var clock = new FakeTimeProvider(CoreWorld.Start);
        var state = new RecordingLedger();
        var waitPlan = new WaitPlan();
        plan(waitPlan, clock);
        var wait = Node("w", WaitBlock.DefaultTypeId);
        CoreWorld.Configure(wait, ("retryCount", 2));
        var body = Canvas([wait], Edge("e0", "bin", "w"));
        var loop = Box("f", "ForLoop", [("To", iterations)], Body(body));
        var world = CoreWorld.Custom(
            Graph([StartNode(), loop, Output()], [Edge("e0", "start", "f"), Edge("o1", "f", "out", ("Iterations", "Count"))]),
            Out(("Count", PortValueType.Int)), state, [new WaitBlock(state, waitPlan, clock, idempotent: false)], clock: clock);
        return new WaitWorld(world, waitPlan, clock);
    }

    public static WaitWorld Faulting(NodeErrorPolicy policy, string? defaults = null, string? laterFailure = null, bool unusedRetryCount = false)
    {
        var world = WaitWorlds.Chain(
            ["a", "w", "b"], id => id == "w", (plan, _) => plan.Trigger("w", ["k"]),
            node =>
            {
                if (node.Id != "w")
                    return;
                node.ErrorPolicy = new NodeErrorConfig(policy, defaults);
                if (unusedRetryCount)
                    CoreWorld.Configure(node, ("retryCount", 2));
            },
            idempotentWait: !unusedRetryCount);
        if (laterFailure is { } failing)
            world.State.Throw(failing, call => call < 2 ? new InvalidOperationException("later") : null);
        return world;
    }

    public static WaitWorld SkippedWithALaterFailure()
    {
        var clock = new FakeTimeProvider(CoreWorld.Start);
        var state = new RecordingLedger();
        var waitPlan = new WaitPlan().Trigger("w", ["k"]);
        var wait = Node("w", WaitBlock.DefaultTypeId);
        wait.ErrorPolicy = new NodeErrorConfig(NodeErrorPolicy.Skip, null);
        var graph = Graph(
            [StartNode(), Node("a", ScriptBlock.Id), wait, Node("b", ScriptBlock.Id), Node("c", ScriptBlock.Id), Output()],
            [
                Edge("e0", "start", "a", ("Name", "In")), Edge("e1", "a", "w", ("Out", "In")), Edge("e2", "w", "b", ("Out", "In")),
                Edge("e3", "a", "c", ("Out", "In")), Edge("eo", "c", "out", ("Out", "Result")),
            ]);
        var world = CoreWorld.Custom(graph, Support.MachineFixtures.ChainSignature, state, [new WaitBlock(state, waitPlan, clock)], clock: clock);
        state.Throw("c", call => call < 2 ? new InvalidOperationException("later") : null);
        return new WaitWorld(world, waitPlan, clock);
    }

    public static WaitWorld FaultedInALoop(int iterations, NodeErrorPolicy policy, string? defaults = null)
    {
        var clock = new FakeTimeProvider(CoreWorld.Start);
        var state = new RecordingLedger();
        var waitPlan = new WaitPlan().Trigger("w", ["k"]);
        var wait = Node("w", WaitBlock.DefaultTypeId);
        wait.ErrorPolicy = new NodeErrorConfig(policy, defaults);
        var loop = Box("f", "ForLoop", [("To", iterations)], Body(Canvas([wait], Edge("e0", "bin", "w"))));
        var world = CoreWorld.Custom(
            Graph([StartNode(), loop, Node("b", ScriptBlock.Id), Output()], [Edge("e0", "start", "f"), Edge("e1", "f", "b"), Edge("o1", "f", "out", ("Iterations", "Count"))]),
            Out(("Count", PortValueType.Int)), state, [new WaitBlock(state, waitPlan, clock)], clock: clock);
        state.Throw("b", call => call < 2 ? new InvalidOperationException("later") : null);
        return new WaitWorld(world, waitPlan, clock);
    }

    public static WaitWorld FaultedInATryBody()
    {
        var clock = new FakeTimeProvider(CoreWorld.Start);
        var state = new RecordingLedger();
        var waitPlan = new WaitPlan().Trigger("w", ["k"]);
        var tryBody = Canvas([Node("w", WaitBlock.DefaultTypeId)], Edge("e0", "bin", "w"), Edge("o", "w", "bout", ("Out", "v")));
        var catchBody = Canvas([Lib("k", ScriptBlock.Id)], Edge("e0", "bin", "k"), Edge("o", "k", "bout", ("Out", "v")));
        var finallyBody = Canvas([Lib("z", ScriptBlock.Id)], Edge("e0", "bin", "z"));
        var guarded = TryPrograms.Try("t", tryBody, catchBody, finallyBody);
        var world = CoreWorld.Custom(
            Graph([StartNode(), guarded, Node("b", ScriptBlock.Id), Output()], [Edge("e0", "start", "t"), Edge("e1", "t", "b", ("v", "In")), Edge("eo", "b", "out", ("Out", "Result"))]),
            Support.MachineFixtures.ChainSignature, state, [new WaitBlock(state, waitPlan, clock)], clock: clock);
        state.Throw("b", call => call < 2 ? new InvalidOperationException("later") : null);
        return new WaitWorld(world, waitPlan, clock);
    }

    public static WaitWorld UnbuildableEnd(Action<WaitPlan, FakeTimeProvider> plan)
    {
        var clock = new FakeTimeProvider(CoreWorld.Start);
        var state = new RecordingLedger();
        var waitPlan = new WaitPlan();
        plan(waitPlan, clock);
        var graph = Graph(
            [StartNode(), Node("a", ScriptBlock.Id), Node("w", WaitBlock.DefaultTypeId), Output()],
            [Edge("e0", "start", "a", ("Name", "In")), Edge("e1", "a", "w", ("Out", "In")), ProjectionEdge("o1", "w", "out", "Doc", "Missing", "$.a[5]")]);
        return new WaitWorld(CoreWorld.Custom(graph, Out(("Missing", PortValueType.Int)), state, [new WaitBlock(state, waitPlan, clock)], clock: clock), waitPlan, clock);
    }

    public static WaitWorld Predicate(Action<WaitPlan, FakeTimeProvider>? plan = null, string condition = "expr:${value} > 5", TimeSpan? timeout = null) =>
        Root(plan ?? ((waits, _) => waits.Trigger("w", ["k"], timeout, new WorkflowWaitCheck(WaitBlock.PredicatePort.Name), """{"h":1}""")),
            node =>
            {
                if (node.Id == "w")
                    CoreWorld.Configure(node, (WaitBlock.PredicatePort.Name, condition));
            });

    public static WaitWorld Recheck(string condition, TimeSpan interval, TimeSpan? timeout = null, IReadOnlyCollection<string>? keys = null) =>
        Root((plan, _) => plan.Recheck("w", interval, keys, timeout),
            node =>
            {
                if (node.Id == "w")
                    CoreWorld.Configure(node, (WaitBlock.ConditionPort.Name, condition));
            });

    public static WaitWorld Sleep(int milliseconds, int iterations = 0, long maxOutputBytes = ReeveWorkflow.Core.Execution.WorkflowGraphExecutorOptions.DefaultMaxNodeOutputBytes)
    {
        var clock = new FakeTimeProvider(CoreWorld.Start);
        var state = new RecordingLedger();
        WorkflowDefinition graph;
        var sleep = Node("s", "WaitForDuration", new Dictionary<string, object?> { ["DurationMs"] = milliseconds });
        if (iterations == 0)
        {
            graph = Graph(
                [StartNode(), Node("a", ScriptBlock.Id), sleep, Node("b", ScriptBlock.Id), Output()],
                [Edge("e0", "start", "a", ("Name", "In")), Edge("e1", "a", "s"), Edge("e2", "s", "b"), Edge("e3", "b", "out", ("Out", "Result"))]);
            return new WaitWorld(CoreWorld.Custom(graph, Support.MachineFixtures.ChainSignature, state, [], durableSleeps: ["WaitForDuration"], clock: clock, maxOutputBytes: maxOutputBytes), new WaitPlan(), clock);
        }

        var body = Canvas([Node("s", "WaitForDuration", new Dictionary<string, object?> { ["DurationMs"] = milliseconds })], Edge("e0", "bin", "s"));
        var loop = Box("f", "ForLoop", [("To", iterations)], Body(body));
        graph = Graph([StartNode(), loop, Output()], [Edge("e0", "start", "f"), Edge("o1", "f", "out", ("Iterations", "Count"))]);
        return new WaitWorld(CoreWorld.Custom(graph, Out(("Count", PortValueType.Int)), state, [], durableSleeps: ["WaitForDuration"], clock: clock, maxOutputBytes: maxOutputBytes), new WaitPlan(), clock);
    }
}
