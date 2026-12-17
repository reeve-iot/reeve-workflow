using System.Diagnostics.CodeAnalysis;

namespace ReeveWorkflow.Machine;

/// <summary>The stable name of an instruction's node: the ids of the nodes it sits inside, outermost first, ending in its
/// own. A node of the root canvas is a path of one segment. Two paths with the same segments are equal, and paths order
/// ordinally segment by segment, so a sort over them is the same in every process.</summary>
[Experimental("RWMACHINE001")]
public sealed class MachineNodePath : IEquatable<MachineNodePath>, IComparable<MachineNodePath>
{
    private readonly string[] segments;

    private MachineNodePath(string[] segments) => this.segments = segments;

    /// <summary>The node ids, outermost first.</summary>
    public IReadOnlyList<string> Segments => segments;

    /// <summary>The id of the node the path ends in.</summary>
    public string NodeId => segments[^1];

    /// <summary>The path of the given node ids, outermost first.</summary>
    /// <exception cref="ArgumentException">No segment is given, or a segment is null or empty.</exception>
    public static MachineNodePath Of(params string[] segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        if (segments.Length == 0 || segments.Any(string.IsNullOrEmpty))
            throw new ArgumentException("A node path holds at least one segment, and no segment is empty.", nameof(segments));
        return new MachineNodePath([.. segments]);
    }

    public bool Equals(MachineNodePath? other) =>
        other is not null && segments.AsSpan().SequenceEqual(other.segments);

    public override bool Equals(object? obj) => obj is MachineNodePath other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var segment in segments)
            hash.Add(segment, StringComparer.Ordinal);
        return hash.ToHashCode();
    }

    public int CompareTo(MachineNodePath? other)
    {
        if (other is null)
            return 1;
        var shared = Math.Min(segments.Length, other.segments.Length);
        for (var index = 0; index < shared; index++)
        {
            var order = string.CompareOrdinal(segments[index], other.segments[index]);
            if (order != 0)
                return order;
        }

        return segments.Length.CompareTo(other.segments.Length);
    }

    public override string ToString() => string.Join('/', segments);

    public static bool operator ==(MachineNodePath? left, MachineNodePath? right) => Equals(left, right);

    public static bool operator !=(MachineNodePath? left, MachineNodePath? right) => !Equals(left, right);
}
