using AwesomeAssertions;

namespace ReeveWorkflow.Machine.Tests;

public class MachineNodePathTests
{
    [Fact]
    public void Paths_with_the_same_segments_are_equal_and_hash_alike()
    {
        var one = Nested("caller", "callee");
        var other = Nested("caller", "callee");

        (one == other).Should().BeTrue();
        one.Should().Be(other);
        one.GetHashCode().Should().Be(other.GetHashCode());
        one.Should().NotBe(MachineNodePath.Of("caller"));
    }

    private static MachineNodePath Nested(string caller, string callee, string branch = "Body") =>
        MachineNodePath.Of(new MachineNodeSegment(caller, null), new MachineNodeSegment(callee, branch));

    [Fact]
    public void Paths_that_differ_only_by_branch_are_unequal_and_sort_by_branch()
    {
        var then = Nested("if1", "n1", "Then");
        var otherwise = Nested("if1", "n1", "Else");

        then.Should().NotBe(otherwise);
        new[] { then, otherwise, MachineNodePath.Of("if1") }.Order().Select(p => p.ToString())
            .Should().Equal("if1", "if1/n1@Else", "if1/n1@Then");
        new[] { otherwise, then }.Order().Should().Equal(new[] { then, otherwise }.Order());
    }

    [Fact]
    public void Paths_order_ordinally_segment_by_segment_and_a_prefix_comes_first()
    {
        var sorted = new[]
        {
            MachineNodePath.Of("b"), Nested("a", "z"), MachineNodePath.Of("B"), MachineNodePath.Of("a"),
        }.Order().Select(path => path.ToString());

        sorted.Should().Equal("B", "a", "a/z@Body", "b");
    }

    public static TheoryData<MachineNodeSegment[]> InvalidSegments() =>
        new() { Array.Empty<MachineNodeSegment>(), new[] { new MachineNodeSegment("", null) }, new[] { new MachineNodeSegment("a", "") } };

    [Theory]
    [MemberData(nameof(InvalidSegments))]
    public void A_path_with_no_segment_or_an_empty_id_or_branch_is_refused(MachineNodeSegment[] segments)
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
