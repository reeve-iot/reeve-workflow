namespace ReeveWorkflow.Core.Hosting;

/// <summary>What <see cref="IMachineRunStore.StartAsync(MachineRunAdmission, DateTimeOffset, Func{MachineRunSnapshot, MachineRunHistory}, CancellationToken)"/> did with a start, or <see cref="IMachineRunStore.DecideAsync"/> with a run that was admitted before.</summary>
public abstract record MachineRunDecision
{
    private MachineRunDecision()
    {
    }

    /// <summary>The workflow's book after the decision, for the caller's next start; null when the store keeps none.</summary>
    public MachineWorkflowBook? Book { get; init; }

    /// <summary>The run holds a place and is <see cref="MachineRunState.Running"/>; its history is opened. <paramref name="StoodAside"/> are the Restart starts deleted for it, in their last state.</summary>
    public sealed record Granted(MachineRunRow Row, IReadOnlyList<MachineRunRow> StoodAside) : MachineRunDecision;

    /// <summary>The run waits in the queue.</summary>
    public sealed record Queued(MachineRunRow Row) : MachineRunDecision;

    /// <summary>The run waits for <paramref name="Superseding"/>, the runs holding places, which the caller cancels. <paramref name="StoodAside"/> are the Restart starts deleted for it.</summary>
    public sealed record RestartPending(MachineRunRow Row, IReadOnlyList<Guid> Superseding, IReadOnlyList<MachineRunRow> StoodAside) : MachineRunDecision;

    /// <summary>The start was refused and has no row; <paramref name="Row"/> is what it would have been, for the caller's audit.</summary>
    public sealed record Refused(MachineRunRow Row, MachineRunRefusal Refusal, string Reason) : MachineRunDecision;

    /// <summary>The run was not <see cref="MachineRunState.Admitted"/>; nothing changed. A store that decides a start in the transaction that stores it never answers it to a start.</summary>
    public sealed record AlreadyDecided(MachineRunRow Row) : MachineRunDecision;

    /// <summary>There is no such run. A store that decides a start in the transaction that stores it never answers it to a start.</summary>
    public sealed record Missing : MachineRunDecision;
}

/// <summary>A run <see cref="IMachineRunStore.PromoteAsync"/> granted a place.</summary>
/// <param name="Row">The run's row after the grant.</param>
/// <param name="From">The state the run waited in, read under the lock the grant was made under: <see cref="MachineRunState.Queued"/> or <see cref="MachineRunState.RestartPending"/>.</param>
public sealed record MachineRunGranted(MachineRunRow Row, MachineRunState From);

/// <summary>What <see cref="IMachineRunStore.PromoteAsync"/> did: the runs it granted a place, and the Restart starts it deleted because a newer one superseded them.</summary>
/// <param name="Granted">The granted runs in admission order.</param>
/// <param name="StoodAside">The deleted Restart starts in their last state.</param>
public sealed record MachineRunPromotion(IReadOnlyList<MachineRunGranted> Granted, IReadOnlyList<MachineRunRow> StoodAside)
{
    /// <summary>The workflow's book after the promotion, for the caller's next start; null when the store keeps none or the workflow does not exist.</summary>
    public MachineWorkflowBook? Book { get; init; }
}

/// <summary>What <see cref="IMachineRunStore.CommitAsync"/> did.</summary>
public abstract record MachineRunCommitResult
{
    private MachineRunCommitResult()
    {
    }

    /// <summary>The commit was written. <paramref name="PlaceReleased"/> is true when the run gave a place back: the caller then promotes the workflow.</summary>
    public sealed record Committed(MachineRunRow Row, bool PlaceReleased) : MachineRunCommitResult;

    /// <summary>A wake that may not take a place now; nothing was written and the run stays parked.</summary>
    public sealed record PlaceTaken(MachineRunRow Current) : MachineRunCommitResult;

    /// <summary>The stored revision is not the expected one; nothing was written.</summary>
    public sealed record Conflict(MachineRunRow Current) : MachineRunCommitResult;

    /// <summary>There is no such run.</summary>
    public sealed record Missing : MachineRunCommitResult;
}

/// <summary>What <see cref="IMachineRunStore.CancelPendingAsync"/> did.</summary>
public abstract record MachineRunCancellation
{
    private MachineRunCancellation()
    {
    }

    /// <summary>A run that held no place is now <see cref="MachineRunState.Finished"/> as cancelled; no history was written.</summary>
    public sealed record Cancelled(MachineRunRow Row) : MachineRunCancellation;

    /// <summary>The run was granted a place or finished already; nothing changed.</summary>
    public sealed record NotPending(MachineRunRow Row) : MachineRunCancellation;

    /// <summary>There is no such run.</summary>
    public sealed record Missing : MachineRunCancellation;
}
