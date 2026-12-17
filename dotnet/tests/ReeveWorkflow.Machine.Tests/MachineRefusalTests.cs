using AwesomeAssertions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;
using static ReeveWorkflow.Machine.Tests.Support.MachineFixtures;

namespace ReeveWorkflow.Machine.Tests;

public class MachineRefusalTests
{
    [Fact]
    public void A_container_node_is_refused_by_name_with_its_node_id()
    {
        var box = Typed("loop1", "box");
        box.SubCanvases = new() { ["Body"] = Graph([StartNode("bin"), StepNode("inner")], [Edge("b0", "bin", "inner")]) };
        var fixture = Compile(Graph([StartNode(), StepNode("a"), box], [Edge("e0", "start", "a"), Edge("e1", "a", "loop1")]));

        var lower = () => fixture.Lower();

        var refusal = lower.Should().Throw<MachineLoweringException>().Which;
        refusal.Code.Should().Be(MachineLoweringRules.ContainerNotLowered);
        refusal.Node.Should().Be(MachineNodePath.Of("loop1"));
        refusal.Message.Should().Contain("1.x executor");
    }

    [Fact]
    public void A_container_whose_body_is_still_empty_is_refused_too()
    {
        var fixture = Compile(Graph([StartNode(), Typed("loop1", "box")], [Edge("e0", "start", "loop1")]));

        var lower = () => fixture.Lower();

        lower.Should().Throw<MachineLoweringException>().Which.Code.Should().Be(MachineLoweringRules.ContainerNotLowered);
    }

    [Fact]
    public void A_program_holding_more_than_the_root_canvas_is_refused_without_a_node()
    {
        var fixture = Compile(Chain());
        var extra = new CompiledCanvas(CanvasPath.Root.Child("x", "Body"), CanvasSignature.Empty, [], []);
        var program = new WorkflowProgram([.. fixture.Program.Canvases, extra]);

        var lower = () => MachineLowering.Lower(program, fixture.WorkflowId, fixture.Verdict);

        var refusal = lower.Should().Throw<MachineLoweringException>().Which;
        refusal.Code.Should().Be(MachineLoweringRules.ContainerNotLowered);
        refusal.Node.Should().BeNull();
    }

    [Fact]
    public void A_workflow_call_node_is_refused_by_name_with_its_node_id()
    {
        var fixture = Compile(Graph([StartNode(), StepNode("a"), Typed("call", "SubWorkflow")], [Edge("e0", "start", "a"), Edge("e1", "a", "call")]));

        var lower = () => fixture.Lower();

        var refusal = lower.Should().Throw<MachineLoweringException>().Which;
        refusal.Code.Should().Be(MachineLoweringRules.SubWorkflowNotLinked);
        refusal.Node.Should().Be(MachineNodePath.Of("call"));
        refusal.Message.Should().Contain("1.x executor");
    }

    [Fact]
    public void A_block_that_runs_a_workflow_from_a_reference_is_refused_whatever_its_type_id()
    {
        var fixture = Compile(Chain());
        var root = fixture.Program.Canvases[0];
        var caller = root.Nodes.Single(n => n.NodeId == "b") with { Shape = Shape("plugin.call", runsWorkflowFrom: "WorkflowId") };
        var program = new WorkflowProgram([root with { Nodes = [.. root.Nodes.Select(n => n.NodeId == "b" ? caller : n)] }]);

        var lower = () => MachineLowering.Lower(program, fixture.WorkflowId, fixture.Verdict);

        var refusal = lower.Should().Throw<MachineLoweringException>().Which;
        refusal.Code.Should().Be(MachineLoweringRules.SubWorkflowNotLinked);
        refusal.Node.Should().Be(MachineNodePath.Of("b"));
    }

    [Fact]
    public void A_program_without_a_root_canvas_is_refused()
    {
        var fixture = Compile(Chain());
        var program = new WorkflowProgram([]);

        var lower = () => MachineLowering.Lower(program, fixture.WorkflowId, fixture.Verdict);

        lower.Should().Throw<ArgumentException>();
    }
}
