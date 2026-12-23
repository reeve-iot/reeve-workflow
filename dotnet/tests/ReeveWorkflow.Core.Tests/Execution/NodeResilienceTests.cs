using AwesomeAssertions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using Xunit;

namespace ReeveWorkflow.Core.Tests.Execution;

public sealed class NodeResilienceTests
{
    [Theory]
    [InlineData(true, null, null, null)]
    [InlineData(true, null, 90, 90)]
    [InlineData(true, 10, 1, 10)]
    [InlineData(false, null, 1, 30)]
    [InlineData(false, null, null, 30)]
    public void A_node_runs_under_its_own_timeout_or_else_the_host_ceiling_for_a_container_and_the_default_for_a_leaf(
        bool container, int? configured, int? ceiling, int? applied)
    {
        var read = NodeResilience.ReadResilience(
            new ConfiguredResilience(configured, null, null, null), "n", true, container, true, ceiling);

        read.TimeoutSeconds.Should().Be(applied);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(172_800)]
    public void A_container_ceiling_outside_one_second_to_one_day_is_refused_where_it_is_set(int seconds)
    {
        var build = () => new WorkflowGraphExecutorOptions { DefaultContainerTimeoutSeconds = seconds };

        build.Should().Throw<ArgumentOutOfRangeException>().WithMessage("*86400*");
    }
}
