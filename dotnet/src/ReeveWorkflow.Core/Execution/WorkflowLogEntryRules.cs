namespace ReeveWorkflow.Core.Execution;

internal static class WorkflowLogEntryRules
{
    public const int MessageLimit = 4000;

    public static string Cut(string message) => message.Length > MessageLimit ? message[..MessageLimit] : message;
}
