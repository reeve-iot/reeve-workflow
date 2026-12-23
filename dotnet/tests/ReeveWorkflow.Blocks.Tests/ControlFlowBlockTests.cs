using AwesomeAssertions;
using ReeveWorkflow.Abstractions;

namespace ReeveWorkflow.Blocks.Tests;

public sealed class ControlFlowBlockTests
{
    [Fact]
    public void ForLoop_declares_declared_outputs_collecting_and_no_Results_output()
    {
        var factory = new ForLoopBlockFactory();

        factory.SupportsDeclaredOutputs.Should().BeTrue();
        factory.DeclaredOutputsCollect.Should().BeTrue();
        factory.Outputs.Select(p => p.Name).Should().Equal("Iterations");
    }

    [Fact]
    public void IterateOver_declares_its_ports_with_its_two_type_parameters()
    {
        var factory = new IterateOverBlockFactory();

        factory.TypeParameters.Select(p => p.Name).Should().Equal("T", "R");
        factory.Inputs.Single(p => p.Name == "Collection").Type.Name.Should().Be("Collection<$T>");
        factory.Outputs.Single(p => p.Name == "Results").Type.Name.Should().Be("Collection<$R>");
        factory.GetSubCanvasInputs("Body").Single(p => p.Name == "Item").Type.Name.Should().Be("$T");
        factory.GetSubCanvasOutputs("Body").Single(p => p.Name == "Result").Type.Name.Should().Be("$R");
    }
}
