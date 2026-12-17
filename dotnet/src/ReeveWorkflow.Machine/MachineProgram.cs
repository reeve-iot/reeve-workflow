using System.Diagnostics.CodeAnalysis;
using ReeveWorkflow.Core.Compilation;

namespace ReeveWorkflow.Machine;

/// <summary>One workflow version a program was lowered from: the digest of the definition that was compiled and the dependency
/// hash of that compile, which moves when a block's shape does.</summary>
[Experimental("RWMACHINE001")]
public sealed record MachineProgramVersion(Guid WorkflowId, Guid VersionId, string DefinitionDigest, string DependencyHash);

/// <summary>The values the run state holds around one instruction: <paramref name="LiveIn"/> when the instruction pointer is at
/// it, <paramref name="LiveOut"/> after it ran. A value outside both has no later reader and is dropped.</summary>
[Experimental("RWMACHINE001")]
public sealed record MachineLiveness(IReadOnlyList<MachineValueKey> LiveIn, IReadOnlyList<MachineValueKey> LiveOut);

/// <summary>A workflow as a flat list of instructions, with the liveness of each instruction and a fingerprint of the whole.
/// Two programs are equal when their fingerprints are.</summary>
[Experimental("RWMACHINE001")]
public sealed class MachineProgram : IEquatable<MachineProgram>
{
    private readonly Dictionary<MachineNodePath, MachineLeaf> leaves;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<MachineNodePath, IReadOnlyList<MachineNodePath>> downstream = new();

    internal MachineProgram(
        IReadOnlyList<MachineProgramVersion> versions, IReadOnlyList<MachineInstruction> instructions,
        IReadOnlyList<MachineLiveness> liveness, CompiledNode? parameterNode = null, CanvasSignature? parameterSignature = null)
    {
        ParameterNode = parameterNode;
        ParameterSignature = parameterSignature;
        leaves = instructions.OfType<MachineLeaf>().ToDictionary(leaf => leaf.Node);
        Versions = versions;
        Instructions = instructions;
        Liveness = liveness;
        Fingerprint = MachineFingerprint.Of(versions, instructions, liveness);
    }

    /// <summary>The versions the program was lowered from, in the order they were given.</summary>
    public IReadOnlyList<MachineProgramVersion> Versions { get; }

    public IReadOnlyList<MachineInstruction> Instructions { get; }

    /// <summary>The liveness of each instruction, at the same index.</summary>
    public IReadOnlyList<MachineLiveness> Liveness { get; }

    /// <summary>The lowercase hex SHA-256 over the versions with their dependency hashes, every instruction with what it binds, and the
    /// liveness. The same compiled workflow has the same fingerprint in every process.</summary>
    public string Fingerprint { get; }

    internal CompiledNode? ParameterNode { get; }

    internal CanvasSignature? ParameterSignature { get; }

    internal MachineLeaf? LeafOf(MachineNodePath node) => leaves.GetValueOrDefault(node);

    internal IReadOnlyList<MachineNodePath> DownstreamOf(MachineNodePath node) =>
        downstream.GetOrAdd(node, ComputeDownstream);

    private IReadOnlyList<MachineNodePath> ComputeDownstream(MachineNodePath node)
    {
        var reached = new HashSet<MachineNodePath>();
        var pending = new Stack<MachineNodePath>();
        pending.Push(node);
        while (pending.TryPop(out var source))
        {
            foreach (var leaf in leaves.Values)
            {
                if (leaf.Compiled.Incoming.Any(edge => string.Equals(edge.SourceNodeId, source.NodeId, StringComparison.Ordinal))
                    && reached.Add(leaf.Node))
                    pending.Push(leaf.Node);
            }
        }

        reached.Remove(node);
        return [.. reached.Order()];
    }

    public bool Equals(MachineProgram? other) =>
        other is not null && string.Equals(Fingerprint, other.Fingerprint, StringComparison.Ordinal);

    public override bool Equals(object? obj) => obj is MachineProgram other && Equals(other);

    public override int GetHashCode() => Fingerprint.GetHashCode(StringComparison.Ordinal);
}
