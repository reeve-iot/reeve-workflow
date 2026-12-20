using Polly.Timeout;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;

namespace ReeveWorkflow.Machine;

internal static class MachineErrors
{
    public static MachineLeafError Of(Exception ex, bool retryable, bool escapes = false)
    {
        if (ex is WorkflowSuspendException)
        {
            return new MachineLeafError(MachineRules.BlockSuspends, null,
                "The block asked to suspend the run with the 1.x suspend exception and does not implement IWorkflowLeafWaits, which the machine needs to hold a wait. Implement the contract, or run this workflow with the 1.x executor.",
                ex.GetType().Name, ex.StackTrace, false, true, false);
        }

        var coded = WorkflowFailureCoding.Of(ex);
        var escapesPolicy = escapes || WorkflowGraphExecutor.EscapesErrorPolicy(ex);
        return new MachineLeafError(
            ex is RunImageException image ? image.Code : coded.Code, coded.Category, ex.Message, ex.GetType().Name, ex.StackTrace, retryable,
            escapesPolicy, !escapesPolicy || WorkflowRunAttempt.Classify(ex, false) == WorkflowAttemptOutcome.Failed);
    }

    public static bool IsRuleFailure(Exception ex) =>
        ex is ArgumentException or InvalidOperationException or PortConversionException or JsonProjectionException
            or WorkflowOutputTypeMismatchException or WorkflowNodeOutputTooLargeException
        || ex is RunImageException { Code: RunImageRules.OutputNotCanonical };

    public static MachineLeafError Timeout(TimeSpan timeout) => new(
        WorkflowErrorCodes.BlockFailed, null, $"The operation didn't complete within the allowed timeout of '{timeout}'.", nameof(TimeoutRejectedException),
        null, true, false, true);

    public static MachineLeafError OwnDeadline() => new(
        WorkflowErrorCodes.BlockFailed, null, "A task was canceled.", nameof(OperationCanceledException), null, false, false, true);

    public static MachineLeafError Wrapper(string message) => new(
        WorkflowErrorCodes.BlockFailed, null, message, nameof(WorkflowNodeExecutionException), null, false, false, true);
}

internal sealed class MachineRuleFailure(Exception inner) : Exception(inner.Message, inner);
