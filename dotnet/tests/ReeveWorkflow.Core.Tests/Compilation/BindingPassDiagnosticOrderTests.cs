using System.Text.Json;
using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;

namespace ReeveWorkflow.Core.Tests.Compilation;

public class BindingPassDiagnosticOrderTests
{
    private static readonly PortValueType Json = PortValueType.Of("Json");

    private static PortValueType Declared(string text) => PortValueType.OfDeclaration(text);

    private static IBlockShapeSource Shapes() => Catalogue(
        Shape(WorkflowGraphHelpers.WorkflowInputBlockTypeId),
        Shape(WorkflowGraphHelpers.WorkflowOutputBlockTypeId),
        Shape("src", outputs: [("N", PortValueType.Number), ("J", Json), ("S", PortValueType.String)]),
        Shape("sink",
            inputs:
            [
                ("Headers", PortValueType.MapOf(PortValueType.String), false),
                ("Flag", PortValueType.Boolean, false),
                ("Mode", PortValueType.String, false),
                ("Req", PortValueType.String, true),
                ("Expr", Declared("Expression<Int>"), false),
                ("Text", PortValueType.String, false),
                ("Count", PortValueType.Int, false),
            ],
            outputs: [("Out", PortValueType.Int)],
            configFields: [("Mode", ConfigFieldType.Enum, false), ("Limit", ConfigFieldType.Int, false)],
            enumValues: ["x", "y"],
            secretInput: "Headers",
            source: "plugin:sink"),
        Shape("pair",
            inputs: [("A", Declared("Collection<$T>"), false), ("B", Declared("$T"), false), ("C", Declared("$T"), false)],
            outputs: [("Out", Declared("$T"))],
            typeParameters: [new WorkflowTypeParameter("T")]),
        Shape("numeric",
            inputs: [("V", Declared("$T"), false)],
            typeParameters: [new WorkflowTypeParameter("T", ["Numeric"])]),
        Shape("generic", inputs: [("V", Declared("$T"), false)], typeParameters: [new WorkflowTypeParameter("T")]),
        Shape("relay"),
        Shape("counter", inputs: [("Count", PortValueType.Int, false)], configFields: [("Count", ConfigFieldType.Int, false)]),
        GenericShapes.Box);

    private static WorkflowConnectionDefinition Mapped(string id, string source, string target, Dictionary<string, object> mappings) => new()
    {
        Id = id,
        SourceNodeId = source,
        TargetNodeId = target,
        Mappings = JsonSerializer.SerializeToElement(mappings),
    };

    private static object Direct(string output) => new { type = "direct", sourceOutputName = output };

    private static object Projecting(string output, string path, string? type = null) => type is null
        ? new { type = "direct", sourceOutputName = output, projection = (object)new { path } }
        : new { type = "direct", sourceOutputName = output, projection = (object)new { path, type } };

    private static object Literal(object? value) => new { type = "literal", literalValue = value };

    private static IReadOnlyList<string> Reported(WorkflowDefinition graph, CompilationOptions? options = null)
    {
        var result = WorkflowCompiler.Compile(graph, Shapes(), CanvasSignature.Empty, options);
        result.Fault.Should().BeNull();
        return [.. result.Diagnostics.Select(d =>
            $"{d.RuleId} | {d.NodeId} | {d.PortName} | {string.Join("/", d.CanvasPath.Select(s => s.NodeId + ":" + s.BranchName))} | {d.BlockSource} | {d.Message}")];
    }

    [Fact]
    public void A_node_fed_wrongly_from_every_kind_of_site_reports_in_binding_order()
    {
        var sink = Node("k", "sink", new Dictionary<string, object?>
        {
            ["Headers"] = new Dictionary<string, string> { ["Authorization: Bearer x"] = "v" },
            ["Limit"] = "expr:\"s\"",
            ["Count"] = "expr:\"s\"",
        }, passthrough: ["Headers", "P", "Q", "P"]);
        sink.ErrorPolicy = new NodeErrorConfig(NodeErrorPolicy.ContinueWithDefault, """{"Gone":1,"Out":"seven"}""");
        var graph = Graph(
            [StartNode(), Node("s", "src"), sink],
            [
                Edge("e0", "start", "s"),
                Mapped("e1", "s", "k", new()
                {
                    ["Flag"] = Direct("N"),
                    ["Text"] = Direct("J"),
                    ["Expr"] = Direct("S"),
                    ["Ghost"] = Direct("N"),
                    ["Mode"] = Direct("Nope"),
                    ["Q"] = Projecting("J", "$.a"),
                }),
                Mapped("e2", "start", "k", new() { ["P"] = Literal(new List<object?>()) }),
            ]);

        Reported(graph).Should().Equal(
            "json-projection-invalid | k | Text |  | plugin:sink | Output 'J' of 'src' carries Json, so the wire into input 'Text' of 'sink' needs a projection.",
            "wire-port-unknown | s | Nope |  |  | Node 'src' has no output 'Nope'.",
            "port-type-unresolved | k | P |  | plugin:sink | Port 'P' of node 'sink' is fed a value that has no type (an array that is empty or whose elements have no common type), so the name it passes on has none.",
            "port-type-unresolved | k | Q |  | plugin:sink | Port 'Q' of node 'sink' is fed by a projection that states no type, so the name it passes on has none.",
            "secret-input-passthrough | k | Headers |  | plugin:sink | Input 'Headers' of node 'sink' holds secret values and cannot be forwarded by passthrough.",
            "secret-input-key-invalid | k | Headers |  | plugin:sink | Input 'Headers' of node 'sink' has key 'Authorization...' that is not a field name; a name is a token.",
            "port-type-mismatch | k | Flag |  | plugin:sink | Output 'N' of 'src' carries Number, which input 'Flag' of 'sink' cannot take (Boolean).",
            "port-type-mismatch | k | Expr |  | plugin:sink | Output 'S' of 'src' is wired into input 'Expr' of 'sink', which holds an expression (Expression<Int>) and takes no wire.",
            "expression-result-type-mismatch | k | Count |  | plugin:sink | Expression for input 'Count' of 'sink' yields String, which the input cannot take (Int).",
            "wire-port-unknown | k | Ghost |  | plugin:sink | Node 'sink' has no input 'Ghost'.",
            "wire-port-unknown | k | Gone |  | plugin:sink | Node 'sink' has no output 'Gone' for its default output to give",
            "literal-port-value-invalid | k | Out |  | plugin:sink | Default output 'Out' of 'sink' cannot be read as Int.",
            "expression-result-type-mismatch | k | Limit |  | plugin:sink | Expression for configuration field 'Limit' of 'sink' yields String, which the field cannot take (Int).",
            "required-input-unfed | k | Req |  | plugin:sink | Input 'Req' of node 'sink' is fed by neither a connection nor a configuration value.");
    }

    [Fact]
    public void Projections_refused_at_reading_and_at_grading_report_in_mapping_order()
    {
        var graph = Graph(
            [StartNode(), Node("s", "src"), Node("k", "sink"), Node("g", "generic")],
            [
                Edge("e0", "start", "s"),
                Mapped("e1", "s", "k", new()
                {
                    ["Flag"] = Projecting("N", "$"),
                    ["Text"] = Projecting("J", "$[", "String"),
                    ["Req"] = Projecting("J", "$.a", "String"),
                    ["Count"] = Projecting("J", "$.n", "String"),
                    ["Mode"] = Direct("J"),
                }),
                Mapped("e2", "start", "k", new() { ["Headers"] = new { type = "literal", literalValue = 1, projection = new { path = "$" } } }),
                Mapped("e3", "s", "g", new() { ["V"] = Projecting("J", "$.a", "Collection<") }),
            ]);

        Reported(graph).Should().Equal(
            "port-type-malformed | g | V |  |  | The projection type of input 'V' of node 'g' has a malformed type: 'Collection<' is not a port type name: a type name was expected at 11.",
            "json-projection-invalid | k | Flag |  | plugin:sink | Output 'N' of 'src' carries Number, not Json, so the wire into input 'Flag' of 'sink' takes no projection.",
            "json-projection-invalid | k | Text |  | plugin:sink | The projection on the wire from output 'J' of 'src' into input 'Text' of 'sink' has the path '$[', which is not an RFC 9535 query: Invalid JSONPath query at offset 2: expected a selector (the query ended).",
            "json-projection-invalid | k | Req |  | plugin:sink | The projection on the wire from output 'J' of 'src' into input 'Req' of 'sink' states the type 'String', but the input's term String names no type parameter, so the projection takes that term.",
            "json-projection-invalid | k | Count |  | plugin:sink | The projection on the wire from output 'J' of 'src' into input 'Count' of 'sink' states the type 'String', but the input's term Int names no type parameter, so the projection takes that term.",
            "json-projection-invalid | k | Mode |  | plugin:sink | Output 'J' of 'src' carries Json, so the wire into input 'Mode' of 'sink' needs a projection.",
            "json-projection-invalid | k | Headers |  | plugin:sink | The literal mapping into input 'Headers' of 'sink' holds a projection; only a wire from a Json port takes one.",
            "literal-port-value-invalid | k | Headers |  | plugin:sink | Literal for input 'Headers' of 'sink' cannot be read as Map<String,String>.");
    }

    [Fact]
    public void Type_parameter_refusals_report_after_the_wire_and_expression_sites_that_bind_them()
    {
        var numeric = Node("m", "numeric");
        numeric.TypeArguments = new Dictionary<string, string>(StringComparer.Ordinal) { ["T"] = "String" };
        var json = Node("j", "generic");
        json.TypeArguments = new Dictionary<string, string>(StringComparer.Ordinal) { ["T"] = "Collection<Json>" };
        var graph = Graph(
            [StartNode(), Node("s", "src"), Node("p", "pair", new Dictionary<string, object?> { ["C"] = "expr:${now}" }), Node("u", "pair"), numeric, json, Node("w", "pair")],
            [
                Edge("e0", "start", "s"),
                Mapped("e1", "s", "p", new() { ["B"] = Literal(1), ["A"] = Direct("S") }),
                Mapped("e2", "start", "u", new() { ["A"] = Literal(new List<object?>()), ["B"] = Literal(new Dictionary<string, object?>()) }),
                Mapped("e3", "s", "m", new() { ["V"] = Direct("N") }),
                Mapped("e4", "s", "j", new() { ["V"] = Direct("N") }),
                Mapped("e5", "p", "w", new() { ["B"] = Direct("Out"), ["C"] = Direct("Out") }),
            ]);

        Reported(graph).Should().Equal(
            "port-type-json-position | j | T |  |  | Type argument 'T' of node 'j' has the type 'Collection<Json>', which holds Json; no input, binding or type argument holds Json",
            "type-parameter-unbound | u | A |  |  | Input 'A' of 'pair (u)' needs the type parameter 'T', which nothing binds; a type argument binds it.",
            "literal-port-value-invalid | u | B |  |  | Literal for input 'B' of 'pair (u)' cannot be read as $T for any binding.",
            "type-parameter-conflict | p | T |  |  | Type parameter 'T' of node 'pair (p)' has no single binding: the terms Int, DateTime have no least upper bound.",
            "type-parameter-constraint | m | T |  |  | Type parameter 'T' of node 'numeric' is bound to String, which does not implement Numeric.");
    }

    [Fact]
    public void Sites_that_bind_no_parameter_and_projections_through_passthrough_report_per_input()
    {
        var graph = Graph(
            [StartNode(), Node("s", "src"), Node("u", "pair", new Dictionary<string, object?> { ["C"] = "expr:${now} + 1" }), Node("v", "pair"),
                Node("r", "relay", passthrough: ["Q", "R"])],
            [
                Edge("e0", "start", "s"),
                Mapped("e1", "s", "u", new() { ["A"] = Direct("S"), ["B"] = Projecting("J", "$.a") }),
                Mapped("e2", "s", "v", new() { ["B"] = Projecting("J", "$.a", "Int"), ["C"] = Projecting("J", "$.b", "String") }),
                Mapped("e3", "s", "r", new() { ["Q"] = Projecting("J", "$[*]", "Int"), ["R"] = Projecting("J", "$.r", "Collection<Int>") }),
            ]);

        Reported(graph).Should().Equal(
            "expression-type-mismatch | u |  |  |  | Expression on node 'pair (u)' at position 7: no overload of the operator '+' accepts (DateTime, Int); it accepts Int + Int -> Int; Number + Number -> Number; String + String -> String.",
            "port-type-mismatch | u | A |  |  | Output 'S' of 'src' carries String, which input 'A' of 'pair (u)' cannot take (Collection<$T>) for any binding.",
            "type-parameter-unbound | u | B |  |  | Input 'B' of 'pair (u)' needs the type parameter 'T', which nothing binds; a type argument binds it.",
            "type-parameter-conflict | v | T |  |  | Type parameter 'T' of node 'pair (v)' has no single binding: its exact bindings Int and String differ.",
            "json-projection-invalid | r | Q |  |  | The projection from output 'J' of 'src' into input 'Q' of 'relay' has the path '$[*]', which is not a singular query, and Int is not a collection.");
    }

    [Fact]
    public void Default_outputs_configuration_fields_and_sites_no_binding_fits_report_in_their_own_words()
    {
        var notObject = Node("d1", "sink", new Dictionary<string, object?> { ["Req"] = "r" });
        notObject.ErrorPolicy = new NodeErrorConfig(NodeErrorPolicy.ContinueWithDefault, "[1]");
        var notJson = Node("d2", "sink", new Dictionary<string, object?> { ["Req"] = "r" });
        notJson.ErrorPolicy = new NodeErrorConfig(NodeErrorPolicy.ContinueWithDefault, "{");
        var unbound = Node("d3", "pair");
        unbound.ErrorPolicy = new NodeErrorConfig(NodeErrorPolicy.ContinueWithDefault, """{"Out":1}""");
        var graph = Graph(
            [StartNode(), Node("s", "src"), notObject, notJson, unbound, Node("c", "counter", new Dictionary<string, object?> { ["Count"] = "seven" }),
                Node("u", "pair", new Dictionary<string, object?> { ["A"] = "expr:1" }), Node("v", "pair"), Node("j", "generic")],
            [
                Edge("e0", "start", "s"),
                Edge("e1", "s", "d1"),
                Edge("e2", "s", "d2"),
                Edge("e3", "s", "d3"),
                Edge("e4", "s", "c"),
                Edge("e5", "s", "u"),
                Mapped("e6", "s", "v", new() { ["A"] = Projecting("J", "$.a", "Int") }),
                Mapped("e7", "s", "j", new() { ["V"] = Projecting("J", "$.a", "Collection<Json>") }),
            ]);

        Reported(graph).Should().Equal(
            "port-type-json-position | j | V |  |  | The projection type of input 'V' of node 'j' has the type 'Collection<Json>', which holds Json; no input, binding or type argument holds Json",
            "literal-port-value-invalid | d1 |  |  | plugin:sink | The default output text of 'sink (d1)' cannot be read: it is not a JSON object.",
            "literal-port-value-invalid | d2 |  |  | plugin:sink | The default output text of 'sink (d2)' cannot be read: it is not JSON.",
            "type-parameter-unbound | d3 | Out |  |  | The default output 'Out' of node 'pair (d3)' has a type naming the type parameter 'T', which nothing binds.",
            "literal-port-value-invalid | c | Count |  |  | Configuration field 'Count' of 'counter' cannot be read as Int.",
            "expression-result-type-mismatch | u | A |  |  | Expression for input 'A' of 'pair (u)' yields Int, which the input cannot take (Collection<$T>) for any binding.",
            "port-type-mismatch | v | A |  |  | The projection from output 'J' of 'src' delivers Int, which input 'A' of 'pair (v)' cannot take (Collection<$T>) for any binding.");
    }

    [Fact]
    public void A_container_reports_its_body_before_its_deferred_sites_and_its_own_inputs()
    {
        var body = Graph(
            [StartNode("bin"), Node("bs", "src"), Node("bk", "sink"), Node("bout", WorkflowGraphHelpers.WorkflowOutputBlockTypeId)],
            [
                Edge("b0", "bin", "bs"),
                Mapped("b1", "bs", "bout", new() { ["Result"] = Direct("S") }),
                Mapped("b2", "bin", "bk", new() { ["Flag"] = Direct("Item") }),
            ]);
        var box = Node("x", "box", new Dictionary<string, object?> { ["Collection"] = 5 });
        box.TypeArguments = new Dictionary<string, string>(StringComparer.Ordinal) { ["R"] = "Int" };
        box.SubCanvases = new() { ["Body"] = body };
        var graph = Graph(
            [StartNode(), Node("s", "src"), box, Node("after", "sink")],
            [
                Edge("e0", "start", "s"),
                Mapped("e1", "s", "x", new() { ["Ghost"] = Direct("N") }),
                Mapped("e2", "x", "after", new() { ["Flag"] = Direct("Results") }),
            ]);

        Reported(graph).Should().Equal(
            "type-parameter-unbound | bk | Flag | x:Body | plugin:sink | Output 'Item' of 'Workflow Input' has a type naming the type parameter 'T', which nothing binds, so input 'Flag' of 'sink (bk)' cannot read it.",
            "required-input-unfed | bk | Req | x:Body | plugin:sink | Input 'Req' of node 'sink (bk)' is fed by neither a connection nor a configuration value.",
            "port-type-mismatch | bout | Result | x:Body |  | Output 'S' of 'src (bs)' carries String, which input 'Result' of 'Workflow Output' cannot take (Int).",
            "literal-port-value-invalid | x | Collection |  |  | Configuration value for input 'Collection' of 'box' cannot be read as Collection<$T> for any binding.",
            "wire-port-unknown | x | Ghost |  |  | Node 'box' has no input 'Ghost'.",
            "port-type-mismatch | after | Flag |  | plugin:sink | Output 'Results' of 'box' carries Collection<Int>, which input 'Flag' of 'sink (after)' cannot take (Boolean).",
            "required-input-unfed | after | Req |  | plugin:sink | Input 'Req' of node 'sink (after)' is fed by neither a connection nor a configuration value.");
    }

    [Fact]
    public void Expression_inputs_and_scope_variables_report_after_the_wires_into_the_node()
    {
        var filter = Node("f", "Filter", new Dictionary<string, object?> { ["Predicate"] = "expr:${item} + 1" });
        var graph = Graph(
            [StartNode(), Node("s", "src"), Node("k", "sink", new Dictionary<string, object?> { ["Expr"] = "expr:\"s\"" }), filter, Node("k2", "sink")],
            [
                Edge("e0", "start", "s"),
                Mapped("e1", "s", "k", new() { ["Flag"] = Direct("S"), ["Mode"] = Literal("z") }),
                Mapped("e2", "start", "k2", new() { ["Expr"] = Literal(3), ["Req"] = Literal("r") }),
                Mapped("e3", "s", "f", new() { ["Collection"] = Direct("S") }),
            ]);

        var result = WorkflowCompiler.Compile(graph, Catalogue([.. ShapesWith(GenericShapes.Filter)]), CanvasSignature.Empty);
        result.Fault.Should().BeNull();
        result.Diagnostics.Select(d => $"{d.RuleId} | {d.NodeId} | {d.PortName} | {d.Message}").Should().Equal(
            "literal-port-value-invalid | k2 | Expr | Literal for input 'Expr' of 'sink (k2)' must be an expr: text (Expression<Int>).",
            "port-type-mismatch | k | Flag | Output 'S' of 'src' carries String, which input 'Flag' of 'sink (k)' cannot take (Boolean).",
            "literal-port-value-invalid | k | Mode | Literal for input 'Mode' of 'sink (k)' must be a string equal to one of 'x', 'y'.",
            "expression-result-type-mismatch | k | Expr | Expression for input 'Expr' of 'sink (k)' yields String, which is not assignable to Int.",
            "required-input-unfed | k | Req | Input 'Req' of node 'sink (k)' is fed by neither a connection nor a configuration value.",
            "type-parameter-unbound | f |  | Expression on node 'Filter' references 'item': the type of scope variable 'item' of input 'Predicate' names the type parameter 'T', which nothing binds.",
            "port-type-mismatch | f | Collection | Output 'S' of 'src' carries String, which input 'Collection' of 'Filter' cannot take (Collection<$T>) for any binding.");
    }

    private static IEnumerable<BlockShape> ShapesWith(BlockShape extra)
    {
        string[] ids = [WorkflowGraphHelpers.WorkflowInputBlockTypeId, "src", "sink"];
        return [.. ids.Select(id => Shapes().Find(id)!), extra];
    }
}
