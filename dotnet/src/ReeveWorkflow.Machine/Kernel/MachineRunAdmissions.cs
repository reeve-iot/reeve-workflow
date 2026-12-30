using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine.Kernel;

/// <summary>The columns of a run's row that are not in its image: who owns it, what started it and how it is traced.</summary>
public sealed record MachineRunColumns(Guid OwnerUserId, Guid? AutomationId, WorkflowStartKind StartKind, WorkflowTraceMode TraceMode, bool RecordLogEntries);

/// <summary>Turns the runs that <see cref="MachineCore.Start"/> began into what the store takes.</summary>
public static class MachineRunAdmissions
{
    /// <summary>Stores the run <paramref name="started"/> began as an admitted row, which the next <see cref="MachineWorkflowKernel.ReconcileAsync"/> decides. <see cref="MachineWorkflowKernel.StartAsync"/> stores and decides it in one transaction and is what a driver calls.</summary>
    /// <exception cref="MachineKernelException"><see cref="MachineKernelRules.RunEndsAtStart"/>: the start's events are not the single run-started event the opening rebuilds.</exception>
    public static async Task AdmitAsync(IMachineRunStore store, MachineStep started, MachineRunColumns columns, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        await store.AdmitAsync(Of(started, columns), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Builds what <see cref="MachineWorkflowKernel.StartAsync"/> takes from the run <paramref name="started"/> began: the serialized image, an initial history cursor, the columns and the versions the image pins. It is plain data, so a host may hand it to the process that decides the workflow's places.</summary>
    /// <exception cref="MachineKernelException"><see cref="MachineKernelRules.RunEndsAtStart"/>: the start's events are not the single run-started event the opening rebuilds.</exception>
    public static MachineRunAdmission Of(MachineStep started, MachineRunColumns columns)
    {
        ArgumentNullException.ThrowIfNull(started);
        ArgumentNullException.ThrowIfNull(columns);
        var image = started.Image;
        if (!started.Events.SequenceEqual(MachineRunOpenings.EventsOf(image)))
            throw new MachineKernelException(MachineKernelRules.RunEndsAtStart,
                $"The start of run {image.ExecutionId} emitted events beyond its run-started event, so its history cannot be opened from the image. Answer such a start at the front door instead of admitting it.");
        return new MachineRunAdmission(
            image.ExecutionId, image.WorkflowId, RunImageSerializer.Serialize(image).Utf8Json, MachineHistoryCursor.Initial.ToJson(),
            columns.OwnerUserId, columns.AutomationId, columns.StartKind, columns.TraceMode, columns.RecordLogEntries, image.Clock.StartedAt,
            [.. image.PinnedVersions.Select(pin => new MachineRunPin(pin.WorkflowId, pin.VersionId))]);
    }
}
