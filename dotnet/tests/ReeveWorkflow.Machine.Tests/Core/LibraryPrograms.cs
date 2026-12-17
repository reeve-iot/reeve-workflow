using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Polly.Timeout;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using ReeveWorkflow.Machine.Tests.Leaf;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;
using static ReeveWorkflow.Machine.Tests.Support.MachineFixtures;

namespace ReeveWorkflow.Machine.Tests.Core;

internal static class LibraryPrograms
{
    private static readonly PortValueType Json = PortValueType.OfDeclaration("Json?");

    private static readonly IReadOnlyList<IWorkflowBlockFactory> Source = [new SourceBlock()];

    private static WorkflowNodeDefinition Output(string id = "out") => Node(id, WorkflowGraphHelpers.WorkflowOutputBlockTypeId);

    private static WorkflowNodeDefinition Library(string id, string block, params (string Key, object Value)[] config) =>
        Node(id, block, config.ToDictionary(entry => entry.Key, entry => (object?)entry.Value));

    private static CoreWorld Of(
        WorkflowNodeDefinition[] nodes, WorkflowConnectionDefinition[] edges, CanvasSignature signature,
        Action<WorkflowNodeDefinition>? tune = null, IReadOnlyList<IWorkflowBlockFactory>? extra = null, Func<IServiceProvider>? services = null,
        CompilationOptions? compilation = null, IReadOnlyList<ReeveWorkflow.Core.Expressions.WorkflowExpressionNamespace>? namespaces = null)
    {
        foreach (var node in nodes)
            tune?.Invoke(node);
        return CoreWorld.Custom(
            Graph([StartNode(), .. nodes], edges), signature, extraBlocks: extra ?? Source, services: services, compilation: compilation, namespaces: namespaces);
    }

    private static Action<WorkflowNodeDefinition> Policy(string id, NodeErrorPolicy policy, string? defaults = null) => node =>
    {
        if (node.Id == id)
            node.ErrorPolicy = new NodeErrorConfig(policy, defaults);
    };

    private static Action<WorkflowNodeDefinition> Defaulting(string id, params (string Key, object Value)[] config) => node =>
    {
        if (node.Id != id)
            return;
        node.ErrorPolicy = new NodeErrorConfig(NodeErrorPolicy.ContinueWithDefault, """{"Out":"fallback"}""");
        CoreWorld.Configure(node, [("retryCount", 1), ("retryBackoffSeconds", 0), .. config]);
    };

    private static ClosedPortType StringTerm(CoreWorld world, string node) =>
        world.Program.Instructions.OfType<MachineLeaf>().First(leaf => leaf.Node.NodeId == node).Compiled.OutputTypes["Result"];

    private static IReadOnlyDictionary<string, object?> Params(string name) => new Dictionary<string, object?> { ["Name"] = name };

    private static CanvasSignature Outputs(params (string Name, PortValueType Type)[] outputs) =>
        Signature(inputs: [("Name", PortValueType.String, false)], outputs: [.. outputs.Select(output => (output.Name, output.Type, false))]);

    public static void AddTo(Dictionary<string, MachineCoreDrivenTests.Scenario> table)
    {
        table["library: conversions, math, expression and coalesce chained"] = new(() => Of(
            [Node("src", SourceBlock.Id), Node("s2i", "StringToInt"), Node("i2s", "IntToString"), Node("s2n", "StringToNumber"),
             Node("n2s", "NumberToString"), Library("math", "Math", ("Op", "Add")),
             Library("expr", "Expression", ("Expression", "expr:${previous.math.Result} * 2")), Node("co", "Coalesce"), Node("co2", "Coalesce"),
             Node("b", "StringToBool"), Node("b2s", "BoolToString"), Output()],
            [Edge("e0", "start", "src"), Edge("e1", "src", "s2i", ("Text", "Value")), Edge("e2", "s2i", "i2s", ("Result", "Value")),
             Edge("e3", "i2s", "s2n", ("Result", "Value")), Edge("e4", "s2n", "n2s", ("Result", "Value")),
             Edge("e5", "s2n", "math", ("Result", "A")), Edge("e6", "src", "math", ("Num", "B")),
             Edge("e7", "expr", "co", ("Result", "Default")), Edge("e11", "math", "expr"),
             Mixed("e8", "src", "co2", [("Value", "Text")], [("Default", "dflt")]),
             Edge("e9", "src", "b", ("BoolText", "Value")), Edge("e10", "b", "b2s", ("Result", "Value")),
             Edge("o1", "n2s", "out", ("Result", "Text")), Edge("o2", "co", "out", ("Result", "Total")),
             Edge("o3", "co2", "out", ("Result", "Label")), Edge("o4", "b2s", "out", ("Result", "Flag"))],
            Outputs(("Text", PortValueType.String), ("Total", PortValueType.Number), ("Label", PortValueType.String), ("Flag", PortValueType.String))),
            world => world.Begin());

        table["library: Filter, JsonToText, TextToJson, ParseJson and a projection wire"] = new(() => Of(
            [Node("src", SourceBlock.Id), Library("flt", "Filter", ("Predicate", "expr:${item} > 2")), Node("j2t", "JsonToText"), Node("t2j", "TextToJson"),
             Node("pj", "ParseJson"), Output()],
            [Edge("e0", "start", "src"), Edge("e1", "src", "flt", ("Items", "Collection")), Edge("e2", "flt", "j2t", ("Filtered", "Value")),
             Edge("e3", "j2t", "t2j", ("Text", "Text")), Edge("e4", "src", "pj", ("Doc", "Json")),
             Edge("o1", "j2t", "out", ("Text", "Text")), ProjectionEdge("o2", "t2j", "out", "Value", "Last", "$[2]"),
             ProjectionEdge("o3", "pj", "out", "Value", "Second", "$.a[1]")],
            Outputs(("Text", PortValueType.String), ("Last", PortValueType.Int), ("Second", PortValueType.Int))),
            world => world.Begin());

        table["library: Rethrow outside a Try escapes the node's error policy"] = new(() => Of(
            [Node("src", SourceBlock.Id), Library("r", "Rethrow", ("Message", "stop here")), Output()],
            [Edge("e0", "start", "src"), Edge("e1", "src", "r"), Edge("o1", "src", "out", ("Text", "Result"))],
            Outputs(("Result", PortValueType.String)), Policy("r", NodeErrorPolicy.Skip)),
            world => world.Begin());

        table["library: a WaitForDuration the host does not list as a durable sleep"] = new(() => Of(
            [Node("src", SourceBlock.Id), Library("w", "WaitForDuration", ("DurationMs", 0)), Output()],
            [Edge("e0", "start", "src"), Edge("e1", "src", "w"), Edge("o1", "w", "out", ("Completed", "Done"))],
            Outputs(("Done", PortValueType.Boolean))),
            world => world.Begin());

        table["library: parameters, an optional parameter filled with null, now and an input wired to an output"] = new(() => CoreWorld.Custom(
            Graph(
                [StartNode(), Library("who", "Expression", ("Expression", "expr:${parameter.Name}")),
                 Library("nick", "Expression", ("Expression", "expr:${parameter.Nick}")), Library("at", "Expression", ("Expression", "expr:${now} > ${parameter.Since}")), Output()],
                [Edge("e0", "start", "who"), Edge("e1", "start", "nick"), Edge("e2", "start", "at"),
                 Edge("o1", "who", "out", ("Result", "Who")), Edge("o2", "nick", "out", ("Result", "Nickname")), Edge("o3", "at", "out", ("Result", "After")),
                 Edge("o4", "start", "out", ("Name", "Echo"), ("Nick", "NickEcho"))]),
            Signature(
                inputs: [("Name", PortValueType.String, true), ("Nick", PortValueType.OfDeclaration("String?"), false),
                 ("Since", PortValueType.OfDeclaration("DateTime"), true)],
                outputs:
                [("Who", PortValueType.String, false), ("Nickname", PortValueType.OfDeclaration("String?"), false), ("After", PortValueType.Boolean, false),
                 ("Echo", PortValueType.String, false), ("NickEcho", PortValueType.OfDeclaration("String?"), false)])),
            world => world.BeginWith(new Dictionary<string, object?> { ["Name"] = "Ada", ["Nick"] = null, ["Since"] = CoreWorld.Start.AddDays(-1) }));

        table["library: a trigger envelope read through a host namespace"] = new(() => Of(
            [Library("topic", "Expression", ("Expression", "expr:${ctx.topic}")), Library("exec", "Expression", ("Expression", "expr:${ctx.exec}")), Output()],
            [Edge("e0", "start", "topic"), Edge("e1", "topic", "exec"), Edge("o1", "topic", "out", ("Result", "Topic")), Edge("o2", "exec", "out", ("Result", "Exec"))],
            Outputs(("Topic", PortValueType.String), ("Exec", PortValueType.String)),
            compilation: new CompilationOptions { NamespaceRegistrations = LibraryNamespaces.Host() }, namespaces: LibraryNamespaces.Host()),
            world => world.BeginWith(
                Params("n"), Guid.Parse("55555555-5555-5555-5555-555555555555"),
                new TriggerEnvelope(CoreWorld.Start.AddMinutes(-5), new Dictionary<string, object?> { ["Topic"] = "door" })
                {
                    Terms = new Dictionary<string, ClosedPortType> { ["Topic"] = StringTerm(world, "topic") },
                }));

        table["library: secret inputs masked in the step"] = new(() => Of(
            [Library("a", ScriptBlock.Id, ("Key", new Dictionary<string, string> { ["k"] = "enc:AAA", ["p"] = "plain" })), Output()],
            [Edge("e0", "start", "a", ("Name", "In")), Edge("o1", "a", "out", ("Out", "Result"))],
            Outputs(("Result", PortValueType.String)),
            services: () => new ServiceCollection().AddSingleton<IWorkflowSecretCodec>(new RevealingCodec()).BuildServiceProvider()),
            world => world.Begin());

        table["library: literal mappings, an error-port wire, a projection into a block and a passthrough"] = new(() =>
        {
            var world = Of(
                [Node("src", SourceBlock.Id), Library("a", ScriptBlock.Id), Library("b", ScriptBlock.Id), Node("pj", "ParseJson"),
                 Library("math", "Math", ("Op", "Mul")), Node("flt", "Filter", new Dictionary<string, object?> { ["Predicate"] = "expr:${item} > 3" }, ["Tag"]),
                 Output()],
                [Edge("e0", "start", "src"), Mixed("e1", "start", "a", [("In", "Name")], [("Other", "lit")]),
                 ProjectionEdge("e2", "a", "b", "_error", "In", "$.message"), Edge("e3", "src", "pj", ("Doc", "Json")),
                 ProjectionEdge("e4", "pj", "math", "Value", "A", "$.a[0]"), Edge("e5", "src", "math", ("Whole", "B")),
                 Edge("e6", "src", "flt", ("Items", "Collection"), ("Text", "Tag")),
                 Edge("o1", "b", "out", ("Out", "B")), Edge("o2", "math", "out", ("Result", "Product")),
                 Edge("o3", "flt", "out", ("Filtered", "Kept"), ("Tag", "Tag"))],
                Outputs(("B", PortValueType.String), ("Product", PortValueType.Number), ("Kept", PortValueType.OfDeclaration("Collection<Int>")), ("Tag", PortValueType.String)),
                Policy("a", NodeErrorPolicy.EmitError));
            world.State.Throw("a", _ => new InvalidOperationException("a failed"));
            return world;
        }, world => world.Begin());

        table["library: several output nodes"] = new(() => Of(
            [Node("src", SourceBlock.Id), Output("out1"), Output("out2")],
            [Edge("e0", "start", "src"), Edge("o1", "src", "out1", ("Text", "One")), Edge("o2", "src", "out2", ("Whole", "Two")),
             Edge("o3", "start", "out1", ("Name", "Echo"))],
            Outputs(("One", PortValueType.String), ("Two", PortValueType.Int), ("Echo", PortValueType.String))),
            world => world.Begin());

        table["library: an output that cannot be built"] = new(() => Of(
            [Node("src", SourceBlock.Id), Node("pj", "ParseJson"), Output()],
            [Edge("e0", "start", "src"), Edge("e1", "src", "pj", ("Doc", "Json")), ProjectionEdge("o1", "pj", "out", "Value", "Missing", "$.a[5]")],
            Outputs(("Missing", PortValueType.Int))),
            world => world.Begin());

        table["library: an expression that cannot be evaluated"] = new(() => Of(
            [Node("src", SourceBlock.Id), Library("expr", "Expression", ("Expression", "expr:${previous.src.Whole} / (${previous.src.Whole} - 7)")), Output()],
            [Edge("e0", "start", "src"), Edge("e1", "src", "expr"), Edge("o1", "expr", "out", ("Result", "Result"))],
            Outputs(("Result", PortValueType.Number))),
            world => world.Begin());

        table["library: a value outside the enum a block field allows"] = new(() => Of(
            [Node("src", SourceBlock.Id), Library("math", "Math", ("Op", "expr:${previous.src.Text}")), Output()],
            [Edge("e0", "start", "src"), Edge("e1", "src", "math", ("Whole", "A"), ("Whole", "B")), Edge("o1", "math", "out", ("Result", "Result"))],
            Outputs(("Result", PortValueType.Number))),
            world => world.Begin());

        table["library: an external cancel"] = new(() =>
        {
            var cancelling = new CancellationTokenSource();
            var world = CoreWorld.Chain(["a", "b", "c"], cancellation: cancelling.Token);
            world.State.Behaviours["b"] = call =>
            {
                cancelling.Cancel();
                call.Token.ThrowIfCancellationRequested();
                return Task.FromResult<IReadOnlyDictionary<string, object?>>(RecordingBlock.Default(call));
            };
            return world;
        }, world => world.Begin());

        table["library: a cancel and then a normal return"] = new(() =>
        {
            var cancelling = new CancellationTokenSource();
            var world = CoreWorld.Chain(["a", "b", "c"], cancellation: cancelling.Token);
            world.State.Behaviours["b"] = call =>
            {
                cancelling.Cancel();
                return Task.FromResult<IReadOnlyDictionary<string, object?>>(RecordingBlock.Default(call));
            };
            return world;
        }, world => world.Begin());

        table["library: a plain cancellation in the block is retried under the node's policy"] = new(() =>
        {
            var world = CoreWorld.Chain(["a", "b", "c"], Defaulting("b"));
            world.State.Throw("b", _ => new OperationCanceledException("the block gave up"));
            return world;
        }, world => world.Begin());

        table["library: a cancelled helper read is retried under the node's policy"] = new(() =>
        {
            var clock = new FakeTimeProvider(CoreWorld.Start);
            return CoreWorld.Chain(
                ["a", "b"], Defaulting("a", ("Other", "expr:${helper.k}")),
                helpers: new MachineCoreReviewTests.Helpers(clock, TimeSpan.Zero, new OperationCanceledException("the read gave up")), clock: clock);
        }, world => world.Begin());

        table["library: a cancelled host lookup is retried under the node's policy"] = new(() =>
            CoreWorld.Chain(["a", "b"], node => { Defaulting("a")(node); Defaulting("b")(node); }, namespaces: LibraryNamespaces.Cancelling()), world => world.Begin());

        table["library: a block that throws a timeout rejection is retried"] = new(() =>
        {
            var world = CoreWorld.Chain(["a", "b", "c"], node =>
            {
                if (node.Id == "b")
                    CoreWorld.Configure(node, ("retryCount", 2), ("retryBackoffSeconds", 0));
            });
            world.State.Throw("b", call => call < 3 ? new TimeoutRejectedException("the block's own pipeline timed out") : null);
            return world;
        }, world => world.Begin());

        table["library: a node timeout of zero is applied as one second"] = new(() =>
        {
            var world = CoreWorld.Chain(["a", "b"], node =>
            {
                if (node.Id == "b")
                    CoreWorld.Configure(node, ("timeoutSeconds", 0), ("retryEnabled", false));
            });
            world.State.Hang("b");
            return world;
        }, world => world.Begin());

        table["library: a negative node timeout is applied as one second"] = new(() =>
        {
            var world = CoreWorld.Chain(["a", "b"], node =>
            {
                if (node.Id == "b")
                    CoreWorld.Configure(node, ("timeoutSeconds", -30), ("retryEnabled", false));
            });
            world.State.Hang("b");
            return world;
        }, world => world.Begin());

        table["library: a negative retry backoff is applied as none"] = new(() =>
        {
            var world = CoreWorld.Chain(["a", "b"], node =>
            {
                if (node.Id == "b")
                    CoreWorld.Configure(node, ("retryCount", 2), ("retryBackoffSeconds", -5));
            });
            world.State.Throw("b", call => call < 3 ? new HttpRequestException("net") : null);
            return world;
        }, world => world.Begin());

        table[HostBoomName] = new(() => Of(
            [Library("e", EmitBlock.Id), Output()],
            [Edge("e0", "start", "e"), Edge("o1", "e", "out", ("Out", "Result"))],
            Signature(inputs: [("Name", PortValueType.String, false)], outputs: [("Result", PortValueType.OfDeclaration("Boom"), false)]),
            extra: [new EmitBlock(PortValueType.OfDeclaration("Boom"), _ => new HostBoom())], compilation: HostBoomTypes()),
            world => world.Begin());

        foreach (var (name, type, make) in OutputShapes())
        {
            table[$"library: an output that is {name}"] = new(() => Of(
                [Library("e", EmitBlock.Id), Output()],
                [Edge("e0", "start", "e"), type == Json ? ProjectionEdge("o1", "e", "out", "Out", "Result", "$") : Edge("o1", "e", "out", ("Out", "Result"))],
                Signature(inputs: [("Name", PortValueType.String, false)], outputs: [("Result", type, false)]),
                extra: [new EmitBlock(type, make)]),
                world => world.Begin());
        }
    }

    public static readonly IReadOnlyDictionary<string, string> Outcomes = new Dictionary<string, string>
    {
        ["library: conversions, math, expression and coalesce chained"] = """completed:{"Flag":"true","Label":"42","Text":"42","Total":89}""",
        ["library: Filter, JsonToText, TextToJson, ParseJson and a projection wire"] = """completed:{"Last":4,"Second":2,"Text":"[3,5,4]"}""",
        ["library: Rethrow outside a Try escapes the node's error policy"] = "failed:block-failed|r|stop here",
        ["library: a WaitForDuration the host does not list as a durable sleep"] = """completed:{"Done":true}""",
        ["library: parameters, an optional parameter filled with null, now and an input wired to an output"] =
            """completed:{"After":true,"Echo":"Ada","NickEcho":null,"Nickname":null,"Who":"Ada"}""",
        ["library: a trigger envelope read through a host namespace"] = """completed:{"Exec":"33333333-3333-3333-3333-333333333333","Topic":"door"}""",
        ["library: secret inputs masked in the step"] = """completed:{"Result":"a(n)"}""",
        ["library: literal mappings, an error-port wire, a projection into a block and a passthrough"] =
            """completed:{"B":"b(a failed)","Kept":[5,4],"Product":7,"Tag":"42"}""",
        ["library: several output nodes"] = """completed:{"Echo":"n","One":"42","Two":7}""",
        ["library: an output that cannot be built"] = "failed:json-projection-failed|out|json-projection-failed (value-absent)",
        ["library: an expression that cannot be evaluated"] = "failed:expression-runtime-error|expr|'/' failed (division-by-zero)",
        ["library: a value outside the enum a block field allows"] = "failed:config_value_not_allowed|math|config_value_not_allowed: field 'Op' of node 'math'",
        ["library: an external cancel"] = "cancelled",
        ["library: a cancel and then a normal return"] = "cancelled",
        ["library: a plain cancellation in the block is retried under the node's policy"] = """completed:{"Result":"c(fallback)"}""",
        ["library: a cancelled helper read is retried under the node's policy"] = """completed:{"Result":"b(fallback)"}""",
        ["library: a cancelled host lookup is retried under the node's policy"] = """completed:{"Result":"fallback"}""",
        ["library: a block that throws a timeout rejection is retried"] = """completed:{"Result":"c(b(a(n)))"}""",
        ["library: a node timeout of zero is applied as one second"] = "failed:block-failed|b|The operation didn't complete within the allowed timeout of '00:00:01'.",
        ["library: a negative node timeout is applied as one second"] = "failed:block-failed|b|The operation didn't complete within the allowed timeout of '00:00:01'.",
        ["library: a negative retry backoff is applied as none"] = """completed:{"Result":"b(a(n))"}""",
        ["library: an output that is NaN"] = "failed:block-output-type-mismatch|e|block-output-type-mismatch: output 'Out' of node 'e': a non-finite number is not a value of 'Number'.",
        ["library: an output that is positive infinity"] = "failed:block-output-type-mismatch|e|block-output-type-mismatch: output 'Out' of node 'e': a non-finite number is not a value of 'Number'.",
        ["library: an output that is negative infinity"] = "failed:block-output-type-mismatch|e|block-output-type-mismatch: output 'Out' of node 'e': a non-finite number is not a value of 'Number'.",
        ["library: an output that is a cycle"] = "failed:block-output-type-mismatch|e|block-output-type-mismatch: output 'Out' of node 'e': a List`1 is not a value of 'Json?'.",
        ["library: an output that is an object that is not JSON"] = "failed:block-output-type-mismatch|e|block-output-type-mismatch: output 'Out' of node 'e': a Object is not a value of 'Json?'.",
        [CollectionNaNName] = "failed:output_not_canonical|e|Output 'Out' of node 'e' has no canonical JSON form: .NET number values",
        [MapInfinityName] = "failed:output_not_canonical|e|Output 'Out' of node 'e' has no canonical JSON form: .NET number values",
        ["library: an output the type's JSON writer cannot write"] = "failed:output_not_canonical|e|Output 'Out' of node 'e' has no canonical JSON form: boom.",
    };

    public const string CanonicalName = "a leaf output must have a canonical form";

    private const string CanonicalReason = "The machine writes every leaf output as canonical JSON and fails the node with output_not_canonical when it cannot (a value whose type's JSON writer throws, a non-finite number inside a Collection or a Map); 1.x keeps the value as it is, its output gate checks a non-finite number only on a plain Number port, and it fails only where it later writes the value.";

    private const string NonFiniteDetail = ".NET number values such as positive and negative infinity cannot be written as valid JSON. To make it work when using 'JsonSerializer', consider specifying 'JsonNumberHandling.AllowNamedFloatingPointLiterals' (see https://learn.microsoft.com/dotnet/api/system.text.json.serialization.jsonnumberhandling).";

    public const string CollectionNaNName = "library: an output that is a collection holding NaN";

    public const string MapInfinityName = "library: an output that is a map holding infinity";

    private static IReadOnlyList<MachineIntendedDifference> NotCanonical(string detail, string oneXOutcome, string oneXStep)
    {
        var message = $"Output 'Out' of node 'e' has no canonical JSON form: {detail} Make the block write a finite number, a value without cycles, or a value of the output's port type.";
        var errorJson = $$"""{"blockTypeId":"emit","caughtBy":null,"message":"{{message.Replace("'", "\\u0027", StringComparison.Ordinal)}}","nodeId":"e","policy":"FailWorkflow","type":"RunImageException"}""";
        return
        [
            new(CanonicalName, MachineDifferenceFacet.Outcome, CanonicalReason, [$"failed:output_not_canonical|e|{message} in 1 attempt(s)"], [oneXOutcome + " in 1 attempt(s)"]),
            new(CanonicalName, MachineDifferenceFacet.Steps, CanonicalReason, [$"attempt 1: e|emit|Failed|{message}|{errorJson}|-|-"], [oneXStep], "e"),
            new(CanonicalName, MachineDifferenceFacet.Log, CanonicalReason,
                [$"attempt 1: e|Error|Block 'Emit' failed with error (FailWorkflow policy): {message}"], [], "e"),
            new(CanonicalName, MachineDifferenceFacet.Message, CanonicalReason, [$"attempt 1: {message}"], ["attempt 1: <none>"]),
        ];
    }

    public static IReadOnlyList<MachineIntendedDifference> Intended(string name) => name switch
    {
        "library: a plain cancellation in the block is retried under the node's policy" =>
        [
            new(M4Programs.CancelName, MachineDifferenceFacet.Outcome, M4Programs.CancelReason,
                ["""completed:{"Result":"c(fallback)"} in 1 attempt(s)"""], ["cancelled in 1 attempt(s)"]),
            new(M4Programs.CancelName, MachineDifferenceFacet.Steps, M4Programs.CancelReason,
                ["""attempt 1: b|script|Succeeded||{"blockTypeId":"script","caughtBy":"errorPolicy","message":"the block gave up","nodeId":"b","policy":"ContinueWithDefault","type":"OperationCanceledException"}|{"In":"a(n)"}|{"Out":"fallback"}"""],
                [], "b"),
            new(M4Programs.CancelName, MachineDifferenceFacet.Steps, M4Programs.CancelReason,
                ["""attempt 1: c|script|Succeeded||-|{"In":"fallback"}|{"Extra":"x","Out":"c(fallback)"}"""],
                [], "c"),
            new(M4Programs.CancelName, MachineDifferenceFacet.Log, M4Programs.CancelReason,
                ["attempt 1: b|Warning|Retrying block 'Script' (attempt 1/1) due to: the block gave up", "attempt 1: b|Warning|Block 'Script' failed with error (ContinueWithDefault policy): the block gave up. Using default output."],
                [], "b"),
            new(M4Programs.CancelName, MachineDifferenceFacet.Message, M4Programs.CancelReason, ["attempt 1: <none>"], ["attempt 1: Workflow execution was cancelled."]),
        ],
        "library: a cancelled helper read is retried under the node's policy" =>
        [
            new(M4Programs.CancelName, MachineDifferenceFacet.Outcome, M4Programs.CancelReason,
                ["""completed:{"Result":"b(fallback)"} in 1 attempt(s)"""], ["cancelled in 1 attempt(s)"]),
            new(M4Programs.CancelName, MachineDifferenceFacet.Steps, M4Programs.CancelReason,
                ["""attempt 1: a|script|Succeeded||{"blockTypeId":"script","caughtBy":"errorPolicy","message":"Reading helper values for node \u0027a\u0027 failed: OperationCanceledException: the read gave up","nodeId":"a","policy":"ContinueWithDefault","type":"ExpressionEvaluationException"}|{"In":"n","Other":"expr:${helper.k}"}|{"Out":"fallback"}"""],
                [], "a"),
            new(M4Programs.CancelName, MachineDifferenceFacet.Steps, M4Programs.CancelReason,
                ["""attempt 1: b|script|Succeeded||-|{"In":"fallback"}|{"Extra":"x","Out":"b(fallback)"}"""],
                [], "b"),
            new(M4Programs.CancelName, MachineDifferenceFacet.Log, M4Programs.CancelReason,
                ["attempt 1: a|Warning|Retrying block 'Script' (attempt 1/1) due to: Reading helper values for node 'a' failed: OperationCanceledException: the read gave up", "attempt 1: a|Warning|Block 'Script' failed with error (ContinueWithDefault policy): Reading helper values for node 'a' failed: OperationCanceledException: the read gave up. Using default output."],
                [], "a"),
            new(M4Programs.CancelName, MachineDifferenceFacet.Message, M4Programs.CancelReason, ["attempt 1: <none>"], ["attempt 1: Workflow execution was cancelled."]),
        ],
        "library: a cancelled host lookup is retried under the node's policy" =>
        [
            new(M4Programs.CancelName, MachineDifferenceFacet.Outcome, M4Programs.CancelReason,
                ["""completed:{"Result":"fallback"} in 1 attempt(s)"""], ["cancelled in 1 attempt(s)"]),
            new(M4Programs.CancelName, MachineDifferenceFacet.Steps, M4Programs.CancelReason,
                ["""attempt 1: a|script|Succeeded||{"blockTypeId":"script","caughtBy":"errorPolicy","message":"the lookup gave up","nodeId":"a","policy":"ContinueWithDefault","type":"OperationCanceledException"}|-|{"Out":"fallback"}"""],
                [], "a"),
            new(M4Programs.CancelName, MachineDifferenceFacet.Steps, M4Programs.CancelReason,
                ["""attempt 1: b|script|Succeeded||{"blockTypeId":"script","caughtBy":"errorPolicy","message":"the lookup gave up","nodeId":"b","policy":"ContinueWithDefault","type":"OperationCanceledException"}|-|{"Out":"fallback"}"""],
                [], "b"),
            new(M4Programs.CancelName, MachineDifferenceFacet.Log, M4Programs.CancelReason,
                ["attempt 1: a|Warning|Retrying block 'Script' (attempt 1/1) due to: the lookup gave up", "attempt 1: a|Warning|Block 'Script' failed with error (ContinueWithDefault policy): the lookup gave up. Using default output."],
                [], "a"),
            new(M4Programs.CancelName, MachineDifferenceFacet.Log, M4Programs.CancelReason,
                ["attempt 1: b|Warning|Retrying block 'Script' (attempt 1/1) due to: the lookup gave up", "attempt 1: b|Warning|Block 'Script' failed with error (ContinueWithDefault policy): the lookup gave up. Using default output."],
                [], "b"),
            new(M4Programs.CancelName, MachineDifferenceFacet.Message, M4Programs.CancelReason, ["attempt 1: <none>"], ["attempt 1: Workflow execution was cancelled."]),
        ],
        HostBoomName => NotCanonical("boom.", """completed:{"Result":{"$":"HostBoom"}}""", """attempt 1: e|emit|Succeeded||-|-|{"Out":{}}"""),
        CollectionNaNName => NotCanonical(NonFiniteDetail, """completed:{"Result":["NaN"]}""", """attempt 1: e|emit|Succeeded||-|-|{"Out":"[unserializable]"}"""),
        MapInfinityName => NotCanonical(NonFiniteDetail, """completed:{"Result":{"k":"Infinity"}}""", """attempt 1: e|emit|Succeeded||-|-|{"Out":"[unserializable]"}"""),
        _ => [],
    };

    public static CoreWorld BoomWorld(NodeErrorPolicy policy, string? defaults = null) => Of(
        [Library("e", EmitBlock.Id), Output()],
        [Edge("e0", "start", "e"), Edge("o1", "start", "out", ("Name", "Result"))],
        Outputs(("Result", PortValueType.String)),
        Policy("e", policy, defaults), [new EmitBlock(PortValueType.OfDeclaration("Boom"), _ => new HostBoom())], compilation: HostBoomTypes());

    public const string HostBoomName = "library: an output the type's JSON writer cannot write";

    public static CompilationOptions HostBoomTypes() => new()
    {
        TypeRegistry = new WorkflowTypeRegistry(
        [
            new WorkflowTypeRecord("Boom", typeof(HostBoom))
            {
                JsonTypeInfo = System.Text.Json.Serialization.Metadata.JsonMetadataServices.CreateValueInfo<HostBoom>(
                    new System.Text.Json.JsonSerializerOptions { AllowDuplicateProperties = false, TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() }, new ThrowingConverter()),
                Claims = new HashSet<WorkflowCapability> { WorkflowCapability.JsonSerializable },
            },
        ]),
    };

    public static IEnumerable<(string Name, PortValueType Type, Func<WorkflowBlockContext, object?> Make)> OutputShapes()
    {
        yield return ("NaN", PortValueType.Number, _ => double.NaN);
        yield return ("positive infinity", PortValueType.Number, _ => double.PositiveInfinity);
        yield return ("negative infinity", PortValueType.Number, _ => double.NegativeInfinity);
        yield return ("a cycle", Json, _ =>
        {
            var cycle = new List<object?>();
            cycle.Add(cycle);
            return cycle;
        });
        yield return ("an object that is not JSON", Json, _ => new object());
        yield return ("a collection holding NaN", PortValueType.OfDeclaration("Collection<Number>"), _ => new List<double> { double.NaN });
        yield return ("a map holding infinity", PortValueType.OfDeclaration("Map<String,Number>"), _ => new Dictionary<string, double> { ["k"] = double.PositiveInfinity });
    }
}
