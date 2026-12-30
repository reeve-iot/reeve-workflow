using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Core.Hosting;

/// <summary>The settings a workflow's places are decided by.</summary>
/// <param name="Mode">The workflow's mode.</param>
/// <param name="MaxConcurrentRuns">The places in Parallel and Queued.</param>
/// <param name="MaxQueuedRuns">The runs that may wait in Queued.</param>
/// <param name="OverflowBehavior">What becomes of a start that finds no place and no room in the queue.</param>
public sealed record MachineRunBudgetSettings(WorkflowMode Mode, int MaxConcurrentRuns, int MaxQueuedRuns, WorkflowOverflowBehavior OverflowBehavior);

/// <summary>What a store last knew about the places of one workflow. The caller hands it to its next start, which then needs no read when a place is free. The store verifies it: a book that is out of date gives no place, and the start is decided from what is stored.</summary>
/// <remarks>A book serves one call. Pass it to one <see cref="IMachineRunStore.StartAsync(MachineRunAdmission, DateTimeOffset, Func{MachineRunSnapshot, MachineRunHistory}, MachineWorkflowBook, CancellationToken)"/> and use only the book that call answers afterwards: the store cannot tell two starts under one book apart.
/// It may name runs that gave their place back since, and it never misses one that holds a place or waits for one.</remarks>
/// <param name="Id">The stamp of the book. The store replaces the workflow's stamp whenever it gives out a place without a book, which makes every earlier book out of date.</param>
/// <param name="Settings">The settings the places are decided by.</param>
/// <param name="Runs">The runs that hold a place, wait for one or are not decided yet.</param>
public sealed record MachineWorkflowBook(Guid Id, MachineRunBudgetSettings Settings, IReadOnlyList<MachineRunRow> Runs)
{
    internal bool AnyWaiting => Runs.Any(run => run.State is MachineRunState.Queued or MachineRunState.RestartPending);

    internal MachineWorkflowBook With(MachineRunRow run) =>
        this with { Runs = [.. Runs.Where(known => known.ExecutionId != run.ExecutionId), run] };

    internal MachineWorkflowBook Without(Guid executionId, long releasedRevision) =>
        this with { Runs = [.. Runs.Where(known => known.ExecutionId != executionId || known.Revision > releasedRevision)] };
}
