using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;

namespace ReeveWorkflow.Machine.Tests.Core;

internal sealed record WaitWorld(CoreWorld World, WaitPlan Plan, FakeTimeProvider Clock)
{
    public MachineProgram Program => World.Program;

    public MachineLinkedStart Linked => World.Linked;

    public MachineBlockPolicy Policy => World.Policy;

    public RecordingLedger State => World.State;
}

internal static class WaitWorlds
{
    public static WaitWorld Chain(
        string[] nodes, Func<string, bool> waits, Action<WaitPlan, FakeTimeProvider>? plan = null, Action<WorkflowNodeDefinition>? tune = null,
        RecordingLedger? state = null, IReadOnlyCollection<string>? durableSleeps = null, FakeTimeProvider? clock = null,
        ReeveWorkflow.Core.Expressions.IHelperResolver? helpers = null, IReadOnlyList<ReeveWorkflow.Core.Expressions.WorkflowExpressionNamespace>? namespaces = null,
        ReeveWorkflow.Core.Compilation.CompilationOptions? compilation = null, bool idempotentWait = true)
    {
        clock ??= new FakeTimeProvider(CoreWorld.Start);
        state ??= new RecordingLedger();
        var waitPlan = new WaitPlan();
        plan?.Invoke(waitPlan, clock);
        var definitions = nodes.Select(id => Node(id, waits(id) ? WaitBlock.DefaultTypeId : ScriptBlock.Id)).ToList();
        foreach (var definition in definitions)
            tune?.Invoke(definition);
        var all = new List<WorkflowNodeDefinition> { StartNode() };
        all.AddRange(definitions);
        all.Add(Node("out", WorkflowGraphHelpers.WorkflowOutputBlockTypeId));
        var edges = new List<WorkflowConnectionDefinition> { Edge("e0", "start", nodes[0], ("Name", "In")) };
        for (var index = 1; index < nodes.Length; index++)
            edges.Add(Edge($"e{index}", nodes[index - 1], nodes[index], ("Out", "In")));
        edges.Add(Edge("eo", nodes[^1], "out", ("Out", "Result")));
        var world = CoreWorld.Custom(
            Graph(all, edges), Support.MachineFixtures.ChainSignature, state, [new WaitBlock(state, waitPlan, clock, idempotent: idempotentWait)], durableSleeps: durableSleeps, clock: clock, helpers: helpers, namespaces: namespaces,
            compilation: compilation ?? (helpers is null ? null : new ReeveWorkflow.Core.Compilation.CompilationOptions { HelperResolver = helpers }.WithHelperChecks(
                new Dictionary<ReeveWorkflow.Core.Expressions.HelperPath, ReeveWorkflow.Core.Expressions.NamespacePathCheckAnswer>
                {
                    [new ReeveWorkflow.Core.Expressions.HelperPath(["k"])] = new(ReeveWorkflow.Core.Expressions.NamespacePathCheck.Yes, "String"),
                })));
        return new WaitWorld(world, waitPlan, clock);
    }

    public static WaitWorld Trigger(TimeSpan? timeout = null, string node = "a") =>
        Chain([node], _ => true, (plan, _) => plan.Trigger(node, ["k"], timeout));
}
