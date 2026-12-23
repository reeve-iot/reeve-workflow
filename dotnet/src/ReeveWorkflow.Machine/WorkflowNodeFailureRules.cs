using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine;

internal static class WorkflowNodeFailureRules
{
    public const int ErrorMessageLimit = 2000;

    public const int StackTraceLimit = 8000;

    public static string CutMessage(string message) => message.Length > ErrorMessageLimit ? message[..ErrorMessageLimit] : message;

    public static string? CutStackTrace(string? stackTrace) => stackTrace is { Length: > StackTraceLimit } ? stackTrace[..StackTraceLimit] : stackTrace;

    public static string? CaughtBy(NodeErrorPolicy policy, bool insideTryCatch)
    {
        if (policy != NodeErrorPolicy.FailWorkflow)
            return "errorPolicy";
        return insideTryCatch ? "TryCatch" : null;
    }

    public static WorkflowNodeErrorNote ErrorNote(
        string exceptionType, string message, string blockTypeId, string nodeId, NodeErrorPolicy policy, bool insideTryCatch, DateTimeOffset at) =>
        new(exceptionType, message, blockTypeId, nodeId, CaughtBy(policy, insideTryCatch), policy.ToString(), at);

    public static string FailWorkflowLog(string displayName, string message) =>
        $"Block '{displayName}' failed with error (FailWorkflow policy): {message}";

    public static string ContinueWithDefaultLog(string displayName, string message) =>
        $"Block '{displayName}' failed with error (ContinueWithDefault policy): {message}. Using default output.";

    public static string DefaultOutputUnparsedLog(string unparsed) =>
        $"Failed to parse DefaultOutputJson: {unparsed}. Using empty outputs.";

    public static string EmitErrorLog(string displayName, string message) =>
        $"Block '{displayName}' failed with error (EmitError policy): {message}. Emitting error output.";

    public static string SkipLog(string displayName, string message) =>
        $"Block '{displayName}' failed with error (Skip policy): {message}. Skipping node and downstream nodes.";

    public static Dictionary<string, object?> ErrorObject(
        string message, string blockTypeId, string exceptionType, string nodeId, DateTimeOffset timestamp, string code, string? category)
    {
        var errorObject = new Dictionary<string, object?>
        {
            ["message"] = message,
            ["blockTypeId"] = blockTypeId,
            ["exceptionType"] = exceptionType,
            ["nodeId"] = nodeId,
            ["timestampUtc"] = timestamp,
            ["code"] = code,
        };
        if (category is not null)
            errorObject["category"] = category;
        return errorObject;
    }
}
