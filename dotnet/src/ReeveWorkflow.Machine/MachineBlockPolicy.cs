using System.Diagnostics.CodeAnalysis;
using ReeveWorkflow.Core.Execution;

namespace ReeveWorkflow.Machine;

/// <summary>What the host knows about one block type that the program does not.</summary>
[Experimental("RWMACHINE001")]
public sealed record MachineBlockFacts(string DisplayName, bool IsIdempotent);

/// <summary>The host facts the pure core reads: whether a node that says nothing about retries retries only idempotent blocks, and
/// what each block type of the program is called and whether it is idempotent. Plain data.</summary>
[Experimental("RWMACHINE001")]
public sealed record MachineBlockPolicy(bool RetryOnlyIdempotentBlocks, IReadOnlyDictionary<string, MachineBlockFacts> Blocks)
{
    /// <summary>Reads the facts of every block type the program runs from <paramref name="blocks"/>. A block type that is not registered has no entry.</summary>
    public static MachineBlockPolicy For(MachineProgram program, IWorkflowBlocks blocks, WorkflowGraphExecutorOptions options)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(blocks);
        ArgumentNullException.ThrowIfNull(options);
        var facts = new Dictionary<string, MachineBlockFacts>(StringComparer.Ordinal);
        foreach (var leaf in program.Instructions.OfType<MachineLeaf>())
        {
            if (!facts.ContainsKey(leaf.BlockTypeId) && blocks.Find(leaf.BlockTypeId) is { } factory)
                facts[leaf.BlockTypeId] = new MachineBlockFacts(factory.DisplayName, factory.IsIdempotent);
        }

        return new MachineBlockPolicy(options.RetryOnlyIdempotentBlocks, facts);
    }

    internal bool IsIdempotent(string blockTypeId) => Blocks.TryGetValue(blockTypeId, out var facts) && facts.IsIdempotent;
}
