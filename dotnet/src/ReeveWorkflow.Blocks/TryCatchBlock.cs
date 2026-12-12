using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;

namespace ReeveWorkflow.Blocks;

public sealed class TryCatchBlock : IWorkflowBlockPlugin
{
    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs,
        WorkflowBlockContext context,
        CancellationToken cancellationToken)
    {
        if (context.SubCanvasExecutor is null)
            throw new InvalidOperationException("TryCatch block requires a SubCanvasExecutor.");

        var outcome = new Outcome();

        var tryResult = await context.SubCanvasExecutor.TryExecuteAsync("Try", inputs, cancellationToken).ConfigureAwait(false);
        outcome.Merge(tryResult);

        try
        {
            await RunCatchAsync(context.SubCanvasExecutor, inputs, tryResult, outcome, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await RunFinallyAsync(context.SubCanvasExecutor, inputs, outcome, cancellationToken).ConfigureAwait(false);
        }

        RethrowAlone(outcome, tryResult);
        ThrowUnhandled(outcome, tryResult);

        outcome.Merged["CaughtError"] = outcome.CaughtError;
        outcome.Merged["ErrorMessage"] = outcome.ErrorMessage ?? "";
        return outcome.Merged;
    }

    private static async Task RunCatchAsync(
        ISubCanvasExecutor executor, IReadOnlyDictionary<string, object?> inputs, SubCanvasResult tryResult, Outcome outcome,
        CancellationToken cancellationToken)
    {
        if (tryResult.Error == null)
            return;

        outcome.CaughtError = true;
        outcome.ErrorMessage = tryResult.Error.Message;

        var catchInputs = new Dictionary<string, object?>(inputs)
        {
            ["Code"] = tryResult.Error.Code,
            ["Category"] = tryResult.Error.Category,
            ["Message"] = tryResult.Error.Message,
            ["ExceptionType"] = tryResult.Error.ExceptionType,
            ["FailedNodeId"] = tryResult.Error.FailedNodeId,
            ["FailedBlockTypeId"] = tryResult.Error.FailedBlockTypeId
        };

        try
        {
            var catchResult = await executor.TryExecuteAsync("Catch", catchInputs, cancellationToken).ConfigureAwait(false);
            outcome.Merge(catchResult);
            outcome.CatchError = catchResult.Error;
        }
        catch (SubCanvasRethrowException rethrow)
        {
            outcome.CatchRethrow = rethrow;
        }
    }

    private static async Task RunFinallyAsync(
        ISubCanvasExecutor executor, IReadOnlyDictionary<string, object?> inputs, Outcome outcome, CancellationToken cancellationToken)
    {
        try
        {
            var finallyResult = await executor.TryExecuteAsync("Finally", inputs, cancellationToken).ConfigureAwait(false);
            outcome.Merge(finallyResult);
            outcome.FinallyError = finallyResult.Error;
        }
        catch (SubCanvasRethrowException rethrow)
        {
            outcome.FinallyRethrow = rethrow;
        }
    }

    private static void RethrowAlone(Outcome outcome, SubCanvasResult tryResult)
    {
        var finallyFailed = outcome.FinallyError != null || outcome.FinallyRethrow != null;
        if (outcome.CatchRethrow != null && !finallyFailed)
            throw outcome.CatchRethrow;
        if (outcome.FinallyRethrow != null && outcome.CatchRethrow == null && outcome.CatchError == null && tryResult.Error == null)
            throw outcome.FinallyRethrow;
    }

    private static void ThrowUnhandled(Outcome outcome, SubCanvasResult tryResult)
    {
        var finallyFailed = outcome.FinallyError != null || outcome.FinallyRethrow != null;
        var unhandled = new List<Exception>();

        if (tryResult.Error != null && (outcome.CatchError != null || outcome.CatchRethrow != null || finallyFailed))
            unhandled.Add(ToException(tryResult.Error));

        if (outcome.CatchError != null)
            unhandled.Add(ToException(outcome.CatchError));

        if (outcome.FinallyError != null)
            unhandled.Add(ToException(outcome.FinallyError));
        else if (outcome.FinallyRethrow != null)
            unhandled.Add(outcome.FinallyRethrow);

        if (unhandled.Count > 0)
            throw new AggregateException("TryCatch block completed with unhandled sub-canvas errors.", unhandled);
    }

    private sealed class Outcome
    {
        public Dictionary<string, object?> Merged { get; } = [];

        public bool CaughtError { get; set; }

        public string? ErrorMessage { get; set; }

        public SubCanvasError? CatchError { get; set; }

        public SubCanvasError? FinallyError { get; set; }

        public SubCanvasRethrowException? CatchRethrow { get; set; }

        public SubCanvasRethrowException? FinallyRethrow { get; set; }

        public void Merge(SubCanvasResult result)
        {
            foreach (var kvp in result.Outputs) Merged[kvp.Key] = kvp.Value;
        }
    }

    private static WorkflowNodeExecutionException ToException(SubCanvasError error) =>
        new WorkflowNodeExecutionException(error.Message, error.FailedNodeId ?? "", error.FailedBlockTypeId ?? "");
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
