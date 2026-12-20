using System.Diagnostics.CodeAnalysis;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;

namespace ReeveWorkflow.Machine;

/// <summary>What the host knows about one block type that the program does not.</summary>
/// <param name="DisplayName">What the block is called in history.</param>
/// <param name="IsIdempotent">Whether the block may run again after a crash in the middle of it.</param>
/// <param name="IsStandard">Whether the factory is the one of the standard blocks package, which the machine requires of a container it lowers by block type id.</param>
/// <param name="IsStandardCall">Whether the factory is the standard SubWorkflow factory or derives from it, which the machine links by block type id; a derived factory's authorization is replaced by the link gate.</param>
/// <param name="IsDurableSleep">Whether the host lists the block among the durable sleeps (<see cref="WorkflowGraphExecutorOptions.DurableSleepBlockTypeIds"/>). The machine runs a listed block as a wait and never calls its body, also on a host that has no sleep runner, where 1.x would run the body.</param>
/// <param name="WaitsByContract">Whether the block's plugin implements <see cref="Abstractions.IWorkflowLeafWaits"/>, so that it may ask the run to wait.</param>
[Experimental("RWMACHINE001")]
public sealed record MachineBlockFacts(string DisplayName, bool IsIdempotent, bool IsDurableSleep, bool IsStandard, bool IsStandardCall, bool WaitsByContract);

/// <summary>The host facts the pure core reads: the ceiling a container runs under when its node names none, the cap on what a node may output, the length at which a recorded input value is cut, whether a node that says nothing about
/// retries retries only idempotent blocks, and what each block type of the program is called and whether it is idempotent. Plain data, but for the host's <see cref="CompilationOptions"/>, which the runner stamps on it and <see cref="MachineCore.Start"/> reads to admit a start's parameters and trigger payload. The policy must come from <see cref="MachineLeafRunner.PolicyFor"/> of the runner that runs the program's leaves:
/// the runner cuts the inputs of a leaf with its options' <see cref="WorkflowGraphExecutorOptions.MaxPayloadValueBytes"/>, the core cuts the inputs of a container or a call with <paramref name="MaxPayloadValueBytes"/>, and the two are
/// one value only when the policy was read from the options the runner was built with.</summary>
[Experimental("RWMACHINE001")]
public sealed record MachineBlockPolicy(
    bool RetryOnlyIdempotentBlocks, IReadOnlyDictionary<string, MachineBlockFacts> Blocks, int? DefaultContainerTimeoutSeconds, long MaxNodeOutputBytes,
    int MaxPayloadValueBytes)
{
    internal CompilationOptions? Compilation { get; init; }

    /// <summary>Reads the facts of every block type the program runs from <paramref name="blocks"/>. A block type that is not registered has no entry.</summary>
    internal static MachineBlockPolicy For(MachineProgram program, IWorkflowBlocks blocks, WorkflowGraphExecutorOptions options)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(blocks);
        ArgumentNullException.ThrowIfNull(options);
        var facts = new Dictionary<string, MachineBlockFacts>(StringComparer.Ordinal);
        foreach (var leaf in program.Instructions.OfType<MachineLeaf>())
        {
            if (!facts.ContainsKey(leaf.BlockTypeId) && blocks.Find(leaf.BlockTypeId) is { } factory)
                facts[leaf.BlockTypeId] = new MachineBlockFacts(
                    factory.DisplayName, factory.IsIdempotent, options.DurableSleepBlockTypeIds.Contains(leaf.BlockTypeId),
                    string.Equals(factory.GetType().Assembly.GetName().Name, StandardBlocksAssembly, StringComparison.Ordinal), DerivesFromStandardCall(factory.GetType()),
                    factory.Create() is Abstractions.IWorkflowLeafWaits);
        }

        return new MachineBlockPolicy(options.RetryOnlyIdempotentBlocks, facts, options.DefaultContainerTimeoutSeconds, options.MaxNodeOutputBytes, options.MaxPayloadValueBytes);
    }

    private const string StandardBlocksAssembly = "ReeveWorkflow.Blocks";

    private const string StandardCallFactory = "ReeveWorkflow.Blocks.SubWorkflowBlockFactory";

    private static bool DerivesFromStandardCall(Type? type)
    {
        for (; type is not null; type = type.BaseType)
        {
            if (string.Equals(type.FullName, StandardCallFactory, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    internal bool IsIdempotent(MachineLeaf leaf) => leaf.Evaluates || IsIdempotent(leaf.BlockTypeId);

    internal bool IsIdempotent(string blockTypeId) => Blocks.TryGetValue(blockTypeId, out var facts) && facts.IsIdempotent;
}
