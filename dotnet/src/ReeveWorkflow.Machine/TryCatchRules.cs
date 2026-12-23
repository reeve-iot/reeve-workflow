using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;

namespace ReeveWorkflow.Machine;

internal readonly record struct TryCatchFacts(
    SubCanvasError? Try, SubCanvasError? CatchError, SubCanvasRethrowException? CatchRethrow,
    SubCanvasError? FinallyError, SubCanvasRethrowException? FinallyRethrow);

internal abstract record TryCatchVerdict
{
    private TryCatchVerdict()
    {
    }

    public sealed record Completed(bool CaughtError, string ErrorMessage) : TryCatchVerdict;

    public sealed record Rethrow(SubCanvasRethrowException Exception) : TryCatchVerdict;

    public sealed record Unhandled(IReadOnlyList<Exception> Parts) : TryCatchVerdict;
}

internal static class TryCatchRules
{
    public const string UnhandledMessage = "TryCatch block completed with unhandled sub-canvas errors.";

    public static IReadOnlyDictionary<string, object?> CatchInputs(IReadOnlyDictionary<string, object?> inputs, SubCanvasError error) =>
        new Dictionary<string, object?>(inputs)
        {
            ["Code"] = error.Code,
            ["Category"] = error.Category,
            ["Message"] = error.Message,
            ["ExceptionType"] = error.ExceptionType,
            ["FailedNodeId"] = error.FailedNodeId,
            ["FailedBlockTypeId"] = error.FailedBlockTypeId
        };

    public static Exception ToException(SubCanvasError error) =>
        new WorkflowNodeExecutionException(error.Message, error.FailedNodeId ?? "", error.FailedBlockTypeId ?? "");

    public static AggregateException Aggregate(IReadOnlyList<Exception> parts) => new(UnhandledMessage, parts);

    public static TryCatchVerdict Decide(TryCatchFacts facts)
    {
        var finallyFailed = facts.FinallyError != null || facts.FinallyRethrow != null;
        if (facts.CatchRethrow != null && !finallyFailed)
            return new TryCatchVerdict.Rethrow(facts.CatchRethrow);
        if (facts.FinallyRethrow != null && facts.CatchRethrow == null && facts.CatchError == null && facts.Try == null)
            return new TryCatchVerdict.Rethrow(facts.FinallyRethrow);

        var unhandled = new List<Exception>();
        if (facts.Try != null && (facts.CatchError != null || facts.CatchRethrow != null || finallyFailed))
            unhandled.Add(ToException(facts.Try));
        if (facts.CatchError != null)
            unhandled.Add(ToException(facts.CatchError));
        if (facts.FinallyError != null)
            unhandled.Add(ToException(facts.FinallyError));
        else if (facts.FinallyRethrow != null)
            unhandled.Add(facts.FinallyRethrow);

        return unhandled.Count > 0
            ? new TryCatchVerdict.Unhandled(unhandled)
            : new TryCatchVerdict.Completed(facts.Try != null, facts.Try?.Message ?? "");
    }
}
