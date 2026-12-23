using ReeveWorkflow.Abstractions;

namespace ReeveWorkflow.Core.Execution;

internal sealed class WorkflowResumedFaultException(string code, string? category, string message)
    : Exception(message), IWorkflowCodedException
{
    public string Code { get; } = string.IsNullOrWhiteSpace(code) ? WorkflowErrorCodes.BlockFailed : code;

    public string? Category { get; } = category;
}
