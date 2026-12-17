using AwesomeAssertions;

namespace ReeveWorkflow.Machine.Tests;

public class MachineNodePathTests
{
    [Fact]
    public void Paths_with_the_same_segments_are_equal_and_hash_alike()
    {
        var one = MachineNodePath.Of("caller", "callee");
        var other = MachineNodePath.Of("caller", "callee");

        (one == other).Should().BeTrue();
        one.Should().Be(other);
        one.GetHashCode().Should().Be(other.GetHashCode());
        one.Should().NotBe(MachineNodePath.Of("caller"));
    }

    [Fact]
    public void Paths_order_ordinally_segment_by_segment_and_a_prefix_comes_first()
    {
        var sorted = new[]
        {
            MachineNodePath.Of("b"), MachineNodePath.Of("a", "z"), MachineNodePath.Of("B"), MachineNodePath.Of("a"),
        }.Order().Select(path => path.ToString());

        sorted.Should().Equal("B", "a", "a/z", "b");
    }

    public static TheoryData<string[]> InvalidSegments() => new() { Array.Empty<string>(), new[] { "a", "" } };

    [Theory]
    [MemberData(nameof(InvalidSegments))]
    public void A_path_with_no_segment_or_an_empty_one_is_refused(string[] segments)
    {
        var make = () => MachineNodePath.Of(segments);

        make.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void A_value_key_orders_by_node_then_output_with_the_whole_node_first()
    {
        var node = MachineNodePath.Of("n");
        var keys = new[]
        {
            new MachineValueKey(node, "b"), new MachineValueKey(node, null), new MachineValueKey(MachineNodePath.Of("m"), "z"),
            new MachineValueKey(node, "a"),
        }.Order().Select(key => key.ToString());

        keys.Should().Equal("m.z", "n", "n.a", "n.b");
    }
}
