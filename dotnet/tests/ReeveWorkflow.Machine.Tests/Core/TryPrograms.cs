using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;
using static ReeveWorkflow.Machine.Tests.Core.ContainerPrograms;

namespace ReeveWorkflow.Machine.Tests.Core;

internal static class TryPrograms
{
    private static readonly Dictionary<string, MachineCoreDrivenTests.Scenario> Table = Build();

    public static IEnumerable<string> Names => Table.Keys;

    public static void AddTo(Dictionary<string, MachineCoreDrivenTests.Scenario> table)
    {
        foreach (var (name, scenario) in Table)
            table[name] = scenario;
    }

    public static MachineCoreDrivenTests.Scenario Of(string name) => Table[name];

    internal static WorkflowDefinition Part(string leaf, bool outputs = true) =>
        Canvas([Lib(leaf, CountBlock.Id)], [Edge("e0", "bin", leaf), .. outputs ? [Edge("o", leaf, "bout", ("Out", "v"))] : Array.Empty<WorkflowConnectionDefinition>()]);

    internal static WorkflowDefinition Fields(string leaf = "k")
    {
        string[] names = ["Code", "Category", "Message", "ExceptionType", "FailedNodeId", "FailedBlockTypeId"];
        var nodes = names.Select((name, index) => Lib($"c{index + 1}", "Coalesce", ("Default", "none"))).ToList();
        nodes.Add(Lib(leaf, CountBlock.Id));
        var edges = names.Select((name, index) => Edge($"w{index + 1}", "bin", $"c{index + 1}", (name, "Value"))).ToList();
        edges.Add(Edge("e0", "c6", leaf));
        edges.Add(Edge("o", leaf, "bout", ("Out", "v")));
        return Canvas(nodes, [.. edges]);
    }

    internal static WorkflowDefinition Rethrowing(string node = "r") => Canvas([Lib(node, "Rethrow", ("Message", "passed up"))], Edge("e0", "bin", node));

    internal static WorkflowNodeDefinition Try(
        string id, WorkflowDefinition tryBody, WorkflowDefinition catchBody, WorkflowDefinition finallyBody, NodeErrorConfig? policy = null,
        params (string Key, object Value)[] config) =>
        Box(id, "TryCatch", config,
            new Dictionary<string, WorkflowDefinition>(StringComparer.Ordinal) { ["Try"] = tryBody, ["Catch"] = catchBody, ["Finally"] = finallyBody },
            policy, "v", PortValueType.String);

    internal static CoreWorld Root(WorkflowNodeDefinition tryCatch, Action<CoreWorld>? script = null, bool idempotent = true, CancellationToken cancellation = default) =>
        ContainerPrograms.Of([tryCatch, Output()],
            [Edge("e0", "start", tryCatch.Id), Edge("o1", tryCatch.Id, "out", ("v", "V"), ("CaughtError", "Caught"), ("ErrorMessage", "Msg"))],
            Out(("V", PortValueType.String), ("Caught", PortValueType.Boolean), ("Msg", PortValueType.String)), idempotent, script, cancellation: cancellation);

    public const string CallerCancelInTry = "try: a caller cancel and then a failure in Try with a leaf in Catch";

    private static CoreWorld CancelledInTry(NodeErrorConfig? policy)
    {
        var cancelling = new CancellationTokenSource();
        return Root(Try("tc", Part("t"), Part("k"), Part("f"), policy), world =>
        {
            world.State.Behaviours["t"] = _ =>
            {
                cancelling.Cancel();
                throw new InvalidOperationException("thrown after the cancel");
            };
        }, cancellation: cancelling.Token);
    }

    public const string StaleResult = "try: a retried TryCatch node does not merge the Catch result of its first attempt";

    public const string OwnTimeoutNested = "try: the TryCatch node's own timeout during a Try nested in its Try";

    public const string HandlerInRetriedRegion = "try: a Try inside a retried container is dropped with the attempt";

    private static WorkflowDefinition BadResult() =>
        Canvas([Lib("pj", "ParseJson", ("Json", "{\"a\":[1]}"))], Edge("e0", "bin", "pj"), ProjectionEdge("o", "pj", "bout", "Value", "v", "$.a[5]"));

    private static CoreWorld Simple(
        WorkflowDefinition tryBody, WorkflowDefinition catchBody, WorkflowDefinition finallyBody, NodeErrorConfig? policy = null,
        Action<CoreWorld>? script = null, bool idempotent = true, params (string Key, object Value)[] config) =>
        Root(Try("tc", tryBody, catchBody, finallyBody, policy, config), script, idempotent);

    public static CoreWorld CatchThatHangs() =>
        Simple(Part("t"), Part("k"), Part("f"), script: world =>
        {
            Fail("t")(world);
            world.State.Hang("k");
        }, config: [("timeoutSeconds", 5), ("retryEnabled", false)]);

    private static Action<CoreWorld> Fail(string node, string message = "boom") =>
        world => Throwing(world, node, _ => new InvalidOperationException(message));

    private static Dictionary<string, MachineCoreDrivenTests.Scenario> Build()
    {
        var table = new Dictionary<string, MachineCoreDrivenTests.Scenario>();

        table["try: Try completes, Catch is skipped and Finally runs"] = Run(() => Simple(Part("t"), Part("k"), Part("f")));
        table["try: a failing Try reaches Catch with the six fields of the error"] = Run(() => Simple(Part("t"), Fields(), Part("f"), script: Fail("t")));
        table["try: a failure through a ForLoop in Try reaches Catch as a wrapped failure"] = Run(() =>
            Simple(
                Canvas([Box("lp", "ForLoop", Config(("To", 3)), Body(CountingBody()), declared: "Squares", declaredType: PortValueType.Int)], Edge("e0", "bin", "lp"), Edge("o", "bin", "bout")),
                Fields(), Part("f"), script: world => Throwing(world, "c", call => call == 2 ? new InvalidOperationException("loop body failed") : null)));

        foreach (var policy in new[] { NodeErrorPolicy.ContinueWithDefault, NodeErrorPolicy.EmitError, NodeErrorPolicy.Skip })
        {
            var captured = policy;
            table[$"try: a Try leaf under {captured} never reaches Catch"] = Run(() =>
            {
                var body = Part("t");
                body.Nodes.First(node => node.Id == "t").ErrorPolicy = Policy(captured, captured == NodeErrorPolicy.ContinueWithDefault ? """{"Out":"fallback"}""" : null);
                return Simple(body, Part("k"), Part("f"), script: Fail("t"));
            });
        }

        table["try: a Try leaf that recovers on retry never reaches Catch"] = Run(() =>
            Simple(
                Canvas([Lib("t", CountBlock.Id, ("retryEnabled", true), ("retryCount", 2), ("retryBackoffSeconds", 0))], Edge("e0", "bin", "t"), Edge("o", "t", "bout", ("Out", "v"))),
                Part("k"), Part("f"),
                script: world => Throwing(world, "t", call => call == 1 ? new HttpRequestException("net") : null)));
        table["try: a Try leaf that exhausts its retries reaches Catch"] = Run(() =>
            Simple(
                Canvas([Lib("t", CountBlock.Id, ("retryEnabled", true), ("retryCount", 1), ("retryBackoffSeconds", 0))], Edge("e0", "bin", "t"), Edge("o", "t", "bout", ("Out", "v"))),
                Fields(), Part("f"),
                script: world => Throwing(world, "t", _ => new HttpRequestException("net"))));

        table["try: Catch fails, Finally still runs, the node fails with the aggregate"] = Run(() => Simple(Part("t"), Part("k"), Part("f"), script: world =>
        {
            Fail("t")(world);
            Fail("k", "catch boom")(world);
        }));
        table["try: Finally fails after Try completed"] = Run(() => Simple(Part("t"), Part("k"), Part("f"), script: Fail("f", "finally boom")));
        table["try: Try, Catch and Finally all fail"] = Run(() => Simple(Part("t"), Part("k"), Part("f"), script: world =>
        {
            Fail("t")(world);
            Fail("k", "catch boom")(world);
            Fail("f", "finally boom")(world);
        }));
        foreach (var policy in new[] { NodeErrorPolicy.FailWorkflow, NodeErrorPolicy.ContinueWithDefault, NodeErrorPolicy.EmitError, NodeErrorPolicy.Skip })
        {
            var captured = policy;
            table[$"try: an aggregate under {captured} on the TryCatch node"] = Run(() => Simple(
                Part("t"), Part("k"), Part("f"), Policy(captured, captured == NodeErrorPolicy.ContinueWithDefault ? """{"v":"fallback"}""" : null), script: Fail("f", "finally boom")));
        }

        table["try: Catch rethrows and Finally succeeds"] = Run(() => Simple(Part("t"), Rethrowing(), Part("f"), script: Fail("t")));
        table["try: Catch rethrows and Finally fails"] = Run(() => Simple(Part("t"), Rethrowing(), Part("f"), script: world =>
        {
            Fail("t")(world);
            Fail("f", "finally boom")(world);
        }));
        table["try: Finally rethrows after Try completed"] = Run(() => Simple(Part("t"), Part("k"), Rethrowing()));

        table["try: a container with a timeout inside Try fails under its policy and reaches Catch"] = Run(() =>
            Simple(
                Canvas([Box("lp", "ForLoop", Config(("To", 3), ("timeoutSeconds", 4)), Body(CountingBody()), declared: "Squares", declaredType: PortValueType.Int)], Edge("e0", "bin", "lp"), Edge("o", "bin", "bout")),
                Fields(), Part("f"), script: world => HangOn(world, "c", 2)));

        table["try: a Try inside a ForLoop fails on the second iteration and Finally runs once per iteration"] = Run(() =>
        {
            var inner = Try("tc", Part("t"), Part("k"), Part("f"));
            var body = Canvas([inner], Edge("e0", "bin", "tc"), Edge("o", "tc", "bout", ("v", "Squares")));
            return ForLoop(body, Config(("To", 3)), declared: "Squares", declaredType: PortValueType.String, listType: PortValueType.OfDeclaration("Collection<String?>"),
                script: world => Throwing(world, "t", call => call == 2 ? new InvalidOperationException("iteration 2") : null));
        });

        table["try: three Try nodes deep with the same ids in every part"] = Run(() =>
        {
            var innermost = Try("tc", Part("t"), Part("k"), Part("f"));
            var middle = Try("tc", Canvas([innermost], Edge("e0", "bin", "tc"), Edge("o", "tc", "bout", ("v", "v"))), Part("k"), Part("f"));
            var outer = Try("tc", Canvas([middle], Edge("e0", "bin", "tc"), Edge("o", "tc", "bout", ("v", "v"))), Part("k"), Part("f"));
            return Root(outer, script: world => Throwing(world, "t", _ => new InvalidOperationException("deep")));
        });

        table["try: a container in Catch and a failing container in Finally"] = Run(() =>
            Simple(
                Part("t"),
                Canvas([Box("lp", "ForLoop", Config(("To", 2)), Body(CountingBody()), declared: "Squares", declaredType: PortValueType.Int)], Edge("e0", "bin", "lp"), Edge("o", "bin", "bout")),
                Canvas([Box("lp", "ForLoop", Config(("To", 2)), Body(CountingBody()), declared: "Squares", declaredType: PortValueType.Int)], Edge("e0", "bin", "lp"), Edge("o", "bin", "bout")),
                script: world => Throwing(world, "t", _ => new InvalidOperationException("boom"))));

        table["try: the TryCatch node reads its policy once the aggregate is outside another Try"] = Run(() =>
        {
            var inner = Try("tc", Part("t"), Part("k"), Part("f"));
            var outer = Try("outer", Canvas([inner], Edge("e0", "bin", "tc"), Edge("o", "tc", "bout", ("v", "v"))), Fields("ok"), Part("of"));
            return Root(outer, script: world =>
            {
                Fail("t")(world);
                Fail("k", "catch boom")(world);
            });
        });

        table["try: a Rethrow from an inner Catch reaches the outer Catch"] = Run(() =>
        {
            var inner = Try("inner", Part("t"), Rethrowing(), Part("f1"));
            var outer = Try("outer", Canvas([inner], Edge("e0", "bin", "inner"), Edge("o", "inner", "bout", ("v", "v"))), Fields(), Part("f2"));
            return Root(outer, script: Fail("t"));
        });
        table["try: a Rethrow from an inner Finally reaches the outer Catch"] = Run(() =>
        {
            var inner = Try("inner", Part("t"), Part("k1"), Rethrowing());
            var outer = Try("outer", Canvas([inner], Edge("e0", "bin", "inner"), Edge("o", "inner", "bout", ("v", "v"))), Fields(), Part("f2"));
            return Root(outer);
        });
        table["try: a Rethrow raised in a Try body is caught by its own Catch"] = Run(() => Simple(Rethrowing(), Fields(), Part("f")));
        table["try: a Rethrow in a Try body inside a container reaches the Catch of the Try"] = Run(() =>
            Simple(
                Canvas([Box("lp", "ForLoop", Config(("To", 2)), Body(Canvas([Lib("r", "Rethrow", ("Message", "from the loop"))], Edge("e0", "bin", "r"))), declared: "Squares", declaredType: PortValueType.Int)], Edge("e0", "bin", "lp"), Edge("o", "bin", "bout")),
                Fields(), Part("f")));

        table["try: the TryCatch node's own timeout during Try runs an empty Catch and Finally"] = Run(() =>
            Simple(Part("t"), Canvas([], Edge("o", "bin", "bout", ("Message", "v"))), Canvas([]), script: world => world.State.Hang("t"), config: [("timeoutSeconds", 5)]));
        foreach (var field in new[] { "ExceptionType", "Code" })
        {
            var captured = field;
            table[$"try: the TryCatch node's own timeout during Try shows {captured} to an empty Catch"] = Run(() =>
                Simple(Part("t"), Canvas([], Edge("o", "bin", "bout", (captured, "v"))), Canvas([]), script: world => world.State.Hang("t"), config: [("timeoutSeconds", 5)]));
        }

        table["try: the TryCatch node's own timeout during Try with a leaf in Catch"] = Run(() =>
            Simple(Part("t"), Fields(), Part("f"), script: world => world.State.Hang("t"), config: [("timeoutSeconds", 5)]));

        table["try: Finally's result mapping fails after Try completed"] = Run(() => Simple(Part("t"), Part("k"), BadResult()));
        table["try: Finally's result mapping fails after Try and Catch failed"] = Run(() => Simple(Part("t"), Part("k"), BadResult(), script: world =>
        {
            Fail("t")(world);
            Fail("k", "catch boom")(world);
        }));

        table[StaleResult] = Run(() => Simple(
            Part("t"), Part("k"), Part("f", outputs: false), script: world =>
            {
                Throwing(world, "t", call => call == 1 ? new InvalidOperationException("first attempt") : null);
                HangOn(world, "f", 1);
            },
            config: [("timeoutSeconds", 5), ("retryEnabled", true), ("retryCount", 1), ("retryBackoffSeconds", 0)]));

        table[HandlerInRetriedRegion] = Run(() =>
        {
            var inner = Try("tc", Part("t"), Part("k"), Part("f"));
            var body = Canvas([inner], Edge("e0", "bin", "tc"), Edge("o", "tc", "bout", ("v", "Squares")));
            return ForLoop(body, Config(("To", 2), ("timeoutSeconds", 5), ("retryEnabled", true), ("retryCount", 1), ("retryBackoffSeconds", 0)),
                declared: "Squares", declaredType: PortValueType.String, listType: PortValueType.OfDeclaration("Collection<String?>"),
                script: world => HangOn(world, "t", 1));
        });

        table["try: a block's own cancellation in Try reaches Catch as a failure of the leaf"] = Run(() =>
            Simple(Part("t"), Fields(), Part("f"), script: world => Throwing(world, "t", _ => new TaskCanceledException("the block's own client timed out"))));

        table["try: the run deadline during Try with an empty Catch"] = new(
            () => Simple(Part("t"), Canvas([], Edge("o", "bin", "bout", ("Message", "v"))), Canvas([]), script: world => world.State.Hang("t")),
            world => world.Begin(timeoutSeconds: 5));
        table[CallerCancelInTry + " under FailWorkflow"] = Run(() => CancelledInTry(null));
        table[CallerCancelInTry + " under ContinueWithDefault"] = Run(() =>
            CancelledInTry(Policy(NodeErrorPolicy.ContinueWithDefault, """{"v":"fallback","CaughtError":false,"ErrorMessage":""}""")));
        table["try: the run deadline during Try with a leaf in Catch"] = new(
            () => Simple(Part("t"), Fields(), Part("f"), script: world => world.State.Hang("t")),
            world => world.Begin(timeoutSeconds: 5));

        table[OwnTimeoutNested] = Run(() =>
        {
            var inner = Try("inner", Part("t"), Canvas([]), Canvas([]));
            var outer = Try("outer", Canvas([inner], Edge("e0", "bin", "inner"), Edge("o", "inner", "bout", ("v", "v"))), Part("k"), Part("f"), null, ("timeoutSeconds", 5));
            return Root(outer, script: world => world.State.Hang("t"));
        });

        table["try: an unused retry count on the TryCatch node is noted once"] = Run(() => Simple(Part("t"), Part("k"), Part("f"), idempotent: true, config: [("retryCount", 2)]));

        table["try: a Finally whose block is not idempotent"] = Run(() => Simple(Part("t"), Part("k"), Part("f"), script: Fail("t"), idempotent: false));

        return table;
    }
}
