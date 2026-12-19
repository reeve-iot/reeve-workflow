using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using ReeveWorkflow.Machine.Tests.Leaf;
using ReeveWorkflow.Machine.Tests.Support;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;
using static ReeveWorkflow.Machine.Tests.Core.ContainerPrograms;
using static ReeveWorkflow.Machine.Tests.Support.MachineFixtures;

namespace ReeveWorkflow.Machine.Tests.Core;

internal static class CallPrograms
{
    public static readonly Guid A = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000000a");

    public static readonly Guid B = Guid.Parse("bbbbbbbb-0000-0000-0000-00000000000b");

    public static readonly Guid C = Guid.Parse("cccccccc-0000-0000-0000-00000000000c");

    public static Guid VersionOf(Guid workflow) => Guid.Parse(workflow.ToString().Replace("0000-0000", "1111-2222")[..^0]);

    public static IBlockShapeSource Shapes() =>
        new CatalogueBlockShapeSource(LeafWorld.BlocksWith(new RecordingBlock(new RecordingLedger(), true, false, ScriptBlock.Id, "Script"), new CountBlock(new RecordingLedger()), new SourceBlock()));

    public static CanvasSignature Sig { get; } = Signature(
        inputs: [("Name", PortValueType.String, false)], outputs: [("Result", PortValueType.String, false)]);

    public static WorkflowNodeDefinition Call(string id, Guid callee, NodeErrorConfig? policy = null, params (string Key, object Value)[] config)
    {
        var node = Lib(id, "SubWorkflow", [("WorkflowId", callee.ToString()), .. config]);
        if (policy is not null)
            node.ErrorPolicy = policy;
        return node;
    }

    public static WorkflowDefinition Callee(string node = "c", string block = CountBlock.Id) =>
        Graph(
            [StartNode(), Lib(node, block), Output()],
            [Edge("e0", "start", node, ("Name", "In")), Edge("o", node, "out", ("Out", "Result"))]);

    public static CanvasSignature SigRequired { get; } = Signature(
        inputs: [("Name", PortValueType.String, true)], outputs: [("Result", PortValueType.String, false)]);

    public static MachineCompiledWorkflow CalleeOf(
        Guid id, WorkflowDefinition graph, IReadOnlyList<MachineCompiledWorkflow>? calls = null, CanvasSignature? signature = null, bool callsItself = false) =>
        calls is { Count: > 0 } || callsItself
            ? MachineCompiledWorkflow.CompileCalling(graph, Shapes(), signature ?? Sig, calls ?? [], null, null, id, VersionOf(id), callsItself)
            : MachineCompiledWorkflow.Compile(graph, Shapes(), signature ?? Sig, null, null, id, VersionOf(id));

    public static WorkflowDefinition Root(params WorkflowNodeDefinition[] calls)
    {
        var nodes = new List<WorkflowNodeDefinition>([StartNode(), .. calls, Output()]);
        var edges = new List<WorkflowConnectionDefinition>();
        var previous = "start";
        foreach (var call in calls)
        {
            edges.Add(Edge($"in{call.Id}", previous == "start" ? "start" : "start", call.Id, ("Name", "Name")));
            previous = call.Id;
        }

        edges.Add(Edge("eo", calls.Last().Id, "out", ("Result", "Result")));
        return Graph(nodes, edges);
    }

    public static CoreWorld World(WorkflowDefinition root, params MachineCompiledWorkflow[] callees)
    {
        var ledger = new RecordingLedger();
        return CoreWorld.Custom(root, Sig, ledger, [new SourceBlock(), new CountBlock(ledger)], callees: callees);
    }

    public static MachineScenario Of(string name)
    {
        var scenario = Table[name];
        return new MachineScenario(name, () =>
        {
            var world = scenario.World();
            return world.World.WithStart(scenario.Begin(world));
        });
    }

    public static IEnumerable<string> Names => Table.Keys;

    internal static MachineCoreDrivenTests.Scenario ScenarioOf(string name) => Table[name];

    public const string ExecutionId = "call-execution-id";

    public const string ExecutionIdReason = "A callee leaf sees the run's execution id, not the id of a child run, so a block that counts by (execution id, node id) keeps one count across the calls of a callee, and across the root and a call of the root, where 1.x counts from one in every child run.";

    internal sealed record Intended(string Scope, IReadOnlyList<string> Machine, IReadOnlyList<string> OneX);

    private static string CallStep(string node, string? name, Guid callee, string result) =>
        $"step {node}|SubWorkflow|Succeeded||-|{{{(name is null ? string.Empty : $"\"Name\":\"{name}\",")}\"WorkflowId\":\"{callee}\"}}|{{\"Result\":\"{result}\"}}";

    private static string CountStep(string node, string? input, int number, string? label = null) =>
        $"step {node}|count|Succeeded||-|{(input is null ? "-" : $"{{\"In\":\"{input}\"}}")}|{{\"Continue\":{(number < 3 ? "true" : "false")},\"N\":{number},\"Out\":\"{label ?? node}#{number}\"}}";

    private const string LoopStep = "step f|ForLoop|Succeeded||-|{\"To\":3}|{\"Iterations\":3}";

    public static IReadOnlyList<Intended> IntendedOf(string name) => name switch
    {
        "call: the same callee called from two sites" =>
        [
            new("root", [CallStep("one", "n", A, "c#1"), CallStep("two", "n", A, "c#2")], [CallStep("one", "n", A, "c#1"), CallStep("two", "n", A, "c#1")]),
            new("call 1", [CountStep("c", "n", 2)], [CountStep("c", "n", 1)]),
        ],
        "call: the same callee called from two sites with different arguments" =>
        [
            new("root", [CallStep("one", "n", A, "c#1"), CountStep("pre", "n", 1), CallStep("two", "pre#1", A, "c#2")],
                [CallStep("one", "n", A, "c#1"), CountStep("pre", "n", 1), CallStep("two", "pre#1", A, "c#1")]),
            new("call 1", [CountStep("c", "pre#1", 2)], [CountStep("c", "pre#1", 1)]),
        ],
        "call: a callee called in each iteration of a ForLoop" =>
        [
            new("root", [CallStep("k", null, A, "c#1"), CallStep("k", null, A, "c#2"), CallStep("k", null, A, "c#3"), LoopStep],
                [CallStep("k", null, A, "c#1"), CallStep("k", null, A, "c#1"), CallStep("k", null, A, "c#1"), LoopStep]),
            new("call 1", [CountStep("c", null, 2)], [CountStep("c", null, 1)]),
            new("call 2", [CountStep("c", null, 3)], [CountStep("c", null, 1)]),
        ],
        "call: the root calls itself once under EmitError" =>
        [
            new("root", [CallStep("call", "n", Guid.Parse("11111111-1111-1111-1111-111111111111"), "t#1"), CountStep("t", "n", 2)],
                [CallStep("call", "n", Guid.Parse("11111111-1111-1111-1111-111111111111"), "t#1"), CountStep("t", "n", 1)]),
        ],
        _ => [],
    };

    public const string TimerReason = "The program waits on a node or call timeout, which the machine runs on the fake clock and the real 1.x engine would wait out in real time.";

    public static readonly IReadOnlyDictionary<string, string> NotComparableReasons = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["call: the call node times out and is retried"] = TimerReason,
        ["call: the call node times out without a retry"] = TimerReason,
        ["call: the call node times out while the run is inside a Try of the callee"] = TimerReason,
        ["call: a Rethrow in a callee reaches the Catch of the caller"] = "A Rethrow reaching a Try call is caught by that Try's Catch in the machine (nested-rethrow-reaches-the-outer-catch, accepted at stop point 2) and ends the 1.x run; a direct test pins both sides.",
        ["call: the default timeout of the call node is 30 seconds"] = TimerReason,
    };

    public static IEnumerable<string> Comparable => Table.Keys.Where(name => !NotComparableReasons.ContainsKey(name));

    private static readonly Dictionary<string, MachineCoreDrivenTests.Scenario> Table = Build();

    private static Dictionary<string, MachineCoreDrivenTests.Scenario> Build()
    {
        var table = new Dictionary<string, MachineCoreDrivenTests.Scenario>();

        table["call: a callee of one leaf"] = Run(() => World(Root(Call("call", A)), CalleeOf(A, Callee())));
        table["call: a callee of two leaves"] = Run(() => World(
            Root(Call("call", A)),
            CalleeOf(A, Graph(
                [StartNode(), Lib("c", CountBlock.Id), Lib("d", CountBlock.Id), Output()],
                [Edge("e0", "start", "c", ("Name", "In")), Edge("e1", "c", "d", ("Out", "In")), Edge("o", "d", "out", ("Out", "Result"))]))));
        table["call: the same callee called from two sites"] = Run(() => World(
            Root(Call("one", A), Call("two", A)), CalleeOf(A, Callee())));
        table["call: nested calls three deep with the same node ids"] = Run(() => World(
            Root(Call("c", A)),
            CalleeOf(A, Graph(
                [StartNode(), Call("c", B), Output()],
                [Edge("e0", "start", "c", ("Name", "Name")), Edge("o", "c", "out", ("Result", "Result"))]),
                [CalleeOf(B, Graph(
                    [StartNode(), Call("c", C), Output()],
                    [Edge("e0", "start", "c", ("Name", "Name")), Edge("o", "c", "out", ("Result", "Result"))]),
                    [CalleeOf(C, Callee())])]),
            CalleeOf(B, Graph(
                [StartNode(), Call("c", C), Output()],
                [Edge("e0", "start", "c", ("Name", "Name")), Edge("o", "c", "out", ("Result", "Result"))]),
                [CalleeOf(C, Callee())]),
            CalleeOf(C, Callee())));
        table["call: a callee leaf fails under FailWorkflow on the call node"] = Run(() => Failing(null));
        table["call: a callee leaf fails under EmitError on the call node"] = Run(() => Failing(Policy(NodeErrorPolicy.EmitError)));
        table["call: a callee leaf fails under Skip on the call node"] = Run(() => Failing(Policy(NodeErrorPolicy.Skip)));
        table["call: a callee leaf fails under ContinueWithDefault on the call node"] = Run(() => Failing(Policy(NodeErrorPolicy.ContinueWithDefault, "{\"Result\":\"fallback\"}")));

        table["call: the call node times out and is retried"] = Run(() =>
        {
            var world = World(Root(Call("call", A, null, ("timeoutSeconds", 4), ("retryCount", 1), ("retryEnabled", true), ("retryBackoffSeconds", 1))), CalleeOf(A, Callee()));
            HangOn(world, "c", 1);
            return world;
        });
        table["call: the call node times out without a retry"] = Run(() =>
        {
            var world = World(Root(Call("call", A, Policy(NodeErrorPolicy.EmitError), ("timeoutSeconds", 4))), CalleeOf(A, Callee()));
            HangOn(world, "c", 1);
            return world;
        });
        table["call: the default timeout of the call node is 30 seconds"] = Run(() =>
        {
            var world = World(Root(Call("call", A, Policy(NodeErrorPolicy.EmitError))), CalleeOf(A, Callee()));
            HangOn(world, "c", 1);
            return world;
        });

        table["call: a callee called in each iteration of a ForLoop"] = Run(() =>
        {
            var ledger = new RecordingLedger();
            var loop = Box("f", "ForLoop", Config(("To", 3)), Body(Canvas([Call("k", A)], Edge("e0", "bin", "k"))), null, null);
            return CoreWorld.Custom(
                Graph([StartNode(), loop, Output()], [Edge("e0", "start", "f"), Edge("o1", "f", "out", ("Iterations", "Count"))]),
                Out(("Count", PortValueType.Int)), ledger, [new SourceBlock(), new CountBlock(ledger)], callees: [CalleeOf(A, Callee())]);
        });

        table["call: a callee under a Try, failing into Catch"] = Run(() =>
        {
            var ledger = new RecordingLedger();
            var world = CoreWorld.Custom(
                Graph(
                    [StartNode(), TryPrograms.Try("tc", Canvas([Call("k", A)], Edge("e0", "bin", "k"), Edge("o", "k", "bout", ("Result", "v"))), Leafy("cc"), Leafy("ff")), Output()],
                    [Edge("e0", "start", "tc"), Edge("o1", "tc", "out", ("v", "V"), ("CaughtError", "Caught"), ("ErrorMessage", "Msg"))]),
                Out(("V", PortValueType.String), ("Caught", PortValueType.Boolean), ("Msg", PortValueType.String)), ledger, [new SourceBlock(), new CountBlock(ledger)],
                callees: [CalleeOf(A, Callee())]);
            Throwing(world, "c", _ => new InvalidOperationException("boom"));
            return world;
        });

        table["call: a cycle through another callee fails the call node under EmitError"] = Run(() => World(
            Root(Call("call", A)),
            CalleeOf(A, Graph([StartNode(), Call("c", B), Output()], [Edge("e0", "start", "c", ("Name", "Name")), Edge("o", "c", "out", ("Result", "Result"))]), [CalleeOf(B, Callee())]),
            CalleeOf(B, Graph([StartNode(), Call("c", A, Policy(NodeErrorPolicy.EmitError)), Output()], [Edge("e0", "start", "c", ("Name", "Name")), Edge("o", "c", "out", ("Result", "Result"))]), [CalleeOf(A, Callee())])));

        table["call: a callee that calls itself fails the call node under EmitError and goes on"] = Run(() => World(
            Root(Call("call", A)),
            CalleeOf(A, Graph(
                [StartNode(), Lib("pre", CountBlock.Id), Call("s", A, Policy(NodeErrorPolicy.EmitError)), Lib("t", CountBlock.Id), Output()],
                [Edge("e0", "start", "pre", ("Name", "In")), Edge("ep", "pre", "s"), Edge("e1", "start", "t", ("Name", "In")), Edge("es", "s", "t"), Edge("o", "t", "out", ("Out", "Result"))]),
                callsItself: true)));

        table["call: an output of the callee cannot be built"] = Run(() => World(
            Graph([StartNode(), Call("call", A, Policy(NodeErrorPolicy.EmitError)), Output()],
                [Edge("e0", "start", "call", ("Name", "Name")), Edge("o", "call", "out", ("Missing", "Result"))]),
            CalleeOf(A, Graph(
                [StartNode(), Lib("src", SourceBlock.Id), Lib("pj", "ParseJson"), Output()],
                [Edge("e0", "start", "src"), Edge("e1", "src", "pj", ("Doc", "Json")), ProjectionEdge("o1", "pj", "out", "Value", "Missing", "$.a[5]")]),
                signature: Signature(inputs: [("Name", PortValueType.String, false)], outputs: [("Missing", PortValueType.String, false)]))));

        table["call: a callee that calls itself fails the call node under Skip"] = Run(() => World(
            Root(Call("call", A)),
            CalleeOf(A, Graph(
                [StartNode(), Call("s", A, Policy(NodeErrorPolicy.Skip)), Lib("t", CountBlock.Id), Output()],
                [Edge("e0", "start", "s", ("Name", "Name")), Edge("e1", "start", "t", ("Name", "In")), Edge("es", "s", "t"), Edge("o", "t", "out", ("Out", "Result"))]),
                callsItself: true)));

        table["call: the root calls itself once under EmitError"] = Run(() =>
        {
            var ledger = new RecordingLedger();
            var self = Call("call", Guid.Parse("11111111-1111-1111-1111-111111111111"), Policy(NodeErrorPolicy.EmitError));
            return CoreWorld.Custom(
                Graph([StartNode(), self, Lib("t", CountBlock.Id), Output()],
                    [Edge("e0", "start", "call", ("Name", "Name")), Edge("e1", "start", "t", ("Name", "In")), Edge("es", "call", "t"), Edge("o", "t", "out", ("Out", "Result"))]),
                Sig, ledger, [new SourceBlock(), new CountBlock(ledger)], callsItself: true);
        });

        table["call: a chain of eleven callees fails at the eleventh level under EmitError"] = Run(() => ChainOf(11));
        table["call: a chain of ten callees completes"] = Run(() => ChainOf(10));

        table["call: the same callee called from two sites with different arguments"] = Run(() => World(
            Graph(
                [StartNode(), Call("one", A), Lib("pre", CountBlock.Id), Call("two", A), Output()],
                [Edge("e0", "start", "one", ("Name", "Name")), Edge("e1", "start", "pre", ("Name", "In")), Edge("e2", "pre", "two", ("Out", "Name")),
                 Edge("e3", "one", "pre"), Edge("o", "two", "out", ("Result", "Result"))]),
            CalleeOf(A, Callee())));

        table["call: a Try around a call to a callee with a Try of its own"] = Run(() =>
        {
            var ledger = new RecordingLedger();
            var inner = Graph(
                [StartNode(), TryPrograms.Try("tc2", Leafy("t2"), Leafy("c2"), Leafy("f2")), Output()],
                [Edge("e0", "start", "tc2"), Edge("o", "tc2", "out", ("v", "Result"))]);
            var world = CoreWorld.Custom(
                Graph(
                    [StartNode(), TryPrograms.Try("tc", Canvas([Call("k", A)], Edge("e0", "bin", "k"), Edge("o", "k", "bout", ("Result", "v"))), Leafy("cc"), Leafy("ff")), Output()],
                    [Edge("e0", "start", "tc"), Edge("o1", "tc", "out", ("v", "V"), ("CaughtError", "Caught"), ("ErrorMessage", "Msg"))]),
                Out(("V", PortValueType.String), ("Caught", PortValueType.Boolean), ("Msg", PortValueType.String)), ledger, [new SourceBlock(), new CountBlock(ledger)],
                callees: [CalleeOf(A, inner)]);
            Throwing(world, "t2", _ => new InvalidOperationException("inner boom"));
            return world;
        });

        table["call: the call node times out while the run is inside a Try of the callee"] = Run(() =>
        {
            var inner = Graph(
                [StartNode(), TryPrograms.Try("tc2", Leafy("t2"), Leafy("c2"), Leafy("f2")), Output()],
                [Edge("e0", "start", "tc2"), Edge("o", "tc2", "out", ("v", "Result"))]);
            var world = World(Root(Call("call", A, null, ("timeoutSeconds", 4), ("retryCount", 1), ("retryEnabled", true), ("retryBackoffSeconds", 1))), CalleeOf(A, inner));
            HangOn(world, "t2", 1);
            return world;
        });

        table["call: a Rethrow in a callee reaches the Catch of the caller"] = Run(() =>
        {
            var ledger = new RecordingLedger();
            return CoreWorld.Custom(
                Graph(
                    [StartNode(), TryPrograms.Try("tc", Canvas([Call("k", A)], Edge("e0", "bin", "k")), Leafy("cc"), Leafy("ff")), Output()],
                    [Edge("e0", "start", "tc"), Edge("o1", "tc", "out", ("v", "V"), ("CaughtError", "Caught"), ("ErrorMessage", "Msg"))]),
                Out(("V", PortValueType.String), ("Caught", PortValueType.Boolean), ("Msg", PortValueType.String)), ledger, [new SourceBlock(), new CountBlock(ledger)],
                callees: [CalleeOf(A, Graph([StartNode(), Lib("r", "Rethrow", ("Message", "from the callee")), Output()], [Edge("e0", "start", "r"), Edge("o", "r", "out")]))]);
        });

        table["call: values the caller reads after the call stay alive inside the callee"] = Run(() => World(
            Graph(
                [StartNode(), Lib("pre", CountBlock.Id), Call("call", A), Lib("post", CountBlock.Id), Output()],
                [Edge("e0", "start", "pre", ("Name", "In")), Edge("e1", "pre", "call", ("Out", "Name")), Edge("e2", "pre", "post", ("Out", "In")),
                 Edge("e3", "call", "post"), Edge("o", "post", "out", ("Out", "Result"))]),
            CalleeOf(A, Callee())));

        table["call: a callee that reads its parameter by expression"] = Run(() => World(
            Root(Call("call", A)),
            CalleeOf(A, Graph([StartNode(), Lib("c", CountBlock.Id, ("In", "expr:${parameter.Name}")), Output()], [Edge("e0", "start", "c"), Edge("o", "c", "out", ("Out", "Result"))]), signature: SigRequired)));

        return table;
    }

    private static CoreWorld ChainOf(int length)
    {
        var ids = Enumerable.Range(1, length).Select(index => Guid.Parse($"dddddddd-0000-0000-0000-{index:D12}")).ToList();
        var workflows = new List<MachineCompiledWorkflow> { CalleeOf(ids[^1], Callee()) };
        for (var index = length - 2; index >= 0; index--)
        {
            var policy = index == 9 ? Policy(NodeErrorPolicy.EmitError) : null;
            workflows.Insert(0, CalleeOf(ids[index], Graph(
                [StartNode(), Call("c", ids[index + 1], policy), Output()],
                [Edge("e0", "start", "c", ("Name", "Name")), Edge("o", "c", "out", ("Result", "Result"))]), [workflows[0]]));
        }

        return World(Root(Call("call", ids[0])), [.. workflows]);
    }

    private static CoreWorld Failing(NodeErrorConfig? policy)
    {
        var world = World(Root(Call("call", A, policy)), CalleeOf(A, Callee()));
        Throwing(world, "c", _ => new InvalidOperationException("boom"));
        return world;
    }
}
