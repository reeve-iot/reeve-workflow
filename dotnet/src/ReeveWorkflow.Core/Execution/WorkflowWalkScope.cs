using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Core.Execution;

internal sealed class WorkflowWalkScope
{
    public required Guid WorkflowId { get; init; }

    public required Guid ExecutionId { get; init; }

    public required Guid UserId { get; init; }

    public required IServiceProvider Services { get; init; }

    public required List<WorkflowExecutionLogEntry> LogEntries { get; init; }

    public required List<WorkflowExecutionStep> ExecutionSteps { get; init; }

    public required WorkflowTraceMode TraceMode { get; init; }

    public required bool DebugMode { get; init; }

    public required int? IterationIndex { get; init; }

    public required string? CallStackJson { get; init; }

    public required int Depth { get; init; }

    public required HashSet<string> VisitedNodeIds { get; init; }

    public required bool IsInsideTryCatch { get; init; }

    public required IReadOnlyDictionary<string, object?>? InputParameters { get; init; }

    public required Guid? TriggerId { get; init; }

    public required TriggerEnvelope? TriggerEnvelope { get; init; }

    public required CompiledWalk Compiled { get; init; }

    public required IWorkflowDebugHook? DebugHook { get; init; }

    public required DebugPausedCounter? DebugCounter { get; init; }

    public required Guid? StateExecutionId { get; init; }

    public required bool MayParkSleep { get; init; }

    public required CanvasSignature? ParameterSignature { get; init; }

    public required CancellationToken CancellationToken { get; init; }

    public bool IsRoot => Depth == 0;
}
