using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests.Core;

internal sealed class CountBlock(RecordingLedger ledger, bool idempotent = true) : IWorkflowBlockFactory, IWorkflowBlockPlugin
{
    public const string Id = "count";

    public string BlockTypeId => Id;
    public string DisplayName => "Count";
    public string Description => "";
    public string Category => "test";
    public bool IsIdempotent => idempotent;

    public IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new("In", "In", PortValueType.String, false),
        new("Limit", "Limit", PortValueType.Int, false),
    ];

    public IReadOnlyCollection<BlockPortDefinition> Outputs =>
    [
        new("Continue", "Continue", PortValueType.Boolean, false),
        new("Out", "Out", PortValueType.String, false),
        new("N", "N", PortValueType.Int, false),
    ];

    public IWorkflowBlockPlugin Create() => this;

    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        var node = context.NodeId!;
        var call = ledger.Record(node, context.ExecutionId, inputs, cancellationToken);
        if (ledger.Behaviours.TryGetValue(node, out var behaviour))
            return await behaviour(call).ConfigureAwait(false);
        return RecordingBlock.WithStartChain(Default(call, inputs), context);
    }

    public static IReadOnlyDictionary<string, object?> Default(RecordingCall call, IReadOnlyDictionary<string, object?> inputs) =>
        new Dictionary<string, object?>
        {
            ["Continue"] = call.Number < (inputs.TryGetValue("Limit", out var limit) && limit is long l ? l : 3),
            ["Out"] = $"{call.NodeId}#{call.Number}",
            ["N"] = (long)call.Number,
        };
}
