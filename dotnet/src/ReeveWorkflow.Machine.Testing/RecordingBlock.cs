using System.Diagnostics.CodeAnalysis;
using ReeveWorkflow.Abstractions;

namespace ReeveWorkflow.Machine.Testing;

/// <summary>A block that counts its effect in a <see cref="RecordingLedger"/>, keyed by run and node, then does what the ledger scripts for its node: by default it
/// answers <c>Out</c> and <c>Extra</c> built from its input <c>In</c>. Several of them, with different type ids and idempotence, can stand in one workflow.</summary>
[Experimental("RWMACHINE001")]
public sealed class RecordingBlock(
    RecordingLedger ledger, bool idempotent, bool requiredIn = false, string blockTypeId = RecordingBlock.DefaultTypeId, string displayName = "Recording")
    : IWorkflowBlockFactory, IWorkflowBlockPlugin
{
    /// <summary>The block type id a recording block has unless the caller names another.</summary>
    public const string DefaultTypeId = "recording";

    public string BlockTypeId => blockTypeId;
    public string DisplayName => displayName;
    public string Description => "";
    public string Category => "test";
    public bool IsIdempotent => idempotent;

    public IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new("In", "In", PortValueType.String, requiredIn),
        new("Other", "Other", PortValueType.String, false),
        new("Key", "Key", PortValueType.MapOf(PortValueType.String), false) { SecretValues = true },
    ];

    public IReadOnlyCollection<BlockPortDefinition> Outputs =>
        [new("Out", "Out", PortValueType.String, false), new("Extra", "Extra", PortValueType.String, false)];

    public IWorkflowBlockPlugin Create() => this;

    /// <summary>What a recording block answers when the ledger scripts nothing for its node.</summary>
    public static IReadOnlyDictionary<string, object?> Default(RecordingCall call)
    {
        ArgumentNullException.ThrowIfNull(call);
        return new Dictionary<string, object?>
        {
            ["Out"] = $"{call.NodeId}({call.Inputs.GetValueOrDefault("In")})",
            ["Extra"] = "x",
        };
    }

    /// <summary>The outputs with the start chain of <paramref name="context"/> appended to <c>Out</c> as <c>@</c> and the chain's ids, when the context carries a chain that is not empty. A block of the harness uses it so that the chain a leaf saw
    /// is part of the run's values; a context with no chain, as 1.x builds, leaves the outputs as they are.</summary>
    public static IReadOnlyDictionary<string, object?> WithStartChain(IReadOnlyDictionary<string, object?> outputs, WorkflowBlockContext context)
    {
        ArgumentNullException.ThrowIfNull(outputs);
        ArgumentNullException.ThrowIfNull(context);
        if (context.StartChain is not { Count: > 0 } chain || outputs.GetValueOrDefault("Out") is not string text)
            return outputs;
        return new Dictionary<string, object?>(outputs) { ["Out"] = $"{text}@{string.Join(",", chain)}" };
    }

    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        var node = context.NodeId!;
        var call = ledger.Record(node, context.ExecutionId, inputs, cancellationToken);
        ledger.Entered(node).Release();
        return ledger.Behaviours.TryGetValue(node, out var behaviour) ? await behaviour(call).ConfigureAwait(false) : WithStartChain(Default(call), context);
    }
}
