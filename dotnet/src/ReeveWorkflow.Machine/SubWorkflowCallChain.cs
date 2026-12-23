using ReeveWorkflow.Core.Execution;

namespace ReeveWorkflow.Machine;

internal static class SubWorkflowCallChain
{
    public static InvalidOperationException? Refusal(IReadOnlyCollection<Guid> chain, Guid calleeId)
    {
        if (chain.Contains(calleeId))
            return new InvalidOperationException(CycleText(calleeId));
        if (chain.Count >= WorkflowRunAdmission.MaxWorkflowCallDepth)
            return new InvalidOperationException(DepthText(WorkflowRunAdmission.MaxWorkflowCallDepth));
        return null;
    }

    public static string CycleText(Guid calleeId) =>
        $"Sub-workflow cycle detected: workflow '{calleeId}' is already running on this execution chain.";

    public static string DepthText(int max) =>
        $"Sub-workflow call chain exceeded the maximum depth of {max}. Possible runaway recursion.";
}
