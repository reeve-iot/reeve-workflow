using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;

namespace ReeveWorkflow.Machine;

internal readonly record struct WorkflowFailureCode(string Code, string? Category);

internal static class WorkflowFailureCoding
{
    public static WorkflowFailureCode Of(Exception exception)
    {
        var code = exception is IWorkflowCodedException coded
            ? CodeOf(coded) ?? WorkflowErrorCodes.BlockFailed
            : WorkflowErrorCodes.BlockFailed;

        return new WorkflowFailureCode(code, exception switch
        {
            ExpressionEvaluationException evaluation => evaluation.Category,
            JsonProjectionException projection => projection.Category,
            WorkflowResumedFaultException fault => fault.Category,
            _ => null,
        });
    }

    private static string? CodeOf(IWorkflowCodedException coded)
    {
        try
        {
            return string.IsNullOrWhiteSpace(coded.Code) ? null : coded.Code;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static WorkflowFailureCode OfNode(WorkflowNodeExecutionException failure) => Of(failure.InnerException ?? failure);
}
