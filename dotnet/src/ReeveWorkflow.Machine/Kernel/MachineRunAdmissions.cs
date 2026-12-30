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

    /// <summary>As <see cref="Of(MachineStep, MachineRunColumns)"/>, and when the first thing the run does is run a leaf that may run again after a crash, the image says that leaf is started. The transaction that gives the run its place then stores that too, and the kernel runs the leaf without a commit before it.
    /// Only for a host that hands the grant's snapshot to <see cref="MachineRunKernel.ActivateAsync(MachineRunSnapshot, CancellationToken)"/>: an activation that reads the row takes the leaf for one a crash interrupted and runs it as recovered.</summary>
    /// <param name="started">What <see cref="MachineCore.Start"/> answered.</param>
    /// <param name="program">The program the run was started with.</param>
    /// <param name="policy">The policy it was started with, from <see cref="MachineLeafRunner.PolicyFor"/>.</param>
    /// <param name="columns">The columns that are not in the image.</param>
    /// <exception cref="MachineKernelException"><see cref="MachineKernelRules.RunEndsAtStart"/>: the start's events are not the single run-started event the opening rebuilds.</exception>
    public static MachineRunAdmission Of(MachineStep started, MachineProgram program, MachineBlockPolicy policy, MachineRunColumns columns)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(policy);
        var admission = Of(started, columns);
        return MachineFirstLeaf.Started(program, policy, started.Image) is { } image
            ? admission with { Image = RunImageSerializer.Serialize(image).Utf8Json }
            : admission;
    }
}
