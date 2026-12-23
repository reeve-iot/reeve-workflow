using AwesomeAssertions;

namespace ReeveWorkflow.Blocks.Tests;

public sealed class SubWorkflowBlockTests
{
    [Fact]
    public void The_factory_says_its_ports_come_from_elsewhere_and_names_a_real_reference_input()
    {
        var factory = new SubWorkflowBlockFactory();

        factory.PortsAreResolvedElsewhere.Should().BeTrue();
        factory.RunsWorkflowFrom.Should().NotBeNullOrEmpty();
        factory.Inputs.Should().Contain(p => p.Name == factory.RunsWorkflowFrom);
        factory.ConfigurationSchema.Should().Contain(f => f.Name == factory.RunsWorkflowFrom);
    }
}
