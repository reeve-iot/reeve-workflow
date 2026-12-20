using System.Diagnostics.CodeAnalysis;

namespace ReeveWorkflow.Machine;

/// <summary>One step of a <see cref="MachineNodePath"/>: the id of a node and the name of the sub-canvas it sits in, which is
/// null for a node of the root canvas. A node id is unique only inside one canvas, so two nodes of the same id in sibling
/// sub-canvases differ by <paramref name="Branch"/>. Segments order by node id and then by branch, ordinally, the null branch first.</summary>
[Experimental("RWMACHINE001")]
public readonly record struct MachineNodeSegment(string NodeId, string? Branch) : IComparable<MachineNodeSegment>
{
    public int CompareTo(MachineNodeSegment other)
    {
        var order = string.CompareOrdinal(NodeId, other.NodeId);
        return order != 0 ? order : string.CompareOrdinal(Branch, other.Branch);
    }

    public override string ToString() => Branch is null ? NodeId : $"{NodeId}@{Branch}";
}

/// <summary>The stable name of an instruction's node: the segments of the nodes it sits inside, outermost first, ending in its
/// own, each with the sub-canvas it sits in. A node of the root canvas is a path of one segment, and a node of a callee starts with the segments
/// of the call site that called it when it is named in an event. Two paths with the same segments are equal, and paths order ordinally segment by segment, so a
/// sort over them is the same in every process.</summary>
[Experimental("RWMACHINE001")]
[System.Text.Json.Serialization.JsonConverter(typeof(MachineNodePathConverter))]
public sealed class MachineNodePath : IEquatable<MachineNodePath>, IComparable<MachineNodePath>
{
    private readonly MachineNodeSegment[] segments;

    private MachineNodePath(MachineNodeSegment[] segments) => this.segments = segments;

    /// <summary>The segments, outermost first.</summary>
    public IReadOnlyList<MachineNodeSegment> Segments => segments;

    /// <summary>The id of the node the path ends in.</summary>
    public string NodeId => segments[^1].NodeId;

    /// <summary>The path of a node of the root canvas.</summary>
    /// <exception cref="ArgumentException">The id is null or empty.</exception>
    public static MachineNodePath Of(string nodeId) => Of(new MachineNodeSegment(nodeId, null));

    /// <summary>The path of the given segments, outermost first.</summary>
    /// <exception cref="ArgumentException">No segment is given, or a node id or branch name is empty.</exception>
    public static MachineNodePath Of(params MachineNodeSegment[] segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        if (segments.Length == 0 || segments.Any(s => string.IsNullOrEmpty(s.NodeId) || s.Branch is { Length: 0 }))
            throw new ArgumentException("A node path holds at least one segment, and no node id or branch name is empty.", nameof(segments));
        return new MachineNodePath([.. segments]);
    }

    public bool Equals(MachineNodePath? other) =>
        other is not null && segments.AsSpan().SequenceEqual(other.segments);

    public override bool Equals(object? obj) => obj is MachineNodePath other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var segment in segments)
        {
            hash.Add(segment.NodeId, StringComparer.Ordinal);
            hash.Add(segment.Branch, StringComparer.Ordinal);
        }

        return hash.ToHashCode();
    }

    public int CompareTo(MachineNodePath? other)
    {
        if (other is null)
            return 1;
        var shared = Math.Min(segments.Length, other.segments.Length);
        for (var index = 0; index < shared; index++)
        {
            var order = segments[index].CompareTo(other.segments[index]);
            if (order != 0)
                return order;
        }

        return segments.Length.CompareTo(other.segments.Length);
    }

    internal const string InputsId = "$inputs";

    internal const string CalleeBranch = "callee";

    internal const string WorkflowPrefix = "$wf:";

    internal static MachineNodePath OfWorkflow(Guid workflowId) =>
        new([new MachineNodeSegment(WorkflowPrefix + workflowId.ToString("N"), null)]);

    internal Guid? CalleeId => segments[0].Branch is null && segments[0].NodeId.StartsWith(WorkflowPrefix, StringComparison.Ordinal)
        && Guid.TryParseExact(segments[0].NodeId.AsSpan(WorkflowPrefix.Length), "N", out var id)
            ? id
            : null;

    internal MachineNodePath WithSite(MachineNodePath site) => new([.. site.segments, .. segments.Skip(1)]);

    internal MachineNodePath InputsOf() => new([.. segments, new MachineNodeSegment(InputsId, null)]);

    internal MachineNodePath ResultOf(MachineTryPart part) => new([.. segments, new MachineNodeSegment("$result." + part, null)]);

    internal MachineNodePath Child(string nodeId, string branch) => new([.. segments, new MachineNodeSegment(nodeId, branch)]);

    internal bool IsInBodyOf(MachineNodePath container)
    {
        if (segments.Length <= container.segments.Length || segments[container.segments.Length].Branch is null)
            return false;
        for (var index = 0; index < container.segments.Length; index++)
        {
            if (segments[index] != container.segments[index])
                return false;
        }

        return true;
    }

    public override string ToString() => string.Join('/', segments);

    public static bool operator ==(MachineNodePath? left, MachineNodePath? right) => Equals(left, right);

    public static bool operator !=(MachineNodePath? left, MachineNodePath? right) => !Equals(left, right);
}
