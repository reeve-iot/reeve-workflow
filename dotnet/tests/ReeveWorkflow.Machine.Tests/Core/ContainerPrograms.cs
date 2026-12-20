using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using ReeveWorkflow.Machine.Tests.Leaf;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;
using static ReeveWorkflow.Machine.Tests.Support.MachineFixtures;

namespace ReeveWorkflow.Machine.Tests.Core;

internal static class ContainerPrograms
{
    public const string CancelledBackoff = "container: the run deadline during a container retry backoff";

    public const string CancelsItself = "container: a body block that cancels itself under a retried container";

    public const string CancelledEscaping = "container: a caller cancel and then a body failure that a retry-enabled container does not retry and that escapes it";

    public const string FailureAfterCallerCancel = "failure-after-caller-cancel-records-no-step";

    public const string FailureAfterCallerCancelReason = "When the caller cancels while a leaf runs and the block then throws an error that is not a cancellation and that no policy on the way takes, so it would end or restart the run, both end the run cancelled with the same attempt count; 1.x first records a Failed step and an error log for the leaf and the containers the failure escapes, the machine records none of them.";

    public static IReadOnlyList<MachineIntendedDifference> CancelledEscapingDifferences() =>
    [
        new(FailureAfterCallerCancel, MachineDifferenceFacet.Steps, FailureAfterCallerCancelReason, [],
            ["""attempt 1: c|count|Failed|thrown after the cancel|{"blockTypeId":"count","caughtBy":null,"message":"thrown after the cancel","nodeId":"c","policy":"FailWorkflow","type":"InvalidOperationException"}|-|-"""], "c"),
        new(FailureAfterCallerCancel, MachineDifferenceFacet.Steps, FailureAfterCallerCancelReason, [],
            ["""attempt 1: f|ForLoop|Failed|thrown after the cancel|{"blockTypeId":"ForLoop","caughtBy":null,"message":"thrown after the cancel","nodeId":"f","policy":"FailWorkflow","type":"WorkflowNodeExecutionException"}|{"To":2}|-"""], "f"),
        new(FailureAfterCallerCancel, MachineDifferenceFacet.Log, FailureAfterCallerCancelReason, [],
            ["attempt 1: c|Error|Block 'Count' failed with error (FailWorkflow policy): thrown after the cancel"], "c"),
        new(FailureAfterCallerCancel, MachineDifferenceFacet.Log, FailureAfterCallerCancelReason, [],
            ["attempt 1: f|Error|Block 'For Loop' failed with error (FailWorkflow policy): thrown after the cancel"], "f"),
    ];

    public static IReadOnlyList<MachineIntendedDifference> CancelDifferences() =>
    [
        new(M4Programs.CancelName, MachineDifferenceFacet.Outcome, M4Programs.CancelReason,
            ["failed:block-failed|f|the block's own client timed out in 1 attempt(s)"], ["""completed:{"Count":3,"Squares":[3,4,5]} in 1 attempt(s)"""]),
        new(M4Programs.CancelName, MachineDifferenceFacet.Message, M4Programs.CancelReason, ["attempt 1: the block's own client timed out"], ["attempt 1: <none>"]),
        new(M4Programs.CancelName, MachineDifferenceFacet.Steps, M4Programs.CancelReason,
            [
                """attempt 1: c|count|Succeeded||-|-|{"Continue":true,"N":1,"Out":"c#1"}""",
                """attempt 1: c|count|Failed|the block's own client timed out|{"blockTypeId":"count","caughtBy":null,"message":"the block\u0027s own client timed out","nodeId":"c","policy":"FailWorkflow","type":"TaskCanceledException"}|-|-""",
            ],
            [
                """attempt 1: c|count|Succeeded||-|-|{"Continue":true,"N":1,"Out":"c#1"}""",
                """attempt 1: c|count|Succeeded||-|-|{"Continue":false,"N":3,"Out":"c#3"}""",
                """attempt 1: c|count|Succeeded||-|-|{"Continue":false,"N":4,"Out":"c#4"}""",
                """attempt 1: c|count|Succeeded||-|-|{"Continue":false,"N":5,"Out":"c#5"}""",
            ], "c"),
        new(M4Programs.CancelName, MachineDifferenceFacet.Steps, M4Programs.CancelReason,
            ["""attempt 1: f|ForLoop|Failed|the block's own client timed out|{"blockTypeId":"ForLoop","caughtBy":null,"message":"the block\u0027s own client timed out","nodeId":"f","policy":"FailWorkflow","type":"WorkflowNodeExecutionException"}|{"To":3}|-"""],
            ["""attempt 1: f|ForLoop|Succeeded||-|{"To":3}|{"Iterations":3,"Squares":[3,4,5]}"""], "f"),
        new(M4Programs.CancelName, MachineDifferenceFacet.Log, M4Programs.CancelReason,
            ["attempt 1: c|Error|Block 'Count' failed with error (FailWorkflow policy): the block's own client timed out"],
            [], "c"),
        new(M4Programs.CancelName, MachineDifferenceFacet.Log, M4Programs.CancelReason,
            ["attempt 1: f|Error|Block 'For Loop' failed with error (FailWorkflow policy): the block's own client timed out"],
            ["attempt 1: f|Warning|Retrying block 'For Loop' (attempt 1/1) due to: the block's own client timed out"], "f"),
    ];

    public const string CancelsItselfWithoutRetry = "container: a body block that cancels itself under a container without retry";

    public static IReadOnlyList<MachineIntendedDifference> CancelWithoutRetryDifferences() =>
    [
        new(M4Programs.CancelName, MachineDifferenceFacet.Outcome, M4Programs.CancelReason,
            ["failed:block-failed|f|the block's own client timed out in 1 attempt(s)"], ["cancelled in 1 attempt(s)"]),
        new(M4Programs.CancelName, MachineDifferenceFacet.Message, M4Programs.CancelReason,
            ["attempt 1: the block's own client timed out"], ["attempt 1: Workflow execution was cancelled."]),
        new(M4Programs.CancelName, MachineDifferenceFacet.Steps, M4Programs.CancelReason,
            [
                """attempt 1: c|count|Succeeded||-|-|{"Continue":true,"N":1,"Out":"c#1"}""",
                """attempt 1: c|count|Failed|the block's own client timed out|{"blockTypeId":"count","caughtBy":null,"message":"the block\u0027s own client timed out","nodeId":"c","policy":"FailWorkflow","type":"TaskCanceledException"}|-|-""",
            ],
            ["""attempt 1: c|count|Succeeded||-|-|{"Continue":true,"N":1,"Out":"c#1"}"""], "c"),
        new(M4Programs.CancelName, MachineDifferenceFacet.Steps, M4Programs.CancelReason,
            ["""attempt 1: f|ForLoop|Failed|the block's own client timed out|{"blockTypeId":"ForLoop","caughtBy":null,"message":"the block\u0027s own client timed out","nodeId":"f","policy":"FailWorkflow","type":"WorkflowNodeExecutionException"}|{"To":3}|-"""],
            [], "f"),
        new(M4Programs.CancelName, MachineDifferenceFacet.Log, M4Programs.CancelReason,
            ["attempt 1: c|Error|Block 'Count' failed with error (FailWorkflow policy): the block's own client timed out"], [], "c"),
        new(M4Programs.CancelName, MachineDifferenceFacet.Log, M4Programs.CancelReason,
            ["attempt 1: f|Error|Block 'For Loop' failed with error (FailWorkflow policy): the block's own client timed out"], [], "f"),
    ];

    public const string RegionDeadlineInRetryDelay = "container: the container timeout during a body leaf's retry delay";

    public static IReadOnlySet<string> NotComparable => NotComparableReasons.Keys.ToHashSet(StringComparer.Ordinal);

    private static readonly PortValueType IntList = PortValueType.OfDeclaration("Collection<Int?>");

    private static readonly PortValueType NumberList = PortValueType.OfDeclaration("Collection<Number?>");

    internal static WorkflowNodeDefinition Output(string id = "out") => Node(id, WorkflowGraphHelpers.WorkflowOutputBlockTypeId);

    internal static WorkflowDefinition Canvas(IEnumerable<WorkflowNodeDefinition> nodes, params WorkflowConnectionDefinition[] edges) =>
        Graph([Node("bin", WorkflowGraphHelpers.WorkflowInputBlockTypeId), .. nodes, Node("bout", WorkflowGraphHelpers.WorkflowOutputBlockTypeId)], edges);

    internal static WorkflowNodeDefinition Lib(string id, string block, params (string Key, object Value)[] config) =>
        Node(id, block, config.ToDictionary(entry => entry.Key, entry => (object?)entry.Value));

    internal static WorkflowNodeDefinition Box(
        string id, string block, (string Key, object Value)[] config, Dictionary<string, WorkflowDefinition> bodies,
        NodeErrorConfig? policy = null, string? declared = null, PortValueType? declaredType = null)
    {
        var node = Lib(id, block, config);
        node.SubCanvases = new Dictionary<string, WorkflowDefinition>(bodies, StringComparer.Ordinal);
        if (policy is not null)
            node.ErrorPolicy = policy;
        if (declared is not null)
            node.OutputPorts = [new() { Name = declared, DisplayName = declared, Type = declaredType!.Value.Name, Sources = bodies.Keys.ToDictionary(name => name, _ => declared, StringComparer.Ordinal) }];
        return node;
    }

    internal static Dictionary<string, WorkflowDefinition> Body(WorkflowDefinition body) => new(StringComparer.Ordinal) { ["Body"] = body };

    internal static CanvasSignature Out(params (string Name, PortValueType Type)[] outputs) =>
        Signature(inputs: [("Name", PortValueType.String, false)], outputs: [.. outputs.Select(output => (output.Name, output.Type, false))]);

    internal static WorkflowDefinition Quiet(string node = "c", params (string Key, object Value)[] config) =>
        Canvas([Lib(node, CountBlock.Id, config)], Edge("e0", "bin", node));

    internal static WorkflowDefinition Emit(string node = "c", params (string Key, object Value)[] config) =>
        Canvas([Lib(node, CountBlock.Id, config), ], Edge("o", node, "bout", ("Continue", "Continue")), Edge("e0", "bin", node));

    internal static CoreWorld Of(
        WorkflowNodeDefinition[] nodes, WorkflowConnectionDefinition[] edges, CanvasSignature signature, bool idempotent = true,
        Action<CoreWorld>? script = null, FakeTimeProvider? clock = null, CancellationToken cancellation = default)
    {
        var ledger = new RecordingLedger();
        var world = CoreWorld.Custom(
            Graph([StartNode(), .. nodes], edges), signature, ledger, [new SourceBlock(), new CountBlock(ledger, idempotent)], clock: clock, cancellation: cancellation);
        script?.Invoke(world);
        return world;
    }

    internal static MachineCoreDrivenTests.Scenario Run(Func<CoreWorld> world, Func<CoreWorld, MachineRunStart>? begin = null) =>
        new(world, begin ?? (built => built.Begin()));

    internal static void Throwing(CoreWorld world, string node, Func<int, Exception?> failure) =>
        world.State.Behaviours[node] = call => failure(call.Number) is { } thrown
            ? throw thrown
            : Task.FromResult(CountBlock.Default(call, call.Inputs));

    internal static void HangOn(CoreWorld world, string node, params int[] calls) =>
        world.State.Behaviours[node] = async call =>
        {
            if (!calls.Contains(call.Number))
                return CountBlock.Default(call, call.Inputs);
            var cancelled = new TaskCompletionSource();
            using var registration = call.Token.Register(() => cancelled.TrySetResult());
            await cancelled.Task.ConfigureAwait(false);
            throw new TaskCanceledException(null, null, call.Token);
        };

    internal static (string Key, object Value)[] Config(params (string Key, object Value)[] config) => config;

    internal static NodeErrorConfig Policy(NodeErrorPolicy policy, string? defaults = null) => new(policy, defaults);

    internal static CoreWorld ForLoop(
        WorkflowDefinition body, (string, object)[] config, NodeErrorConfig? policy = null, bool idempotent = true, Action<CoreWorld>? script = null,
        string? declared = "Squares", PortValueType? declaredType = null, PortValueType? listType = null, CancellationToken cancellation = default)
    {
        var loop = Box("f", "ForLoop", config, Body(body), policy, declared, declared is null ? null : declaredType ?? PortValueType.Int);
        var mappings = new List<(string, string)> { ("Iterations", "Count") };
        var outputs = new List<(string, PortValueType)> { ("Count", PortValueType.Int) };
        if (declared is not null)
        {
            mappings.Add((declared, declared));
            outputs.Add((declared, listType ?? IntList));
        }

        return Of([loop, Output()], [Edge("e0", "start", "f"), Edge("o1", "f", "out", [.. mappings])], Out([.. outputs]), idempotent, script, cancellation: cancellation);
    }

    internal static CoreWorld CancelledInTheBody((string, object)[] config, NodeErrorConfig? policy)
    {
        var cancelling = new CancellationTokenSource();
        return ForLoop(CountingBody(), config, policy, script: world =>
        {
            world.State.Behaviours["c"] = _ =>
            {
                cancelling.Cancel();
                throw new InvalidOperationException("thrown after the cancel");
            };
        }, cancellation: cancelling.Token);
    }

    internal static WorkflowDefinition CountingBody() =>
        Canvas([Lib("c", CountBlock.Id)], Edge("e0", "bin", "c"), Edge("o", "c", "bout", ("N", "Squares")));

    internal static Dictionary<string, WorkflowDefinition> Branches(WorkflowDefinition then, WorkflowDefinition other, bool presence = false) => new(StringComparer.Ordinal)
    {
        [presence ? "Present" : "Then"] = then,
        [presence ? "Absent" : "Else"] = other,
    };

    internal static WorkflowDefinition Leafy(string node, string block = CountBlock.Id) =>
        Canvas([Lib(node, block)], Edge("e0", "bin", node), Edge("o", node, "bout", ("Out", "v")));

    public static readonly IReadOnlyDictionary<string, string> NotComparableReasons = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [CancelledBackoff] = "The run deadline cancels a Polly retry delay of 1.x, a Task.Delay with a token whose cancellation completes on the thread pool, so the 1.x result is undefined under the harness.",
        [RegionDeadlineInRetryDelay] = "The container timeout cancels a Polly retry delay of the 1.x body leaf, which completes on the thread pool, so the 1.x result is undefined under the harness.",
    };

    public static MachineCoreDrivenTests.Scenario Big(int count = 10_000) => Run(() =>
    {
        var ledger = new RecordingLedger();
        var emit = new EmitBlock(
            PortValueType.OfDeclaration("Collection<Int>"),
            context => context.Types["Out"].CreateList(Enumerable.Range(0, count).Select(index => (object?)(long)index)), "emit");
        return CoreWorld.Custom(
            Graph(
                [StartNode(), Node("e", "emit"),
                 Box("it", "IterateOver", [], Body(Canvas([], Edge("o", "bin", "bout", ("Item", "Result")))), null),
                 Output()],
                [Edge("e0", "start", "e"), Edge("e1", "e", "it", ("Out", "Collection")), Edge("o1", "it", "out", ("Results", "R"))]),
            Out(("R", PortValueType.OfDeclaration("Collection<Int>"))), ledger, [emit]);
    });

    public static MachineCoreDrivenTests.Scenario BigRefused(int count) => Run(() =>
    {
        var ledger = new RecordingLedger();
        var emit = new EmitBlock(
            PortValueType.OfDeclaration("Collection<Int>"),
            context => context.Types["Out"].CreateList(Enumerable.Range(0, count).Select(index => (object?)(long)index)), "emit");
        return CoreWorld.Custom(
            Graph(
                [StartNode(), Node("e", "emit"),
                 Box("it", "IterateOver", Config(("MaxItems", 0)), Body(Canvas([], Edge("o", "bin", "bout", ("Item", "Result")))), Policy(NodeErrorPolicy.EmitError)),
                 Output()],
                [Edge("e0", "start", "e"), Edge("e1", "e", "it", ("Out", "Collection")), Edge("o1", "it", "out", ("Results", "R"))]),
            Out(("R", PortValueType.OfDeclaration("Collection<Int>"))), ledger, [emit]);
    });

    public static IEnumerable<string> Names => Table.Keys;

    public static MachineCoreDrivenTests.Scenario Of(string name) => Table[name];

    public static void AddTo(Dictionary<string, MachineCoreDrivenTests.Scenario> table)
    {
        foreach (var (name, scenario) in Table)
            table[name] = scenario;
    }

    private static readonly Dictionary<string, MachineCoreDrivenTests.Scenario> Table = Build();

    private static Dictionary<string, MachineCoreDrivenTests.Scenario> Build()
    {
        var table = new Dictionary<string, MachineCoreDrivenTests.Scenario>();

        foreach (var taken in new[] { true, false })
        {
            var then = taken;
            table[$"container: IfElse takes the {(then ? "Then" : "Else")} branch"] = Run(() => Of(
                [then ? Lib("src2", "src") : Lib("src2", "src"),
                 Box("ife", "IfElse", Config(("Condition", then)), Branches(Leafy("t"), Leafy("e")), declared: "v", declaredType: PortValueType.String),
                 Output()],
                [Edge("e0", "start", "src2"), Edge("e1", "src2", "ife"), Edge("o1", "ife", "out", ("v", "R"))], Out(("R", PortValueType.String))));
        }

        table["container: IfElse chosen by a wired condition with a passthrough"] = Run(() => Of(
            [Node("src2", "src"),
             Box("ife", "IfElse", [], Branches(
                 Leafy("t"),
                 Leafy("e")), declared: "v", declaredType: PortValueType.String),
             Output()],
            [Edge("e0", "start", "src2"), Edge("e1", "src2", "ife", ("Flag", "Condition")), Edge("o1", "ife", "out", ("v", "R"))], Out(("R", PortValueType.String))));

        table["container: IfPresent present"] = Run(() => Of(
            [Node("src2", "src"),
             Box("ifp", "IfPresent", [], Branches(
                 Canvas([Lib("t", CountBlock.Id)], Edge("w", "bin", "t", ("Value", "In")), Edge("o", "t", "bout", ("Out", "v"))),
                 Leafy("e"), presence: true), declared: "v", declaredType: PortValueType.String),
             Output()],
            [Edge("e0", "start", "src2"), Edge("e1", "src2", "ifp", ("Text", "Value")), Edge("o1", "ifp", "out", ("v", "R"))], Out(("R", PortValueType.String))));

        table["container: WhileLoop that stops on the third body"] = Run(() => Of(
            [Box("w", "WhileLoop", [], Body(Emit("c", ("Limit", 3)))), Output()],
            [Edge("e0", "start", "w"), Edge("o1", "w", "out", ("Iterations", "Count"))], Out(("Count", PortValueType.Int)), idempotent: false));

        table["container: WhileLoop over its limit under FailWorkflow"] = Run(() => Of(
            [Box("w", "WhileLoop", Config(("MaxIterations", 2)), Body(Emit("c", ("Limit", 100)))), Output()],
            [Edge("e0", "start", "w"), Edge("o1", "w", "out", ("Iterations", "Count"))], Out(("Count", PortValueType.Int))));

        table["container: WhileLoop over its limit under EmitError"] = Run(() => Of(
            [Box("w", "WhileLoop", Config(("MaxIterations", 2)), Body(Emit("c", ("Limit", 100))), Policy(NodeErrorPolicy.EmitError)), Output()],
            [Edge("e0", "start", "w"), Edge("o1", "w", "out", ("Iterations", "Count"))], Out(("Count", PortValueType.Int))));

        table["container: ForLoop collecting a declared output"] = Run(() => ForLoop(CountingBody(), Config(("To", 4))));
        table["container: ForLoop with no iteration"] = Run(() => ForLoop(CountingBody(), Config(("From", 5), ("To", 4))));
        table["container: ForLoop counting down"] = Run(() => ForLoop(CountingBody(), Config(("From", 3), ("To", 0), ("Step", -1))));
        table["container: ForLoop over its limit"] = Run(() => ForLoop(CountingBody(), Config(("To", 5), ("MaxIterations", 2)), Policy(NodeErrorPolicy.EmitError)));
        table["container: ForLoop without a declared output"] = Run(() => ForLoop(Quiet("c"), Config(("To", 3)), declared: null));
        table["container: ForLoop with a fractional step"] = Run(() => ForLoop(
            Canvas([Lib("x", "Coalesce", ("Default", 0.5))], Edge("e0", "bin", "x", ("Current", "Value")), Edge("o", "x", "bout", ("Result", "cur"))),
            Config(("To", 0.35), ("Step", 0.1)), declared: "cur", declaredType: PortValueType.Number, listType: NumberList));
        table["container: ForLoop reading a sibling of the body"] = Run(() =>
        {
            var body = Canvas(
                [Lib("e1", "Coalesce", ("Default", 5)), Lib("e2", "Expression", ("Expression", "expr:${previous.e1.Result} * 10"))],
                Edge("a", "bin", "e1", ("Index", "Value")), Edge("b", "e1", "e2"), Edge("o", "e2", "bout", ("Result", "Squares")));
            return ForLoop(body, Config(("To", 3)));
        });

        table["container: IterateOver with typed results"] = Run(() => Of(
            [Node("src2", "src"),
             Box("it", "IterateOver", [], Body(Canvas([Lib("x", "Coalesce", ("Default", 0)), Lib("c", CountBlock.Id)],
                 Edge("a", "bin", "x", ("Item", "Value")), Edge("b", "bin", "c"), Edge("o", "x", "bout", ("Result", "Result")))))
             , Output()],
            [Edge("e0", "start", "src2"), Edge("e1", "src2", "it", ("Items", "Collection")), Edge("o1", "it", "out", ("Results", "R"))],
            Out(("R", PortValueType.OfDeclaration("Collection<Int>")))));

        table["container: IterateOver of an empty collection"] = Run(() => Of(
            [Node("src2", "src"), Lib("flt", "Filter", ("Predicate", "expr:${item} > 100")),
             Box("it", "IterateOver", [], Body(Canvas([Lib("x", "Coalesce", ("Default", 0))],
                 Edge("a", "bin", "x", ("Item", "Value")), Edge("o", "x", "bout", ("Result", "Result")))))
             , Output()],
            [Edge("e0", "start", "src2"), Edge("e1", "src2", "flt", ("Items", "Collection")), Edge("e2", "flt", "it", ("Filtered", "Collection")),
             Edge("o1", "it", "out", ("Results", "R"))],
            Out(("R", PortValueType.OfDeclaration("Collection<Int>")))));

        table["container: IterateOver over its item limit"] = Run(() => Of(
            [Node("src2", "src"),
             Box("it", "IterateOver", Config(("MaxItems", 2)), Body(Canvas([Lib("c", CountBlock.Id)], Edge("b", "bin", "c"), Edge("o", "c", "bout", ("N", "Result")))), Policy(NodeErrorPolicy.EmitError)),
             Output()],
            [Edge("e0", "start", "src2"), Edge("e1", "src2", "it", ("Items", "Collection")), Edge("o1", "it", "out", ("Results", "R"))],
            Out(("R", PortValueType.OfDeclaration("Collection<Int>")))));

        table["container: IfElse in a ForLoop in an IterateOver, with the same ids in both branches"] = Run(() =>
        {
            var inner = Box("ife", "IfElse", [], Branches(Leafy("s"), Leafy("s")), declared: "v", declaredType: PortValueType.String);
            var idx = Lib("idx", "Coalesce", ("Default", 0));
            var cond = Lib("cond", "Expression", ("Expression", "expr:${previous.idx.Result} > 0"));
            var ifBody = Canvas([idx, cond, inner], Edge("a", "bin", "idx", ("Index", "Value")), Edge("a2", "idx", "cond"), Edge("b", "cond", "ife", ("Result", "Condition")), Edge("o", "ife", "bout", ("v", "Squares")));
            var loop = Box("f", "ForLoop", Config(("To", 2)), Body(ifBody), declared: "Squares", declaredType: PortValueType.String);
            return Of(
                [loop, Output()],
                [Edge("e0", "start", "f"), Edge("o1", "f", "out", ("Squares", "R"))],
                Out(("R", PortValueType.OfDeclaration("Collection<String?>"))));
        });

        table["container: a skipped body leaf does not leak into the next iteration"] = Run(() =>
        {
            var body = Canvas(
                [Lib("s", CountBlock.Id), Lib("t", CountBlock.Id)], Edge("a", "bin", "s"), Edge("b", "s", "t"), Edge("o", "t", "bout", ("N", "Squares")));
            body.Nodes.First(node => node.Id == "s").ErrorPolicy = Policy(NodeErrorPolicy.Skip);
            return ForLoop(body, Config(("To", 3)), script: world => Throwing(world, "s", call => call == 2 ? new InvalidOperationException("skip me") : null));
        });

        foreach (var (label, bodyPolicy, boxPolicy) in new[]
        {
            ("FailWorkflow in the body, FailWorkflow on the container", NodeErrorPolicy.FailWorkflow, NodeErrorPolicy.FailWorkflow),
            ("FailWorkflow in the body, EmitError on the container", NodeErrorPolicy.FailWorkflow, NodeErrorPolicy.EmitError),
            ("FailWorkflow in the body, Skip on the container", NodeErrorPolicy.FailWorkflow, NodeErrorPolicy.Skip),
            ("EmitError in the body", NodeErrorPolicy.EmitError, NodeErrorPolicy.FailWorkflow),
            ("ContinueWithDefault in the body", NodeErrorPolicy.ContinueWithDefault, NodeErrorPolicy.FailWorkflow),
        })
        {
            var (inBody, onBox) = (bodyPolicy, boxPolicy);
            table[$"container: {label}"] = Run(() =>
            {
                var body = CountingBody();
                body.Nodes.First(node => node.Id == "c").ErrorPolicy = inBody == NodeErrorPolicy.ContinueWithDefault
                    ? Policy(inBody, """{"N":99}""") : Policy(inBody);
                return ForLoop(body, Config(("To", 3)), Policy(onBox), script: world => Throwing(world, "c", call => call == 2 ? new InvalidOperationException("body failed") : null));
            });
        }

        table["container: ContinueWithDefault on the container after its body failed"] = Run(() =>
            ForLoop(CountingBody(), Config(("To", 3)), Policy(NodeErrorPolicy.ContinueWithDefault, """{"Iterations":7}"""),
                script: world => Throwing(world, "c", _ => new InvalidOperationException("body failed"))));

        table["container: a caller cancel and then a body failure the container's ContinueWithDefault takes"] = Run(() =>
            CancelledInTheBody(Config(("To", 2)), Policy(NodeErrorPolicy.ContinueWithDefault, """{"Iterations":7}""")));

        table[CancelledEscaping] = Run(() =>
            CancelledInTheBody(Config(("To", 2), ("retryEnabled", true), ("retryCount", 1), ("retryBackoffSeconds", 0)), null));

        table["container: a container input that cannot be evaluated"] = Run(() => Of(
            [Node("src2", "src"),
             Box("f", "ForLoop", Config(("To", "expr:${previous.src2.Whole} / (${previous.src2.Whole} - 7)")), Body(Quiet("c")), Policy(NodeErrorPolicy.EmitError)),
             Output()],
            [Edge("e0", "start", "src2"), Edge("e1", "src2", "f"), Edge("o1", "f", "out", ("Iterations", "Count"))], Out(("Count", PortValueType.Int))));

        table["container: a container skipped by an upstream Skip"] = Run(() => Of(
            [Lib("a", CountBlock.Id), Box("f", "ForLoop", Config(("To", 2)), Body(Quiet("c"))), Output()],
            [Edge("e0", "start", "a"), Edge("e1", "a", "f"), Edge("o1", "start", "out", ("Name", "Count"))], Out(("Count", PortValueType.String)),
            script: world => Throwing(world, "a", _ => new InvalidOperationException("a failed"))));

        table["container: a retried container restarts its body once per attempt"] = Run(() => ForLoop(
            CountingBody(), Config(("To", 3), ("timeoutSeconds", 5), ("retryEnabled", true), ("retryCount", 2), ("retryBackoffSeconds", 2)),
            script: world => HangOn(world, "c", 2)));
        table["container: a retried container that stays hung falls to its policy"] = Run(() => ForLoop(
            CountingBody(), Config(("To", 3), ("timeoutSeconds", 5), ("retryEnabled", true), ("retryCount", 1), ("retryBackoffSeconds", 1)), Policy(NodeErrorPolicy.EmitError),
            script: world => world.State.Hang("c")));

        foreach (var policy in new[] { NodeErrorPolicy.FailWorkflow, NodeErrorPolicy.Skip, NodeErrorPolicy.ContinueWithDefault, NodeErrorPolicy.EmitError })
        {
            var captured = policy;
            table[$"container: a timeout under {captured}"] = Run(() => ForLoop(
                CountingBody(), Config(("To", 3), ("timeoutSeconds", 4)), Policy(captured, captured == NodeErrorPolicy.ContinueWithDefault ? """{"Iterations":0}""" : null),
                script: world => HangOn(world, "c", 2)));
        }

        table["container: an inner timeout shorter than the outer"] = Run(() => Of(
            [Box("outer", "ForLoop", Config(("To", 2), ("timeoutSeconds", 20)),
                 Body(Canvas([Box("inner", "ForLoop", Config(("To", 2), ("timeoutSeconds", 3)), Body(Quiet("c")), Policy(NodeErrorPolicy.Skip))], Edge("e0", "bin", "inner"), Edge("o", "bin", "bout"))))
             , Output()],
            [Edge("e0", "start", "outer"), Edge("o1", "outer", "out", ("Iterations", "Count"))], Out(("Count", PortValueType.Int)),
            script: world => HangOn(world, "c", 2)));

        table["container: an outer timeout shorter than the inner"] = Run(() => Of(
            [Box("outer", "ForLoop", Config(("To", 2), ("timeoutSeconds", 3)),
                 Body(Canvas([Box("inner", "ForLoop", Config(("To", 2), ("timeoutSeconds", 20)), Body(Quiet("c")))], Edge("e0", "bin", "inner"), Edge("o", "bin", "bout"))), Policy(NodeErrorPolicy.EmitError))
             , Output()],
            [Edge("e0", "start", "outer"), Edge("o1", "outer", "out", ("Iterations", "Count"))], Out(("Count", PortValueType.Int)),
            script: world => HangOn(world, "c", 2)));

        table["container: two nested timeouts due at the same instant"] = Run(() => Of(
            [Box("outer", "ForLoop", Config(("To", 2), ("timeoutSeconds", 3)),
                 Body(Canvas([Box("inner", "ForLoop", Config(("To", 2), ("timeoutSeconds", 3)), Body(Quiet("c")), Policy(NodeErrorPolicy.Skip))], Edge("e0", "bin", "inner"), Edge("o", "bin", "bout"))), Policy(NodeErrorPolicy.EmitError))
             , Output()],
            [Edge("e0", "start", "outer"), Edge("o1", "outer", "out", ("Iterations", "Count"))], Out(("Count", PortValueType.Int)),
            script: world => HangOn(world, "c", 2)));

        table["container: the run deadline in the middle of an iteration"] = new(
            () => ForLoop(CountingBody(), Config(("To", 3)), script: world => HangOn(world, "c", 2)), world => world.Begin(timeoutSeconds: 6));

        table["container: a run attempted again over a failing loop"] = new(
            () => ForLoop(CountingBody(), Config(("To", 3)), script: world => Throwing(world, "c", call => call == 2 ? new InvalidOperationException("first attempt") : null)),
            world => world.Begin(retry: new WorkflowRetryPolicy { MaxAttempts = 2, InitialDelayMs = 1000 }));

        table[CancelledBackoff] = new(
            () => ForLoop(CountingBody(), Config(("To", 3), ("timeoutSeconds", 2), ("retryEnabled", true), ("retryCount", 1), ("retryBackoffSeconds", 20)), script: world => world.State.Hang("c")),
            world => world.Begin(timeoutSeconds: 10));

        table[RegionDeadlineInRetryDelay] = Run(() => ForLoop(
            Canvas([Lib("c", CountBlock.Id, ("retryEnabled", true), ("retryCount", 1), ("retryBackoffSeconds", 60))], Edge("e0", "bin", "c"), Edge("o", "c", "bout", ("N", "Squares"))),
            Config(("To", 3), ("timeoutSeconds", 5)), Policy(NodeErrorPolicy.EmitError),
            script: world => Throwing(world, "c", _ => new HttpRequestException("net"))));

        table["container: a body that returns after the container deadline"] = Run(() =>
        {
            TimeProvider? time = null;
            var world = ForLoop(CountingBody(), Config(("To", 3), ("timeoutSeconds", 5)), Policy(NodeErrorPolicy.EmitError));
            time = world.World.Time;
            world.State.Behaviours["c"] = async call =>
            {
                if (call.Number == 2)
                    await Task.Delay(TimeSpan.FromSeconds(6), time).ConfigureAwait(false);
                return CountBlock.Default(call, call.Inputs);
            };
            return world;
        });

        table["container: the deadline wins over the iteration limit at the loop top"] = Run(() =>
        {
            var world = ForLoop(CountingBody(), Config(("To", 5), ("MaxIterations", 2), ("timeoutSeconds", 5)), Policy(NodeErrorPolicy.EmitError));
            var time = world.World.Time;
            world.State.Behaviours["c"] = async call =>
            {
                if (call.Number == 2)
                    await Task.Delay(TimeSpan.FromSeconds(6), time).ConfigureAwait(false);
                return CountBlock.Default(call, call.Inputs);
            };
            return world;
        });

        table[CancelsItself] = Run(() => ForLoop(
            Canvas([Lib("c", CountBlock.Id, ("retryEnabled", false))], Edge("e0", "bin", "c"), Edge("o", "c", "bout", ("N", "Squares"))),
            Config(("To", 3), ("retryEnabled", true), ("retryCount", 1), ("retryBackoffSeconds", 0)),
            script: world => Throwing(world, "c", call => call == 2 ? new TaskCanceledException("the block's own client timed out") : null)));

        table[CancelsItselfWithoutRetry] = Run(() => ForLoop(
            Canvas([Lib("c", CountBlock.Id, ("retryEnabled", false))], Edge("e0", "bin", "c"), Edge("o", "c", "bout", ("N", "Squares"))),
            Config(("To", 3)),
            script: world => Throwing(world, "c", call => call == 2 ? new TaskCanceledException("the block's own client timed out") : null)));

        table["container: a body with two input nodes"] = Run(() =>
        {
            var body = Graph(
                [Node("bin", WorkflowGraphHelpers.WorkflowInputBlockTypeId), Node("bin2", WorkflowGraphHelpers.WorkflowInputBlockTypeId),
                 Lib("x", "Coalesce", ("Default", 0)), Lib("y", "Coalesce", ("Default", 0)), Node("bout", WorkflowGraphHelpers.WorkflowOutputBlockTypeId)],
                [Edge("a", "bin", "x", ("Index", "Value")), Edge("b", "bin2", "y", ("Index", "Value")), Edge("c", "x", "y"), Edge("o", "y", "bout", ("Result", "Squares"))]);
            return ForLoop(body, Config(("To", 3)));
        });

        table["container: a body with no input node that reads its parameter"] = Run(() =>
        {
            var body = Graph(
                [Lib("x", "Coalesce", ("Default", 0), ("Value", "expr:${parameter.Index}")), Node("bout", WorkflowGraphHelpers.WorkflowOutputBlockTypeId)],
                [Edge("o", "x", "bout", ("Result", "Squares"))]);
            return ForLoop(body, Config(("To", 3)));
        });

        table["container: a body leaf that returns after the container deadline is followed by another"] = Run(() =>
        {
            var world = ForLoop(
                Canvas([Lib("c", CountBlock.Id), Lib("d", CountBlock.Id)], Edge("e0", "bin", "c"), Edge("e1", "c", "d"), Edge("o", "d", "bout", ("N", "Squares"))),
                Config(("To", 3), ("timeoutSeconds", 5)), Policy(NodeErrorPolicy.EmitError));
            var time = world.World.Time;
            world.State.Behaviours["c"] = async call =>
            {
                if (call.Number == 2)
                    await Task.Delay(TimeSpan.FromSeconds(6), time).ConfigureAwait(false);
                return CountBlock.Default(call, call.Inputs);
            };
            return world;
        });

        table["container: a ForLoop with a zero step"] = Run(() => ForLoop(CountingBody(), Config(("To", 3), ("Step", 0)), Policy(NodeErrorPolicy.EmitError)));
        table["container: a ForLoop with no iteration allowed"] = Run(() => ForLoop(CountingBody(), Config(("To", 3), ("MaxIterations", 0)), Policy(NodeErrorPolicy.EmitError)));
        table["container: a WhileLoop with no iteration allowed"] = Run(() => Of(
            [Box("w", "WhileLoop", Config(("MaxIterations", 0)), Body(Emit("c")), Policy(NodeErrorPolicy.EmitError)), Output()],
            [Edge("e0", "start", "w"), Edge("o1", "w", "out", ("Iterations", "Count"))], Out(("Count", PortValueType.Int))));
        table["container: an IterateOver with no item allowed"] = Run(() => Of(
            [Node("src2", "src"),
             Box("it", "IterateOver", Config(("MaxItems", 0)), Body(Canvas([Lib("c", CountBlock.Id)], Edge("b", "bin", "c"), Edge("o", "c", "bout", ("N", "Result")))), Policy(NodeErrorPolicy.EmitError)),
             Output()],
            [Edge("e0", "start", "src2"), Edge("e1", "src2", "it", ("Items", "Collection")), Edge("o1", "it", "out", ("Results", "R"))],
            Out(("R", PortValueType.OfDeclaration("Collection<Int>")))));

        table["container: an unused retry count in a body is noted once per run"] = Run(() => ForLoop(
            Canvas([Lib("c", CountBlock.Id, ("retryCount", 2))], Edge("e0", "bin", "c"), Edge("o", "c", "bout", ("N", "Squares"))), Config(("To", 3)), idempotent: false));

        table["container: the same node id on two canvases notes each unused retry count with its own block"] = Run(() => Of(
            [Box("c", "ForLoop", Config(("To", 2), ("retryCount", 2)), Body(Canvas([Lib("c", CountBlock.Id, ("retryCount", 2))], Edge("e0", "bin", "c"))), null, null, null), Output()],
            [Edge("e0", "start", "c"), Edge("o1", "c", "out", ("Iterations", "Count"))], Out(("Count", PortValueType.Int)), idempotent: false));

        table["container: the same node id and block on two canvases notes each unused retry count with its own count"] = Run(() => Of(
            [Lib("c", CountBlock.Id, ("retryCount", 2)),
             Box("f", "ForLoop", Config(("To", 2)), Body(Canvas([Lib("c", CountBlock.Id, ("retryCount", 3))], Edge("e0", "bin", "c"))), null, null, null),
             Output()],
            [Edge("e0", "start", "c"), Edge("e1", "c", "f"), Edge("o1", "f", "out", ("Iterations", "Count"))], Out(("Count", PortValueType.Int)), idempotent: false));

        table["container: a body that is not idempotent"] = Run(() => ForLoop(CountingBody(), Config(("To", 3)), idempotent: false));

        table["container: a container whose id repeats an ancestor's fails its body call"] = Run(() => Of(
            [Box("twin", "ForLoop", Config(("To", 1)), Body(Canvas([Box("twin", "ForLoop", Config(("To", 1)), Body(Canvas([])), Policy(NodeErrorPolicy.EmitError))], Edge("e0", "bin", "twin"), Edge("o", "bin", "bout")))),
             Output()],
            [Edge("e0", "start", "twin"), Edge("o1", "twin", "out", ("Iterations", "Count"))], Out(("Count", PortValueType.Int))));

        table["container: a repeated id with no iteration never fails"] = Run(() => Of(
            [Box("twin", "ForLoop", Config(("To", 1)), Body(Canvas([Box("twin", "ForLoop", Config(("To", 0)), Body(Canvas([])))], Edge("e0", "bin", "twin"), Edge("o", "bin", "bout")))),
             Output()],
            [Edge("e0", "start", "twin"), Edge("o1", "twin", "out", ("Iterations", "Count"))], Out(("Count", PortValueType.Int))));

        table["container: eleven containers deep fail at the eleventh body call"] = Run(() => Of([Nest(11), Output()], [Edge("e0", "start", "d1"), Edge("o1", "d1", "out")], Out()));
        table["container: ten containers deep run to the end"] = Run(() => Of([Nest(10), Output()], [Edge("e0", "start", "d1"), Edge("o1", "d1", "out")], Out()));

        return table;
    }

    private static WorkflowNodeDefinition Nest(int depth)
    {
        var inner = Canvas([Lib("leaf", CountBlock.Id)], Edge("e0", "bin", "leaf"));
        for (var level = depth; level >= 1; level--)
        {
            var body = inner;
            inner = level == 1
                ? body
                : Canvas([Box($"d{level}", "IfElse", Config(("Condition", true)), Branches(body, Canvas([])))], Edge("e0", "bin", $"d{level}"));
        }

        return Box("d1", "IfElse", Config(("Condition", true)), Branches(inner, Canvas([])));
    }
}
