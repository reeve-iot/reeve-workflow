using ReeveWorkflow.Core.Hosting;

namespace ReeveWorkflow.Machine.Kernel;

internal static class MachineRunOpenings
{
    public static IReadOnlyList<MachineEvent> EventsOf(RunImage image) =>
    [
        new RunStarted(
            image.Clock.StartedAt, 1, image.ExecutionId, image.WorkflowId, image.RootVersionId, RunImageValues.TriggerIdOf(image), [.. image.StartChain],
            image.Clock.StartedAt, image.Clock.Deadline, null),
    ];

    public static MachineHistoryOptions OptionsOf(MachineRunRow row, int maxRecordedSteps, int maxPayloadValueBytes) =>
        new(row.OwnerUserId, row.AutomationId, row.StartKind, row.TraceMode, row.RecordLogEntries)
        {
            MaxRecordedSteps = maxRecordedSteps,
            MaxPayloadValueBytes = maxPayloadValueBytes,
        };

    public static MachineRunHistory Open(MachineRunSnapshot snapshot)
    {
        var image = RunImageSerializer.Deserialize(snapshot.Image);
        var projected = MachineHistoryProjection.Project(
            EventsOf(image), MachineHistoryCursor.Initial, new MachineHistoryOptions(snapshot.Row.OwnerUserId, snapshot.Row.AutomationId, snapshot.Row.StartKind, snapshot.Row.TraceMode, snapshot.Row.RecordLogEntries));
        return new MachineRunHistory(projected.Batch, projected.Cursor.ToJson());
    }
}
