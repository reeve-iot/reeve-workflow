using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;
using static ReeveWorkflow.Machine.Tests.Support.MachineFixtures;

namespace ReeveWorkflow.Machine.Tests;

public class MachineLivenessTests
{
    private static MachineProgram Straight(params (string Node, string? Expression)[] nodes)
    {
        var steps = nodes.Select(n => n.Expression is null ? StepNode(n.Node) : StepNode(n.Node, ("Other", n.Expression))).ToList();
        var edges = new List<WorkflowConnectionDefinition> { Edge("e0", "start", nodes[0].Node) };
        for (var index = 1; index < nodes.Length; index++)
            edges.Add(Edge($"e{index}", nodes[index - 1].Node, nodes[index].Node, ("Out", "In")));
        return Compile(Graph([StartNode(), .. steps], edges)).Lower();
    }

    [Fact]
    public void A_value_leaves_the_live_set_after_its_last_reader()
    {
        var program = Straight(("a", null), ("b", null), ("c", null));

        program.LiveOut("a").Should().Equal("a.Out");
        program.LiveIn("b").Should().Equal("a.Out");
        program.LiveOut("b").Should().Equal("b.Out");
        program.LiveIn("c").Should().Equal("b.Out");
        program.LiveOut("c").Should().BeEmpty();
        program.Liveness[^1].LiveIn.Should().BeEmpty();
    }

    [Fact]
    public void A_value_nothing_reads_is_never_live()
    {
        var program = Straight(("a", null), ("b", null), ("c", null));

        program.Liveness.SelectMany(l => l.LiveIn.Concat(l.LiveOut)).Select(k => k.Output).Should().NotContain("Extra");
        program.Liveness[0].LiveIn.Should().BeEmpty();
    }

    [Fact]
    public void A_previous_read_keeps_its_value_live_until_the_reading_node_runs()
    {
        var program = Straight(("a", null), ("b", null), ("c", "expr:${previous.a.Out}"));

        program.LiveOut("a").Should().Equal("a.Out");
        program.LiveIn("b").Should().Equal("a.Out");
        program.LiveOut("b").Should().Equal("a.Out", "b.Out");
        program.LiveIn("c").Should().Equal("a.Out", "b.Out");
        program.LiveOut("c").Should().BeEmpty();
    }

    [Fact]
    public void A_value_only_a_workflow_output_edge_reads_stays_live_until_the_end()
    {
        var graph = Graph(
            [StartNode(), StepNode("a"), StepNode("b"), StepNode("c"), Node("out", WorkflowGraphHelpers.WorkflowOutputBlockTypeId)],
            [Edge("e0", "start", "a"), Edge("e1", "a", "b", ("Out", "In")), Edge("e2", "b", "c", ("Out", "In")),
             Edge("e3", "b", "out", ("Extra", "Result")), Edge("e4", "c", "out")]);

        var program = Compile(graph).Lower();

        program.LiveOut("b").Should().Equal("b.Extra", "b.Out");
        program.LiveIn("c").Should().Equal("b.Extra", "b.Out");
        program.LiveOut("c").Should().Equal("b.Extra");
        program.Liveness[^1].LiveIn.Should().Equal(new MachineValueKey(MachineNodePath.Of("b"), "Extra"));
        program.Liveness[^1].LiveOut.Should().BeEmpty();
        program.End().Reads.Should().Equal(new MachineValueKey(MachineNodePath.Of("b"), "Extra"));
    }

    [Fact]
    public void A_workflow_input_wire_into_the_end_is_not_a_live_value()
    {
        var graph = Graph(
            [StartNode(), StepNode("a"), Node("out", WorkflowGraphHelpers.WorkflowOutputBlockTypeId)],
            [Edge("e0", "start", "a"), Edge("e1", "a", "out"), Edge("e2", "start", "out", ("Name", "Result"))]);

        var program = Compile(graph, signature: Signature(
            inputs: [("Name", PortValueType.String, true)], outputs: [("Result", PortValueType.String, false)])).Lower();

        program.End().Reads.Should().BeEmpty();
        program.Liveness[^1].LiveIn.Should().BeEmpty();
    }

    private static MachineLeaf LeafOf(string node, params MachineValueKey[] reads)
    {
        var compiled = Compile(Chain()).Program.Canvases[0].Nodes.First(n => n.NodeId == "a");
        return new MachineLeaf(MachineNodePath.Of(node), compiled, reads, MachineCanvasContext.Root(null), []);
    }

    private static MachineValueKey Key(string node, string? output) => new(MachineNodePath.Of(node), output);

    [Fact]
    public void A_back_edge_keeps_a_value_live_for_every_iteration_that_reads_it()
    {
        MachineInstruction[] instructions =
        [
            LeafOf("x"),
            LeafOf("y", Key("x", "Out")),
            new MachineJumpIf(null, Key("y", "Done"), MachineJumpTest.IsTrue, 1),
            new MachineEnd([], [], new Dictionary<string, ClosedPortType?>()),
        ];

        var liveness = MachineLivenessAnalysis.Compute(instructions);

        Names(liveness[0].LiveOut).Should().Equal("x.Out");
        Names(liveness[1].LiveIn).Should().Equal("x.Out");
        Names(liveness[1].LiveOut).Should().Equal("x.Out", "y.Done");
        Names(liveness[2].LiveIn).Should().Equal("x.Out", "y.Done");
        Names(liveness[2].LiveOut).Should().Equal("x.Out");
        Names(liveness[3].LiveIn).Should().BeEmpty();
    }

    [Fact]
    public void A_write_kills_the_earlier_values_of_its_node_and_a_whole_node_read_keeps_every_output()
    {
        MachineInstruction[] instructions =
        [
            LeafOf("x"),
            LeafOf("x"),
            LeafOf("y", Key("x", null)),
            new MachineEnd([], [], new Dictionary<string, ClosedPortType?>()),
        ];

        var liveness = MachineLivenessAnalysis.Compute(instructions);

        Names(liveness[0].LiveOut).Should().BeEmpty();
        Names(liveness[1].LiveIn).Should().BeEmpty();
        Names(liveness[1].LiveOut).Should().Equal("x");
        Names(liveness[2].LiveIn).Should().Equal("x");
        Names(liveness[2].LiveOut).Should().BeEmpty();
    }

    [Fact]
    public void A_jump_outside_the_program_is_refused()
    {
        MachineInstruction[] instructions = [new MachineJump(5)];

        var compute = () => MachineLivenessAnalysis.Compute(instructions);

        compute.Should().Throw<InvalidOperationException>().WithMessage("*outside the program*");
    }

    public static TheoryData<string> Malformed() => new() { "exit without enter", "parts out of order", "stray exit" };

    [Theory]
    [MemberData(nameof(Malformed))]
    public void A_try_layout_that_is_not_a_handler_is_refused_by_name(string kind)
    {
        var program = Core.TryPrograms.Of("try: Try completes, Catch is skipped and Finally runs").World().Program;
        var instructions = program.Instructions.ToList();
        var enter = instructions.FindIndex(instruction => instruction is MachineTryEnter { Part: MachineTryPart.Try });
        var catchEnter = instructions.FindIndex(instruction => instruction is MachineTryEnter { Part: MachineTryPart.Catch });
        var finallyEnter = instructions.FindIndex(instruction => instruction is MachineTryEnter { Part: MachineTryPart.Finally });
        switch (kind)
        {
            case "exit without enter":
                instructions[enter] = new MachineJump(enter + 1);
                break;
            case "parts out of order":
                (instructions[catchEnter], instructions[finallyEnter]) = (instructions[finallyEnter], instructions[catchEnter]);
                break;
            default:
                instructions.Add(instructions.First(instruction => instruction is MachineTryExit { Part: MachineTryPart.Try }));
                break;
        }

        var compute = () => MachineLivenessAnalysis.Compute(instructions);

        compute.Should().Throw<MachineLoweringException>().Which.Code.Should().Be(MachineLoweringRules.TryLayoutMalformed);
    }
}
