using System.Diagnostics.CodeAnalysis;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine.Kernel;

/// <summary>The columns of a run's row that are not in its image: who owns it, what started it and how it is traced.</summary>
[Experimental("RWMACHINE001")]
public sealed record MachineRunColumns(Guid OwnerUserId, Guid? AutomationId, WorkflowStartKind StartKind, WorkflowTraceMode TraceMode, bool RecordLogEntries);

/// <summary>Admits the runs that <see cref="MachineCore.Start"/> began.</summary>
[Experimental("RWMACHINE001")]
public static class MachineRunAdmissions
{
    /// <summary>Stores the run <paramref name="started"/> began as an admitted row. Its history opens later, when <see cref="MachineWorkflowKernel.ReconcileAsync"/> grants the run a place, and is rebuilt from the image then.</summary>
    /// <exception cref="MachineKernelException"><see cref="MachineKernelRules.RunEndsAtStart"/>: the start's events are not the single run-started event the opening rebuilds.</exception>
    public static async Task AdmitAsync(IMachineRunStore store, MachineStep started, MachineRunColumns columns, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(started);
        ArgumentNullException.ThrowIfNull(columns);
        var image = started.Image;
        if (!started.Events.SequenceEqual(MachineRunOpenings.EventsOf(image)))
            throw new MachineKernelException(MachineKernelRules.RunEndsAtStart,
                $"The start of run {image.ExecutionId} emitted events beyond its run-started event, so its history cannot be opened from the image. Answer such a start at the front door instead of admitting it.");
        await store.AdmitAsync(
            new MachineRunAdmission(
                image.ExecutionId, image.WorkflowId, RunImageSerializer.Serialize(image).Utf8Json, MachineHistoryCursor.Initial.ToJson(),
                columns.OwnerUserId, columns.AutomationId, columns.StartKind, columns.TraceMode, columns.RecordLogEntries, image.Clock.StartedAt,
                [.. image.PinnedVersions.Select(pin => new MachineRunPin(pin.WorkflowId, pin.VersionId))]),
            cancellationToken).ConfigureAwait(false);
    }
}
