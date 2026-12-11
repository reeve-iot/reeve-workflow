using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Abstractions;

namespace ReeveWorkflow.Core.Execution;

internal sealed record WorkflowResumeEntry
{
    public required Guid WorkflowId { get; init; }
    public required Guid ExecutionLogId { get; init; }
    public required string BlockId { get; init; }
    public required string StatePayloadJson { get; init; }
    public required DateTimeOffset SuspendedAtUtc { get; init; }

    public ResumeContext? Wait { get; init; }

    public WorkflowRunStateRow? Row { get; init; }

    public DateTimeOffset? SleepWakesAt { get; init; }

    public Guid SuspensionId => Wait?.SuspensionId ?? Guid.Empty;
    public WorkflowSuspensionKind? Kind => Wait?.Kind;
    public string OutcomeJson => Wait?.OutcomeJson ?? "{}";

    public static WorkflowResumeEntry Of(ResumeContext wait) => new()
    {
        WorkflowId = wait.WorkflowId,
        ExecutionLogId = wait.ExecutionLogId,
        BlockId = wait.BlockId,
        StatePayloadJson = wait.StatePayloadJson,
        SuspendedAtUtc = wait.SuspendedAtUtc,
        Wait = wait
    };
}
