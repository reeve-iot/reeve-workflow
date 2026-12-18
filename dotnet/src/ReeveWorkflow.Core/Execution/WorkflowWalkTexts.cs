namespace ReeveWorkflow.Core.Execution;

internal static class WorkflowWalkTexts
{
    public const string NodeSkipped = "Node skipped due to upstream error policy.";

    public static string BlockNotFound(string blockTypeId) => $"Block type '{blockTypeId}' not found.";

    public static string RetryCountIgnored(string blockTypeId, int count) =>
        $"Retry count {count} is not used: block '{blockTypeId}' does not "
        + "declare itself idempotent and this node does not set 'retryEnabled'. Set it to ask for "
        + "those retries.";

    public static string NotedKey(string nodeId, string message) => $"{nodeId}\0{message}";

    public static string Retrying(string displayName, int attempt, int retryCount, string? message) =>
        $"Retrying block '{displayName}' (attempt {attempt}/{retryCount}) due to: {message ?? "Unknown error"}";

    public static string CircularReference(string nodeId) => $"Circular reference detected at node '{nodeId}'. Sub-canvas execution aborted.";

    public static string MaxDepth(int max) => $"Workflow execution exceeded max depth of {max}. Possible recursion.";
}
