using System.Diagnostics.CodeAnalysis;

namespace ReeveWorkflow.Machine;

/// <summary>One value the run state can hold: the output <paramref name="Output"/> of the node at <paramref name="Node"/>, or
/// every output of that node when <paramref name="Output"/> is null. Keys order by node path and then by output, ordinally,
/// the whole node first.</summary>
[Experimental("RWMACHINE001")]
internal sealed record MachineValueKey(MachineNodePath Node, string? Output) : IComparable<MachineValueKey>
{
    public int CompareTo(MachineValueKey? other)
    {
        if (other is null)
            return 1;
        var order = Node.CompareTo(other.Node);
        return order != 0 ? order : string.CompareOrdinal(Output, other.Output);
    }

    public override string ToString() => Output is null ? Node.ToString() : $"{Node}.{Output}";
}
