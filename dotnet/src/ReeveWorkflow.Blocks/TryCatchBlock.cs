using ReeveWorkflow.Abstractions;

namespace ReeveWorkflow.Blocks;

public sealed class TryCatchBlock : IWorkflowBlockPlugin
{
    public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs,
        WorkflowBlockContext context,
        CancellationToken cancellationToken) =>
        throw new WorkflowBlockNotExecutableException("TryCatch");
}

public sealed class TryCatchBlockFactory : IWorkflowBlockFactory
{
    public string BlockTypeId => "TryCatch";
    public string DisplayName => "Try / Catch";
    public string Description => "Handles errors in the 'Try' sub-canvas using the 'Catch' sub-canvas. Always executes 'Finally'.";
    public string Category => "Control Flow";
    /// <summary>A retry re-runs Try, Catch and Finally whole, so any of the three runs a second time.</summary>
    public bool IsIdempotent => false;
    /// <summary>Whether Catch runs is whether Try threw, and a replayed invocation carries the error it ended with,
    /// so the same three calls are made again.</summary>
    public bool OnlyDrivesItsSubCanvases => true;
    public bool SupportsDeclaredOutputs => true;

    public IReadOnlyCollection<BlockPortDefinition> Inputs => [];

    public IReadOnlyCollection<BlockPortDefinition> Outputs =>
    [
        new BlockPortDefinition("CaughtError", "Caught Error", PortValueType.Boolean, false),
        new BlockPortDefinition("ErrorMessage", "Error Message", PortValueType.String, false)
    ];

    public IReadOnlyCollection<string> SubCanvasNames => ["Try", "Catch", "Finally"];

    public IReadOnlyCollection<BlockPortDefinition> GetSubCanvasInputs(string subCanvasName)
    {
        if (subCanvasName == "Catch")
        {
            return
            [
                new BlockPortDefinition("Code", "Error Code", PortValueType.String, false),
                new BlockPortDefinition("Category", "Error Category", PortValueType.Of("String?"), false),
                new BlockPortDefinition("Message", "Error Message", PortValueType.String, false),
                new BlockPortDefinition("ExceptionType", "Exception Type", PortValueType.String, false),
                new BlockPortDefinition("FailedNodeId", "Failed Node ID", PortValueType.Of("String?"), false),
                new BlockPortDefinition("FailedBlockTypeId", "Failed Block Type ID", PortValueType.Of("String?"), false)
            ];
        }
        return [];
    }

    public IWorkflowBlockPlugin Create() => new TryCatchBlock();
}
