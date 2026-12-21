using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;

namespace ReeveWorkflow.Core.Tests.Compilation;

public class WaitBoundRequiredTests
{
    private static IBlockShapeSource Blocks() => Catalogue(
        Shape(WorkflowGraphHelpers.WorkflowInputBlockTypeId),
        Shape("waits", inputs: [("Timeout", PortValueType.Int, false)], waitBoundFrom: "Timeout"),
        Shape("waits.required", inputs: [("Timeout", PortValueType.Int, true)], waitBoundFrom: "Timeout"),
        Shape("waits.nullable", inputs: [("Timeout", PortValueType.Of("Int?"), false)], waitBoundFrom: "Timeout"),
        Shape("sleeps", inputs: [("Timeout", PortValueType.Int, false)]),
        Shape("source", outputs: [("Seconds", PortValueType.Int)]),
        Shape("box", subCanvasNames: ["Body"]));

    private static IReadOnlyList<CompilationDiagnostic> Compile(WorkflowNodeDefinition node, params WorkflowConnectionDefinition[] edges) =>
        WorkflowCompiler.Compile(
            Graph([StartNode(), Node("src", "source"), node], [Edge("e0", "start", node.Id), Edge("e1", "start", "src"), .. edges]),
            Blocks(), CanvasSignature.Empty).Diagnostics;

    private static IReadOnlyList<CompilationDiagnostic> CompileMapped(object literal) =>
        WorkflowCompiler.Compile(
            Graph([StartNode(), Node("w", "waits")], [LiteralEdge("e0", "start", "w", "Timeout", literal)]),
            Blocks(), CanvasSignature.Empty).Diagnostics;

    private static IReadOnlyList<CompilationDiagnostic> CompileMapped(string block, object? literal) =>
        WorkflowCompiler.Compile(
            Graph([StartNode(), Node("w", block)], [LiteralEdge("e0", "start", "w", "Timeout", literal)]),
            Blocks(), CanvasSignature.Empty).Diagnostics;

    private static IReadOnlyList<CompilationDiagnostic> Compile(string block, object? config) => Compile(Node("w", block, config));

    [Fact]
    public void A_wait_whose_bound_is_fed_by_nothing_is_refused_naming_the_node_the_input_and_what_to_do()
    {
        var diagnostic = Compile("waits", null).Should().ContainSingle().Which;

        diagnostic.RuleId.Should().Be(CompilationRules.WaitBoundRequired);
        (diagnostic.NodeId, diagnostic.PortName).Should().Be(("w", "Timeout"));
        diagnostic.Message.Should().Contain("'waits'").And.Contain("'Timeout'").And.Contain("set a timeout on the node");
    }

    [Fact]
    public void A_wait_whose_bound_is_wired_is_not_refused()
    {
        Compile(Node("w", "waits"), Edge("e2", "src", "w", ("Seconds", "Timeout"))).Should().BeEmpty();
    }

    [Fact]
    public void A_wait_whose_bound_is_a_literal_mapping_above_zero_is_not_refused()
    {
        CompileMapped(30).Should().BeEmpty();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void A_literal_mapping_of_zero_or_less_into_the_bound_is_refused(int timeout)
    {
        var diagnostic = CompileMapped(timeout).Should().ContainSingle().Which;

        diagnostic.RuleId.Should().Be(CompilationRules.WaitBoundRequired);
        (diagnostic.NodeId, diagnostic.PortName).Should().Be(("w", "Timeout"));
    }

    [Fact]
    public void A_value_that_is_no_literal_of_the_port_type_is_left_to_the_literal_rule_alone_whether_configured_or_mapped()
    {
        var configured = Compile("waits", new { Timeout = -0.5 });
        var mapped = CompileMapped(-0.5);

        configured.Select(d => d.RuleId).Should().Equal(CompilationRules.LiteralPortValueInvalid);
        mapped.Select(d => d.RuleId).Should().Equal(CompilationRules.LiteralPortValueInvalid);
    }

    [Fact]
    public void A_wait_with_a_configured_bound_above_zero_is_not_refused()
    {
        Compile("waits", new { Timeout = 30 }).Should().BeEmpty();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void A_configured_bound_of_zero_or_less_is_refused(int timeout)
    {
        var diagnostic = Compile("waits", new { Timeout = timeout }).Should().ContainSingle().Which;

        diagnostic.RuleId.Should().Be(CompilationRules.WaitBoundRequired);
        (diagnostic.NodeId, diagnostic.PortName).Should().Be(("w", "Timeout"));
        diagnostic.Message.Should().Contain("greater than zero");
    }

    [Fact]
    public void A_configured_bound_has_no_upper_limit()
    {
        Compile("waits", new { Timeout = 9_000_000_000_000L }).Should().NotContain(d => d.RuleId == CompilationRules.WaitBoundRequired);
    }

    [Fact]
    public void An_expression_in_the_bound_is_not_refused()
    {
        Compile("waits", new { Timeout = "expr: 30" }).Should().BeEmpty();
    }

    [Fact]
    public void A_bound_of_the_wrong_kind_is_left_to_the_literal_rule_alone()
    {
        var diagnostic = Compile("waits", new { Timeout = "soon" }).Should().ContainSingle().Which;

        diagnostic.RuleId.Should().Be(CompilationRules.LiteralPortValueInvalid);
    }

    [Fact]
    public void A_wait_inside_a_container_sub_canvas_is_refused_at_its_path()
    {
        var box = Node("box", "box");
        box.SubCanvases = new() { ["Body"] = Graph([Node("in", WorkflowGraphHelpers.WorkflowInputBlockTypeId), Node("w", "waits")], [Edge("b1", "in", "w")]) };

        var result = WorkflowCompiler.Compile(Graph([StartNode(), box], [Edge("e1", "start", "box")]), Blocks(), CanvasSignature.Empty);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.RuleId.Should().Be(CompilationRules.WaitBoundRequired);
        (diagnostic.NodeId, diagnostic.PortName).Should().Be(("w", "Timeout"));
        diagnostic.CanvasPath.Should().Equal([new CanvasPathSegment("box", "Body")]);
    }

    [Fact]
    public void A_bound_that_is_also_a_required_input_is_reported_once_as_a_missing_bound_only()
    {
        var diagnostics = Compile("waits.required", null);

        var diagnostic = diagnostics.Should().ContainSingle().Which;
        diagnostic.RuleId.Should().Be(CompilationRules.WaitBoundRequired);
    }

    [Fact]
    public void A_block_that_declares_no_bound_is_not_checked()
    {
        Compile("sleeps", null).Should().BeEmpty();
    }

    [Fact]
    public void A_null_literal_mapped_into_a_nullable_bound_is_refused_by_the_reader_before_any_bound_is_read()
    {
        CompileMapped("waits.nullable", null).Select(d => d.RuleId).Should().Equal(CompilationRules.DefinitionUnreadable);
    }

    [Fact]
    public void A_wire_that_names_an_output_its_source_lacks_is_the_wire_rules_to_report_and_adds_no_bound_finding()
    {
        var diagnostics = Compile(Node("w", "waits"), Edge("e2", "src", "w", ("Nope", "Timeout")));

        diagnostics.Should().NotContain(d => d.RuleId == CompilationRules.WaitBoundRequired);
        diagnostics.Should().Contain(d => d.RuleId == CompilationRules.WirePortUnknown);
    }
}
