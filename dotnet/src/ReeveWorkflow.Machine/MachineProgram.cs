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
internal sealed record MachineLiveness(IReadOnlyList<MachineValueKey> LiveIn, IReadOnlyList<MachineValueKey> LiveOut);

/// <summary>A workflow as a flat list of instructions, with the liveness of each instruction and a fingerprint of the whole.
/// Two programs are equal when their fingerprints are.</summary>
[Experimental("RWMACHINE001")]
public sealed class MachineProgram : IEquatable<MachineProgram>
{
    private readonly Dictionary<MachineNodePath, MachineLeaf> leaves;
    private readonly Dictionary<MachineNodePath, int> leafIndexes = [];
    private readonly Dictionary<MachineNodePath, MachineValueSchema> schemas = [];
    private readonly Dictionary<MachineNodePath, int> regionEnters = [];
    private readonly Dictionary<MachineNodePath, int> loopEnters = [];
    private readonly IReadOnlyList<(MachineNodePath Path, bool Loop)>[] frames;
    private readonly IReadOnlyList<MachineTrySpan> trySpans;
    private readonly Dictionary<MachineNodePath, MachineTrySpan> tryByNode;
    private readonly Dictionary<MachineNodePath, int> callIndexes = [];
    private readonly IReadOnlyList<(Guid? Workflow, int Start, int End)> blocks;

    internal MachineProgram(
        IReadOnlyList<MachineProgramVersion> versions, IReadOnlyList<MachineInstruction> instructions,
        IReadOnlyList<MachineLiveness> liveness, CompiledNode? parameterNode = null, CanvasSignature? parameterSignature = null)
    {
        ParameterNode = parameterNode;
        ParameterSignature = parameterSignature;
        leaves = instructions.OfType<MachineLeaf>().ToDictionary(leaf => leaf.Node);
        for (var position = 0; position < instructions.Count; position++)
        {
            if (instructions[position] is MachineLeaf first)
                leafIndexes.Add(first.Node, position);
        }
        foreach (var instruction in instructions)
        {
            foreach (var (path, schema) in instruction.Schemas)
                schemas.TryAdd(path, schema);
        }

        if (parameterNode is not null)
            Parameters = MachineValueSchema.OutputsOf(parameterNode);
        for (var index = 0; index < instructions.Count; index++)
        {
            if (instructions[index] is MachineRegionEnter enter)
                regionEnters[enter.Node] = index;
            if (instructions[index] is MachineLoopEnter loop)
                loopEnters[loop.Node] = index;
        }

        frames = new IReadOnlyList<(MachineNodePath, bool)>[instructions.Count];
        for (var index = 0; index < instructions.Count; index++)
        {
            var chain = new List<(MachineNodePath, bool)>();
            foreach (var (path, enter) in regionEnters.OrderBy(entry => entry.Value).Select(entry => (entry.Key, entry.Value)))
            {
                var exit = ((MachineRegionEnter)instructions[enter]).ExitIndex;
                if (enter > index || index >= exit)
                    continue;
                chain.Add((path, false));
                if (loopEnters.TryGetValue(path, out var loop) && index > loop)
                    chain.Add((path, true));
            }

            frames[index] = chain;
        }

        blocks = MachineCallLayout.Of(instructions, callIndexes);
        trySpans = MachineTryLayout.Of(instructions);
        tryByNode = trySpans.ToDictionary(span => span.Node);

        Versions = versions;
        Instructions = instructions;
        Liveness = liveness;
        Fingerprint = MachineFingerprint.Of(versions, instructions, liveness);
    }

    /// <summary>The versions the program was lowered from, in the order they were given.</summary>
    public IReadOnlyList<MachineProgramVersion> Versions { get; }

    internal IReadOnlyList<MachineInstruction> Instructions { get; }

    internal IReadOnlyList<MachineLiveness> Liveness { get; }

    /// <summary>The lowercase hex SHA-256 over the versions with their dependency hashes, every instruction with what it binds, and the
    /// liveness. The same compiled workflow has the same fingerprint in every process.</summary>
    public string Fingerprint { get; }

    internal CompiledNode? ParameterNode { get; }

    internal CanvasSignature? ParameterSignature { get; }

    internal MachineValueSchema? Parameters { get; }

    internal MachineLeaf? LeafOf(MachineNodePath node) => leaves.GetValueOrDefault(node);

    internal int? LeafIndexOf(MachineNodePath node) => leafIndexes.TryGetValue(node, out var index) ? index : null;

    internal MachineValueSchema? SchemaOf(MachineNodePath path) => schemas.GetValueOrDefault(path);

    internal int RegionEnterOf(MachineNodePath container) =>
        regionEnters.TryGetValue(container, out var index) ? index : throw new RunImageException(MachineRules.ImageFrameMismatch, $"The program has no region of '{container}'. Apply inputs only to images the machine wrote.");

    internal MachineLoopEnter LoopOf(MachineNodePath container) =>
        loopEnters.TryGetValue(container, out var index) ? (MachineLoopEnter)Instructions[index] : throw new RunImageException(MachineRules.ImageFrameMismatch, $"The program has no loop of '{container}'.");

    internal MachineRegionEnter RegionOf(MachineNodePath container) => (MachineRegionEnter)Instructions[RegionEnterOf(container)];

    internal MachineLeaf EvaluationOf(MachineNodePath container) => (MachineLeaf)Instructions[RegionEnterOf(container) - 1];

    internal MachineTrySpan TryOf(MachineNodePath node) =>
        tryByNode.TryGetValue(node, out var span) ? span : throw new RunImageException(MachineRules.ImageHandlerMismatch, $"The program has no try of '{node}'. Apply inputs only to images the machine wrote.");

    internal bool IsCall(MachineNodePath node) => callIndexes.ContainsKey(node);

    internal bool HasCalls => callIndexes.Count > 0;

    internal MachineCall CallOf(MachineNodePath node) => (MachineCall)Instructions[callIndexes[node]];

    internal Guid? WorkflowAt(int ip) => blocks.First(block => ip >= block.Start && ip <= block.End).Workflow;

    internal MachineCallTarget? TargetOf(Guid workflowId) =>
        Instructions.OfType<MachineReturn>().FirstOrDefault(ret => ret.Callee.Target.WorkflowId == workflowId)?.Callee.Target;

    internal IReadOnlyList<MachineTrySpan> HandlersAt(int ip) => [.. trySpans.Where(span => span.Contains(ip)).OrderBy(span => span.Enter)];

    internal IReadOnlyList<(MachineNodePath Path, bool Loop)> FramesAt(int ip) => frames[ip];

    public bool Equals(MachineProgram? other) =>
        other is not null && string.Equals(Fingerprint, other.Fingerprint, StringComparison.Ordinal);

    public override bool Equals(object? obj) => obj is MachineProgram other && Equals(other);

    public override int GetHashCode() => Fingerprint.GetHashCode(StringComparison.Ordinal);
}
