using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Core.Execution;

internal sealed record WorkflowStepFailure(string? Message, string? StackTrace, string ErrorJson);

internal sealed class WorkflowWalkJournal(WorkflowGraphExecutor executor, WorkflowWalkScope scope)
{
    private int stepSortOrder = scope.ExecutionSteps.Count;

    public void Log(CompiledNode node, LogEntryLevel level, string message) =>
        WorkflowGraphExecutor.AddLogEntry(scope.LogEntries, scope.ExecutionId, node.NodeId, node.Shape.BlockTypeId, level,
            message, scope.DebugMode, scope.IterationIndex, scope.CallStackJson, executor.Options.MaxRecordedSteps);

    public bool HasLogged(string nodeId, string message) =>
        scope.LogEntries.Any(entry => entry.NodeId == nodeId && entry.Message == message);

    public void Step(
        WorkflowNodeRun run, DateTimeOffset endedAt, long durationMs, WorkflowExecutionStepStatus status,
        IReadOnlyDictionary<string, object?>? outputs, WorkflowStepFailure? failure = null) =>
        executor.AddExecutionStep(scope.ExecutionSteps, ref stepSortOrder, scope.ExecutionId, run.Node.NodeId,
            run.Node.Shape.BlockTypeId, run.StartedAt, endedAt, durationMs, status,
            WorkflowGraphExecutor.RecordedInputs(scope.Services, run.Node, run.Inputs.Bound, scope.TraceMode), outputs,
            failure?.Message, failure?.StackTrace, failure?.ErrorJson, scope.TraceMode);

    public WorkflowExecutionStep? SuspendedStep(WorkflowNodeRun run, DateTimeOffset endedAt, long durationMs)
    {
        var before = scope.ExecutionSteps.Count;
        Step(run, endedAt, durationMs, WorkflowExecutionStepStatus.Succeeded, 
            new Dictionary<string, object?> { ["outcome"] = "suspended" });
        return scope.ExecutionSteps.Count > before ? scope.ExecutionSteps[^1] : null;
    }
}
