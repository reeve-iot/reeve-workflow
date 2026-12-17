using System.Diagnostics.CodeAnalysis;

namespace ReeveWorkflow.Machine;

/// <summary>One workflow version a program was lowered from, by the digest of the definition that was compiled.</summary>
[Experimental("RWMACHINE001")]
public sealed record MachineProgramVersion(Guid WorkflowId, Guid VersionId, string DefinitionDigest);

/// <summary>The values the run state holds around one instruction: <paramref name="LiveIn"/> when the instruction pointer is at
/// it, <paramref name="LiveOut"/> after it ran. A value outside both has no later reader and is dropped.</summary>
[Experimental("RWMACHINE001")]
public sealed record MachineLiveness(IReadOnlyList<MachineValueKey> LiveIn, IReadOnlyList<MachineValueKey> LiveOut);

/// <summary>A workflow as a flat list of instructions, with the liveness of each instruction and a fingerprint of the whole.
/// Two programs are equal when their fingerprints are.</summary>
[Experimental("RWMACHINE001")]
public sealed class MachineProgram : IEquatable<MachineProgram>
{
    internal MachineProgram(
        IReadOnlyList<MachineProgramVersion> versions, string dependencyHash, IReadOnlyList<MachineInstruction> instructions,
        IReadOnlyList<MachineLiveness> liveness)
    {
        Versions = versions;
        DependencyHash = dependencyHash;
        Instructions = instructions;
        Liveness = liveness;
        Fingerprint = MachineFingerprint.Of(versions, dependencyHash, instructions, liveness);
    }

    /// <summary>The versions the program was lowered from, in the order they were given.</summary>
    public IReadOnlyList<MachineProgramVersion> Versions { get; }

    /// <summary>The dependency hash of the compile the program came from, which moves when a block's shape does.</summary>
    public string DependencyHash { get; }

    public IReadOnlyList<MachineInstruction> Instructions { get; }

    /// <summary>The liveness of each instruction, at the same index.</summary>
    public IReadOnlyList<MachineLiveness> Liveness { get; }

    /// <summary>The lowercase hex SHA-256 over the versions, the dependency hash, every instruction with what it binds, and the
    /// liveness. The same compiled workflow has the same fingerprint in every process.</summary>
    public string Fingerprint { get; }

    public bool Equals(MachineProgram? other) =>
        other is not null && string.Equals(Fingerprint, other.Fingerprint, StringComparison.Ordinal);

    public override bool Equals(object? obj) => obj is MachineProgram other && Equals(other);

    public override int GetHashCode() => Fingerprint.GetHashCode(StringComparison.Ordinal);
}
