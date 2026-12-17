using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Tests.Support;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;
using static ReeveWorkflow.Machine.Tests.Support.MachineFixtures;

namespace ReeveWorkflow.Machine.Tests;

public class MachineLoweringTests
{
    [Fact]
    public void A_canvas_lowers_to_one_leaf_per_executable_node_in_walk_order_and_an_end()
    {
        var fixture = Compile(Chain());

        var program = fixture.Lower();

        program.Instructions.Should().HaveCount(4);
        program.Instructions.Take(3).Should().AllBeOfType<MachineLeaf>();
        program.Instructions.Take(3).Select(i => i.Node!.ToString()).Should().Equal("a", "b", "c");
        program.Instructions.Take(3).Cast<MachineLeaf>().Select(l => l.BlockTypeId).Should().AllBe(Step);
        program.Instructions[3].Should().BeOfType<MachineEnd>();
        program.Versions.Should().Equal(new MachineProgramVersion(fixture.WorkflowId, fixture.Verdict.WorkflowVersionId, fixture.Verdict.DefinitionDigest));
        program.DependencyHash.Should().Be(fixture.Verdict.DependencyHash);
    }

    [Fact]
    public void The_input_and_output_nodes_are_not_instructions_and_the_end_carries_the_output_nodes_as_compiled()
    {
        var fixture = Compile(Chain());

        var program = fixture.Lower();

        program.Instructions.OfType<MachineLeaf>().Select(l => l.BlockTypeId)
            .Should().NotContain([WorkflowGraphHelpers.WorkflowInputBlockTypeId, WorkflowGraphHelpers.WorkflowOutputBlockTypeId]);
        var outputNode = fixture.Program.Canvases[0].Nodes.Single(n => n.NodeId == "out");
        program.End().OutputNodes.Should().ContainSingle().Which.Should().BeSameAs(outputNode);
    }

    [Fact]
    public void A_leaf_carries_the_node_as_compiled_with_its_bindings_unresolved()
    {
        var fixture = Compile(Chain());
        var compiled = fixture.Program.Canvases[0].Nodes.Single(n => n.NodeId == "c");

        var leaf = fixture.Lower().Instructions.OfType<MachineLeaf>().Single(l => l.Node.NodeId == "c");

        leaf.Compiled.Should().BeSameAs(compiled);
        leaf.Compiled.Expressions["Other"].Text.Should().Be("expr:${previous.a.Out}");
        leaf.Compiled.Inputs["Third"].Should().Be("z");
        leaf.Compiled.Incoming.Should().ContainSingle().Which.SourceNodeId.Should().Be("b");
        leaf.Compiled.Incoming[0].Mappings.Select(m => (m.SourceOutput, m.TargetInput)).Should().BeEquivalentTo([("Out", "In"), ("Extra", "Third")]);
    }

    [Fact]
    public void Lowering_a_program_twice_gives_equal_programs()
    {
        var first = Compile(Chain()).Lower();
        var second = Compile(Chain()).Lower();

        second.Should().Be(first);
        second.Fingerprint.Should().Be(first.Fingerprint);
        Describe(second).Should().Equal(Describe(first));
    }

    private static IEnumerable<string> Describe(MachineProgram program) =>
        program.Instructions.Select((instruction, index) =>
            $"{instruction.GetType().Name} {instruction.Node} reads [{string.Join(',', Names(instruction.Reads))}] "
            + $"in [{string.Join(',', Names(program.Liveness[index].LiveIn))}] out [{string.Join(',', Names(program.Liveness[index].LiveOut))}]");

    [Fact]
    public void A_wire_reads_the_output_it_names_and_a_literal_mapping_reads_nothing()
    {
        var graph = Graph(
            [StartNode(), StepNode("a"), StepNode("b")],
            [Edge("e0", "start", "a"), Mixed("e1", "a", "b", [("In", "Extra")], [("Other", "lit")])]);

        var program = Compile(graph).Lower();

        program.ReadsOf("b").Should().Equal("a.Extra");
    }

    [Fact]
    public void An_expression_previous_read_and_a_wire_to_the_same_output_are_one_read()
    {
        var graph = Graph(
            [StartNode(), StepNode("a"), StepNode("b", ("Other", "expr:${previous.a.Out}"))],
            [Edge("e0", "start", "a"), Edge("e1", "a", "b", ("Out", "In"))]);

        var program = Compile(graph).Lower();

        program.ReadsOf("b").Should().Equal("a.Out");
    }

    [Fact]
    public void An_expression_in_a_literal_mapping_reads_its_previous_outputs()
    {
        var graph = Graph(
            [StartNode(), StepNode("a"), StepNode("b")],
            [Edge("e0", "start", "a"), LiteralEdge("e1", "a", "b", "Other", "expr:${previous.a.Extra}")]);

        var program = Compile(graph).Lower();

        program.ReadsOf("b").Should().Equal("a.Extra");
    }

    [Fact]
    public void A_raw_expression_input_a_block_evaluates_itself_reads_its_previous_outputs()
    {
        var graph = Graph(
            [StartNode(), Typed("f", "flagsrc"), Typed("g", "gate", ("Template", "expr:${previous.f.Flag}"))],
            [Edge("e0", "start", "f"), Edge("e1", "f", "g")]);

        var program = Compile(graph).Lower();

        program.ReadsOf("g").Should().Equal("f.Flag");
    }

    [Fact]
    public void A_projection_wire_from_the_error_output_reads_that_output()
    {
        var failing = StepNode("a");
        failing.ErrorPolicy = new NodeErrorConfig(NodeErrorPolicy.EmitError);
        var graph = Graph(
            [StartNode(), failing, StepNode("b")],
            [Edge("e0", "start", "a"), ProjectionEdge("e1", "a", "b", "_error", "In", "$.code")]);

        var program = Compile(graph).Lower();

        program.ReadsOf("b").Should().Equal("a._error");
        program.LiveOut("a").Should().Equal("a._error");
    }

    [Fact]
    public void Passthrough_forwards_the_nodes_own_inputs_and_reads_nothing_more()
    {
        var plain = Graph([StartNode(), StepNode("a"), StepNode("b")], [Edge("e0", "start", "a"), Edge("e1", "a", "b", ("Out", "In"))]);
        var forwarding = Graph(
            [StartNode(), StepNode("a"), Node("b", Step, passthrough: ["In"])],
            [Edge("e0", "start", "a"), Edge("e1", "a", "b", ("Out", "In"))]);

        Compile(forwarding).Lower().ReadsOf("b").Should().Equal(Compile(plain).Lower().ReadsOf("b")).And.Equal("a.Out");
    }

    [Fact]
    public void A_parameter_read_is_not_a_value_the_run_state_holds()
    {
        var graph = Graph(
            [StartNode(), StepNode("a", ("Other", "expr:${parameter.Name}")), StepNode("b"), Node("out", WorkflowGraphHelpers.WorkflowOutputBlockTypeId)],
            [Edge("e0", "start", "a", ("Name", "In")), Edge("e1", "a", "b"), Edge("e2", "start", "out", ("Name", "Result")), Edge("e3", "b", "out")]);

        var program = Compile(graph, signature: Signature(
            inputs: [("Name", PortValueType.String, true)], outputs: [("Result", PortValueType.String, false)])).Lower();

        program.Instructions.SelectMany(i => i.Reads).Should().BeEmpty();
        program.Liveness.SelectMany(l => l.LiveIn.Concat(l.LiveOut)).Should().BeEmpty();
    }

    [Fact]
    public void A_wire_from_a_node_no_earlier_instruction_writes_is_refused_by_name()
    {
        var fixture = Compile(Chain());
        var root = fixture.Program.Canvases[0];
        var ghost = root.Nodes.Single(n => n.NodeId == "b") with
        {
            Incoming = [new ReeveWorkflow.Core.Compilation.CompiledEdge("ghost", [new WorkflowMappingDefinition("Out", "In")])],
        };
        var tampered = new ReeveWorkflow.Core.Compilation.WorkflowProgram(
            [root with { Nodes = [.. root.Nodes.Select(n => n.NodeId == "b" ? ghost : n)] }]);

        var lower = () => MachineLowering.Lower(tampered, fixture.WorkflowId, fixture.Verdict);

        lower.Should().Throw<MachineLoweringException>()
            .Which.Should().Match<MachineLoweringException>(e => e.Code == MachineLoweringRules.ReadOfUnwrittenValue && e.NodeId == "b");
    }
}
