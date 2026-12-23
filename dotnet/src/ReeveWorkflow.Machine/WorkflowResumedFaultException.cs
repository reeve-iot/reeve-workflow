using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;

namespace ReeveWorkflow.Machine;

internal sealed class WorkflowResumedFaultException(string code, string? category, string message)
    : Exception(message), IWorkflowCodedException
{
    public string Code { get; } = string.IsNullOrWhiteSpace(code) ? WorkflowErrorCodes.BlockFailed : code;

    public string? Category { get; } = category;
}
