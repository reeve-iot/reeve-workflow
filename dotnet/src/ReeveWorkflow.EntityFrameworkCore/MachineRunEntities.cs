using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.EntityFrameworkCore;

internal sealed class MachineRunEntity
{
    public Guid ExecutionId { get; set; }

    public Guid WorkflowId { get; set; }

    public MachineRunState State { get; set; }

    public MachineRunParkedKind? ParkedKind { get; set; }

    public MachineRunOutcome? Outcome { get; set; }

    public long Revision { get; set; }

    public long WaitSequence { get; set; }

    public long AdmissionOrder { get; set; }

    public byte[] Image { get; set; } = [];

    public string HistoryCursor { get; set; } = "";

    public Guid OwnerUserId { get; set; }

    public Guid? AutomationId { get; set; }

    public WorkflowStartKind StartKind { get; set; }

    public WorkflowTraceMode TraceMode { get; set; }

    public bool RecordLogEntries { get; set; }

    public DateTimeOffset AdmittedAt { get; set; }

    public DateTimeOffset? GrantedAt { get; set; }

    public DateTimeOffset? FinishedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public Guid? RootVersionId { get; set; }

    public bool ImageScrubbed { get; set; }

    public MachineRunRow ToRow() => new(
        ExecutionId, WorkflowId, State, ParkedKind, Outcome, Revision, WaitSequence, AdmissionOrder,
        OwnerUserId, AutomationId, StartKind, TraceMode, RecordLogEntries, AdmittedAt, GrantedAt, FinishedAt)
    {
        UpdatedAt = UpdatedAt,
        RootVersionId = RootVersionId,
    };

    public MachineRunSnapshot ToSnapshot() => new(ToRow(), Image, HistoryCursor);

    public MachineRunBudgetRow ToBudgetRow() => new(ExecutionId, State, ParkedKind, AdmissionOrder);
}

internal sealed class MachineRunBudgetEntity
{
    public Guid WorkflowId { get; set; }
}

internal sealed class MachineRunWaitEntity
{
    public Guid ExecutionId { get; set; }

    public long WaitSequence { get; set; }

    public string Key { get; set; } = "";
}

internal sealed class MachineRunPinEntity
{
    public Guid ExecutionId { get; set; }

    public Guid WorkflowId { get; set; }

    public Guid VersionId { get; set; }
}

internal static class MachineRunColumns
{
    public const string IdentityAlways = "ReeveWorkflow:IdentityAlways";
}
