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

    private static CoreWorld CountingWorld(WorkflowDefinition root, CanvasSignature signature, bool idempotent, params MachineCompiledWorkflow[] callees)
    {
        var ledger = new RecordingLedger();
        return CoreWorld.Custom(root, signature, ledger, [new SourceBlock(), new CountBlock(ledger, idempotent)], callees: callees);
    }

    private static readonly CanvasSignature CountSig = Signature(inputs: [("Name", PortValueType.String, false)], outputs: [("Count", PortValueType.Int, false)]);

    private static WorkflowDefinition LoopCallee(string kind) => Graph(
        [StartNode(), Box("lp", kind, kind == "ForLoop" ? Config(("To", 3)) : [], Body(kind == "ForLoop" ? Canvas([Lib("k", CountBlock.Id)], Edge("e0", "bin", "k")) : Emit("k", ("Limit", 3))), null, null), Output()],
        [Edge("e0", "start", "lp"), Edge("o", "lp", "out", ("Iterations", "Count"))]);

    private static WorkflowDefinition CountingRoot(WorkflowNodeDefinition call) =>
        Graph([StartNode(), call, Output()], [Edge("e0", "start", call.Id, ("Name", "Name")), Edge("o", call.Id, "out", ("Count", "Count"))]);

    public static MachineScenario Of(string name)
    {
        var scenario = Table[name];
        return new MachineScenario(name, () =>
        {
            var world = scenario.World();
            return world.World.WithStart(scenario.Begin(world) with { UserId = world.Root.OwnerId });
        });
    }

    public static IEnumerable<string> Names => Table.Keys;

    internal static MachineCoreDrivenTests.Scenario ScenarioOf(string name) => Table[name];

    public const string PassthroughTheCalleeDoesNotReturn = "call: passthrough of an input the callee does not return";

    public const string DeadlineInsideABackoff = "call: a container of the caller times out while a call inside it waits out its backoff, inside a container with a later deadline";

    public const string ExecutionId = "call-execution-id";

    public const string ExecutionIdReason = "A callee leaf sees the run's execution id, not the id of a child run, so a block that counts by (execution id, node id) keeps one count across the calls of a callee, and across the root and a call of the root, where 1.x counts from one in every child run.";

    internal sealed record Intended(string Scope, IReadOnlyList<string> Machine, IReadOnlyList<string> OneX, string Name = ExecutionId);

    public static IReadOnlyList<Intended> IntendedOf(string name) => CallDifferences.Of(name);

    public static readonly TimeSpan FirstBackoffOfOneSecond = TimeSpan.FromMilliseconds(897);

    public static IReadOnlyList<TimeSpan> ClockMovesOf(string name) => name switch
    {
        "call: the call node times out and is retried" => [Seconds(4), Seconds(4) + FirstBackoffOfOneSecond],
        "call: the call node times out without a retry" => [Seconds(4)],
        "call: the default timeout of the call node is 30 seconds" => [Seconds(30)],
        "call: the call node times out while the run is inside a Try of the callee" => [Seconds(4)],
        "call: a ForLoop inside a callee when the call region times out inside the loop" => [Seconds(4), Seconds(4) + FirstBackoffOfOneSecond],
        "call: a container of the caller times out while the run is inside the callee" => [Seconds(4), Seconds(4) + FirstBackoffOfOneSecond],
        DeadlineInsideABackoff => [Seconds(4), Seconds(6)],
        _ => [],
    };

    private static TimeSpan Seconds(int seconds) => TimeSpan.FromSeconds(seconds);

    public const string TimerReason = "The program waits on a node or call timeout, which the machine runs on the fake clock and the real 1.x engine would wait out in real time.";

    public static readonly IReadOnlyDictionary<string, string> NotComparableReasons = new Dictionary<string, string>(StringComparer.Ordinal);

    public static IEnumerable<string> Comparable => Table.Keys.Where(name => !NotComparableReasons.ContainsKey(name));

    private static readonly Dictionary<string, MachineCoreDrivenTests.Scenario> Table = Build();

    private static Dictionary<string, MachineCoreDrivenTests.Scenario> Build()
    {
        var table = new Dictionary<string, MachineCoreDrivenTests.Scenario>();

        table["call: a callee of one leaf"] = Run(() => World(Root(Call("call", A)), CalleeOf(A, Callee())));
        table["call: a call whose argument is over the payload cap"] = Run(
            () => World(Root(Call("call", A)), CalleeOf(A, Callee())), world => world.Begin(new string('x', 9000)));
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
            HangFirst(world, "c");
            return world;
        });
        table["call: the call node times out without a retry"] = Run(() =>
        {
            var world = World(Root(Call("call", A, Policy(NodeErrorPolicy.EmitError), ("timeoutSeconds", 4))), CalleeOf(A, Callee()));
            HangFirst(world, "c");
            return world;
        });
        table["call: the default timeout of the call node is 30 seconds"] = Run(() =>
        {
            var callee = Graph(
                [StartNode(), Lib("c", CountBlock.Id, ("timeoutSeconds", 60)), Output()],
                [Edge("e0", "start", "c", ("Name", "In")), Edge("o", "c", "out", ("Out", "Result"))]);
            var world = World(Root(Call("call", A, Policy(NodeErrorPolicy.EmitError))), CalleeOf(A, callee));
            HangFirst(world, "c");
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
        table["call: a call that is both a cycle and past the depth fails with the cycle text"] = Run(() => ChainOf(10, backToFirst: true));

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
            HangFirst(world, "t2");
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

        table["call: a ForLoop inside a callee"] = Run(() => CountingWorld(CountingRoot(Call("call", A)), CountSig, true, CalleeOf(A, LoopCallee("ForLoop"), signature: CountSig)));
        table["call: a leaf of a loop inside a callee fails in its second iteration under ContinueWithDefault"] = Run(() =>
        {
            var leaf = Lib("k", CountBlock.Id);
            leaf.ErrorPolicy = Policy(NodeErrorPolicy.ContinueWithDefault, "{}");
            var callee = Graph(
                [StartNode(), Box("lp", "ForLoop", Config(("To", 3)), Body(Canvas([leaf], Edge("e0", "bin", "k"))), null, null), Output()],
                [Edge("e0", "start", "lp"), Edge("o", "lp", "out", ("Iterations", "Count"))]);
            var world = CountingWorld(CountingRoot(Call("call", A)), CountSig, true, CalleeOf(A, callee, signature: CountSig));
            Throwing(world, "k", number => number == 2 ? new InvalidOperationException("second") : null);
            return world;
        });
        table["call: a WhileLoop inside a callee"] = Run(() => CountingWorld(CountingRoot(Call("call", A)), CountSig, false, CalleeOf(A, LoopCallee("WhileLoop"), signature: CountSig)));
        table["call: a ForLoop inside a callee when the call region times out inside the loop"] = Run(() =>
        {
            var world = CountingWorld(CountingRoot(Call("call", A, null, ("timeoutSeconds", 4), ("retryCount", 1), ("retryEnabled", true), ("retryBackoffSeconds", 1))), CountSig, true,
                CalleeOf(A, LoopCallee("ForLoop"), signature: CountSig));
            HangFirst(world, "k");
            return world;
        });
        table["call: a container of the caller times out while the run is inside the callee"] = Run(() =>
        {
            var loop = Box("f", "ForLoop", Config(("To", 2), ("timeoutSeconds", 4), ("retryCount", 1), ("retryEnabled", true), ("retryBackoffSeconds", 1)), Body(Canvas([Call("k", A)], Edge("e0", "bin", "k"))), null, null);
            var world = CountingWorld(
                Graph([StartNode(), loop, Output()], [Edge("e0", "start", "f"), Edge("o1", "f", "out", ("Iterations", "Count"))]), Out(("Count", PortValueType.Int)), true, CalleeOf(A, Callee()));
            HangFirst(world, "c");
            return world;
        });
        table[DeadlineInsideABackoff] = Run(() =>
        {
            var retried = Call("k", A, null, ("timeoutSeconds", 4), ("retryCount", 1), ("retryEnabled", true), ("retryBackoffSeconds", 4));
            var inner = Box("f", "ForLoop", Config(("To", 1), ("timeoutSeconds", 6)), Body(Canvas([retried], Edge("e0", "bin", "k"))), null, null);
            var outer = Box("g", "ForLoop", Config(("To", 1), ("timeoutSeconds", 20)), Body(Canvas([inner], Edge("e0", "bin", "f"))), null, null);
            var world = CountingWorld(
                Graph([StartNode(), outer, Output()], [Edge("e0", "start", "g"), Edge("o1", "g", "out", ("Iterations", "Count"))]), Out(("Count", PortValueType.Int)), true, CalleeOf(A, Callee()));
            HangFirst(world, "c");
            return world;
        });
        table["call: the unused-retry warning repeats for each call of a callee"] = Run(() => CountingWorld(
            Graph([StartNode(), Call("one", A), Call("two", A), Output()],
                [Edge("e0", "start", "one", ("Name", "Name")), Edge("e1", "start", "two", ("Name", "Name")), Edge("e2", "one", "two"), Edge("o", "two", "out", ("Result", "Result"))]),
            Sig, false, CalleeOf(A, Graph([StartNode(), Lib("c", CountBlock.Id, ("retryCount", 2)), Output()], [Edge("e0", "start", "c", ("Name", "In")), Edge("o", "c", "out", ("Out", "Result"))]))));
        table["call: the unused-retry warning repeats for each iteration of a loop that calls a callee"] = Run(() =>
        {
            var loop = Box("f", "ForLoop", Config(("To", 3)), Body(Canvas([Call("k", A)], Edge("e0", "bin", "k"))), null, null);
            return CountingWorld(
                Graph([StartNode(), loop, Output()], [Edge("e0", "start", "f"), Edge("o1", "f", "out", ("Iterations", "Count"))]), Out(("Count", PortValueType.Int)), false,
                CalleeOf(A, Graph([StartNode(), Lib("c", CountBlock.Id, ("retryCount", 2)), Output()], [Edge("e0", "start", "c", ("Name", "In")), Edge("o", "c", "out", ("Out", "Result"))])));
        });
        table["call: an IterateOver collects the outputs of a call"] = Run(() =>
        {
            var ledger = new RecordingLedger();
            var it = Box("it", "IterateOver", [], Body(Canvas([Call("k", A)], Edge("e0", "bin", "k"), Edge("o", "k", "bout", ("Result", "Result")))), null, null);
            return CoreWorld.Custom(
                Graph([StartNode(), Lib("src", SourceBlock.Id), it, Output()],
                    [Edge("e0", "start", "src"), Edge("e1", "src", "it", ("Items", "Collection")), Edge("o1", "it", "out", ("Results", "R"))]),
                Out(("R", PortValueType.OfDeclaration("Collection<String>"))), ledger, [new SourceBlock(), new CountBlock(ledger)], callees: [CalleeOf(A, Callee())]);
        });
        table["call: passthrough on the call node"] = Run(() =>
        {
            var call = Call("call", A);
            call.Passthrough = ["Name"];
            var callee = CalleeOf(A, Callee(), signature: Signature(inputs: [("Name", PortValueType.String, false)], outputs: [("Result", PortValueType.String, false), ("Name", PortValueType.String, false)]));
            var ledger = new RecordingLedger();
            return CoreWorld.Custom(
                Graph([StartNode(), call, Output()], [Edge("e0", "start", "call", ("Name", "Name")), Edge("o", "call", "out", ("Name", "Result"))]),
                Sig, ledger, [new SourceBlock(), new CountBlock(ledger)], callees: [callee]);
        });
        table[PassthroughTheCalleeDoesNotReturn] = Run(() =>
        {
            var call = Call("call", A);
            call.Passthrough = ["Name"];
            var ledger = new RecordingLedger();
            return CoreWorld.Custom(
                Graph([StartNode(), call, Output()], [Edge("e0", "start", "call", ("Name", "Name")), Edge("o", "call", "out", ("Name", "Result"))]),
                Sig, ledger, [new SourceBlock(), new CountBlock(ledger)], callees: [CalleeOf(A, Callee())]);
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

    internal static void HangFirst(CoreWorld world, string node)
    {
        var started = 0;
        world.State.Behaviours[node] = async call =>
        {
            if (Interlocked.Increment(ref started) != 1)
                return CountBlock.Default(call, call.Inputs);
            return await world.State.HangUntilCancelledAsync(call.Token).ConfigureAwait(false);
        };
    }

    private static CoreWorld ChainOf(int length, bool backToFirst = false)
    {
        var ids = Enumerable.Range(1, length).Select(index => Guid.Parse($"dddddddd-0000-0000-0000-{index:D12}")).ToList();
        var last = backToFirst
            ? MachineCompiledWorkflow.CompileCalling(
                Graph([StartNode(), Call("c", ids[0], Policy(NodeErrorPolicy.EmitError)), Output()], [Edge("e0", "start", "c", ("Name", "Name")), Edge("o", "c", "out", ("Result", "Result"))]),
                Shapes(), Sig, [], null, null, ids[^1], VersionOf(ids[^1]), alsoCalls: [ids[0]])
            : CalleeOf(ids[^1], Callee());
        var workflows = new List<MachineCompiledWorkflow> { last };
        for (var index = length - 2; index >= 0; index--)
        {
            var policy = index == 9 && !backToFirst ? Policy(NodeErrorPolicy.EmitError) : null;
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
