using System.Text.Json;
using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;

namespace ReeveWorkflow.Core.Tests.Compilation;

public class BindingPassTypesTests
{
    private static readonly CanvasPath Body = CanvasPath.Root.Child("x", "Body");

    private static IBlockShapeSource Shapes() => Catalogue(
        Shape(WorkflowGraphHelpers.WorkflowInputBlockTypeId),
        Shape(WorkflowGraphHelpers.WorkflowOutputBlockTypeId),
        Shape("src", outputs: [("S", PortValueType.String)]),
        Shape("flag", inputs: [("Flag", PortValueType.Boolean, false)], outputs: [("Out", PortValueType.Boolean)]),
        Shape("call", portsAreResolvedElsewhere: true, runsWorkflowFrom: "WorkflowId", inputs: [("WorkflowId", PortValueType.String, true)]),
        GenericShapes.Box);

    private static WorkflowConnectionDefinition Mapped(string id, string source, string target, string input, string output) => new()
    {
        Id = id,
        SourceNodeId = source,
        TargetNodeId = target,
        Mappings = JsonSerializer.SerializeToElement(new Dictionary<string, object> { [input] = new { type = "direct", sourceOutputName = output } }),
    };

    private static CompilationContext Container(string? resultFrom)
    {
        var body = Graph(
            [StartNode("bin"), Node("bs", "src"), Node("bout", WorkflowGraphHelpers.WorkflowOutputBlockTypeId)],
            resultFrom is null ? [Edge("b0", "bin", "bs")] : [Edge("b0", "bin", "bs"), Mapped("b1", "bs", "bout", "Result", resultFrom)]);
        var box = Node("x", "box", new Dictionary<string, object?> { ["Collection"] = new[] { 1, 2 } });
        box.SubCanvases = new() { ["Body"] = body };
        return WorkflowCompiler.Run(Graph([StartNode(), box], [Edge("e0", "start", "x")]), Shapes(), CanvasSignature.Empty);
    }

    [Fact]
    public void A_container_binds_its_body_bound_parameter_from_what_its_body_delivers()
    {
        var context = Container("S");

        var types = context.Types[new NodeKey(CanvasPath.Root, "x")];
        types.Bindings.Should().Equal(new Dictionary<string, PortTerm?> { ["T"] = PortTerm.Atom("Int"), ["R"] = PortTerm.Atom("String") });
        Terms(types.Outputs).Should().Equal(new Dictionary<string, string> { ["Results"] = "Collection<String>" });
        context.Signatures[Body].Inputs.Select(p => (p.Name, p.Type.Name)).Should().Equal(("Item", "Int"));
        context.Signatures[Body].Outputs.Select(p => (p.Name, p.Type.Name)).Should().Equal(("Result", "String"));
        Terms(context.BodyOutputs[Body]).Should().Equal(new Dictionary<string, string> { ["Result"] = "String" });
        context.Frames[Body].Deferred.Select(d => (d.NodeId, d.Port, d.Site.Kind, d.Site.Term?.ToString())).Should().Equal(("bout", "Result", SiteKind.Wire, "String"));
    }

    [Fact]
    public void A_body_output_fed_by_a_refused_wire_refuses_the_parameter_an_unfed_one_leaves_unbound()
    {
        var refused = Container("Nope");
        var unfed = Container(null);

        Terms(refused.Types[new NodeKey(CanvasPath.Root, "x")].Outputs).Should().Equal(new Dictionary<string, string> { ["Results"] = "refused" });
        refused.Frames[Body].Deferred.Select(d => (d.Port, d.Site.Kind, d.Site.Term)).Should().Equal(("Result", SiteKind.Wire, (PortTerm?)null));
        Terms(unfed.Types[new NodeKey(CanvasPath.Root, "x")].Outputs).Should().Equal(new Dictionary<string, string> { ["Results"] = "unbound" });
        unfed.Frames[Body].Deferred.Should().BeEmpty();
    }

    [Fact]
    public void A_canvas_its_owner_does_not_declare_is_typed_but_reports_no_binding_diagnostic()
    {
        var stray = Graph([StartNode("sin"), Node("ss", "src"), Node("sf", "flag")], [Edge("s0", "sin", "ss"), Mapped("s1", "ss", "sf", "Flag", "S")]);
        var box = Node("x", "box");
        box.SubCanvases = new() { ["Stray"] = stray };

        var context = WorkflowCompiler.Run(Graph([StartNode(), box], [Edge("e0", "start", "x")]), Shapes(), CanvasSignature.Empty);

        var path = CanvasPath.Root.Child("x", "Stray");
        Terms(context.Types[new NodeKey(path, "sf")].Inputs).Should().Equal(new Dictionary<string, string> { ["Flag"] = "Boolean" });
        context.Diagnostics.Should().NotContain(d => d.NodeId == "sf");
    }

    [Fact]
    public void A_node_whose_ports_are_unresolved_has_no_outputs_and_skips_its_wire_and_unfed_checks()
    {
        var graph = Graph(
            [StartNode(), Node("s", "src"), Node("c", "call")],
            [Edge("e0", "start", "s"), Mapped("e1", "s", "c", "Ghost", "S")]);

        var context = WorkflowCompiler.Run(graph, Shapes(), CanvasSignature.Empty, environment: FailedEnvironment(CanvasPath.Root, "c", "gone"));

        context.Types[new NodeKey(CanvasPath.Root, "c")].Outputs.Should().BeEmpty();
        context.Diagnostics.Select(d => (d.RuleId, d.NodeId, d.PortName)).Should().Equal((CompilationRules.NodePortsUnresolved, "c", (string?)null));
    }
}
