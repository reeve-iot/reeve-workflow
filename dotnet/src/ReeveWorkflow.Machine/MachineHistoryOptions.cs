using System.Diagnostics.CodeAnalysis;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine;

/// <summary>What the history of a run records and what the events do not say. The caller holds it for the run and hands the same value to every commit.</summary>
/// <param name="OwnerUserId">The user the run belongs to; written on the run's row.</param>
/// <param name="AutomationId">The automation that fired the run, when a fire named one.</param>
/// <param name="StartKind">The door the start came in by.</param>
/// <param name="TraceMode">What a step records, as the 1.x executor's trace mode does: <see cref="WorkflowTraceMode.None"/> records only a step that carries an error, and only <see cref="WorkflowTraceMode.Full"/> records a step's inputs and outputs.</param>
/// <param name="RecordLogEntries">Whether the node log entries are recorded, as the 1.x run's observation says. The 1.x executor records no entry of a run once it has parked on anything but a durable sleep, and neither does the projection.</param>
[Experimental("RWMACHINE001")]
public sealed record MachineHistoryOptions(
    Guid? OwnerUserId, Guid? AutomationId, WorkflowStartKind StartKind, WorkflowTraceMode TraceMode, bool RecordLogEntries)
{
    /// <summary>The most steps, and the most node log entries, one segment of a run records, as <see cref="ReeveWorkflow.Core.Execution.WorkflowGraphExecutorOptions.MaxRecordedSteps"/> says; a step or entry carrying an error is recorded up to twice that. A segment begins at every attempt and when a wait that parks the run ends; a durable sleep does not begin one.</summary>
    public int MaxRecordedSteps { get; init; } = 10_000;

    /// <summary>The length at which a step's output value is cut, as <see cref="ReeveWorkflow.Core.Execution.WorkflowGraphExecutorOptions.MaxPayloadValueBytes"/> says. A step's inputs were cut when the event was built and are never cut again.</summary>
    public int MaxPayloadValueBytes { get; init; } = 8 * 1024;
}
