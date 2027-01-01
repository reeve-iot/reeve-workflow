namespace ReeveWorkflow.Core.Hosting;

/// <summary>The row each machine run keeps: its state machine, its image and its place in the workflow's budget. Every change is one
/// transaction that also writes the run's history and wait index; the database serialises the budget of a workflow across processes.</summary>
public interface IMachineRunStore
{
    /// <summary>Starts a run in one transaction: decides it against the workflow's budget and stores it as the decision says, with <see cref="MachineRunAdmission.PinnedVersions"/>. A refused start stores nothing, and the row of its <see cref="MachineRunDecision.Refused"/> was never stored.
    /// <paramref name="opening"/> is called as in <see cref="PromoteAsync"/>, with a snapshot whose row has no admission order yet. A start that finds a place free in a <paramref name="book"/> that is still current, where nobody waits, may be granted without a read; any other start, and one without a book, is decided from what is stored.
    /// After <see cref="MachineRunDecision.Queued"/> or <see cref="MachineRunDecision.RestartPending"/> without a <see cref="MachineRunDecision.Book"/> the caller promotes once, because a place may have been given back before the run was there to take it.</summary>
    /// <remarks>A store that keeps no book ignores <paramref name="book"/> and answers none. A store that wraps another forwards it, or every start reads.</remarks>
    /// <param name="admission">The run to start.</param>
    /// <param name="now">The instant of the start.</param>
    /// <param name="opening">Opens the history of the run when it is granted. It is a pure function; if it throws, nothing is stored and the exception propagates.</param>
    /// <param name="book">What the last answer about the workflow's places carried, or null. An exception leaves the caller without a book.</param>
    /// <param name="cancellationToken">Cancels the start before its commit is sent.</param>
    /// <exception cref="MachineRunStoreException"><see cref="MachineRunStoreRules.PinsInvalid"/>, <see cref="MachineRunStoreRules.RunExists"/> or <see cref="MachineRunStoreRules.WorkflowMissing"/>; nothing was written. <see cref="MachineRunStoreRules.StartUnconfirmed"/>: the run may be stored. Every other exception, of any type, means that nothing was stored, so a store throws this one once its commit may have been stored, a cancellation included.</exception>
    Task<MachineRunDecision> StartAsync(
        MachineRunAdmission admission, DateTimeOffset now, Func<MachineRunSnapshot, MachineRunHistory> opening, MachineWorkflowBook? book = null,
        CancellationToken cancellationToken = default);

    /// <summary>Grants the places a workflow has free to its queued and restart-pending runs in admission order, calling <paramref name="opening"/> with the snapshot of each run it grants and staging the returned history in the grant's transaction; if it throws, the transaction rolls back and the exception propagates.</summary>
    Task<MachineRunPromotion> PromoteAsync(
        Guid workflowId, DateTimeOffset now, Func<MachineRunSnapshot, MachineRunHistory> opening, CancellationToken cancellationToken = default);

    /// <summary>Moves a run on, writing its image, the wait index and the history in one transaction.</summary>
    /// <exception cref="MachineRunStoreException"><see cref="MachineRunStoreRules.WaitKeysInvalid"/> or <see cref="MachineRunStoreRules.TransitionInvalid"/>; nothing was written.</exception>
    Task<MachineRunCommitResult> CommitAsync(MachineRunCommit commit, CancellationToken cancellationToken = default);

    /// <summary>Finishes a run that holds no place as cancelled, without history.</summary>
    Task<MachineRunCancellation> CancelPendingAsync(Guid executionId, DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>Reads a run's row with its image and history cursor, or null.</summary>
    Task<MachineRunSnapshot?> FindAsync(Guid executionId, CancellationToken cancellationToken = default);

    /// <summary>Lists the rows that are not finished in admission order; null <paramref name="workflowId"/> lists every workflow's.</summary>
    Task<IReadOnlyList<MachineRunRow>> ListUnfinishedAsync(Guid? workflowId, CancellationToken cancellationToken = default);

    /// <summary>Reads one page of the rows that match <paramref name="query"/>, finished runs included, the latest admitted first. The default throws, so a store of a host's own, or one that wraps another store, implements or forwards it.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The page is below 1, the page size is outside 1 to <see cref="MachineRunQuery.MaxPageSize"/>, or the page lies past the last row a store can address. Nothing was read.</exception>
    /// <exception cref="NotSupportedException">The store does not implement this member.</exception>
    Task<MachineRunPage> ListAsync(MachineRunQuery query, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException(
            $"{GetType().Name} does not list machine runs. Implement IMachineRunStore.ListAsync in it, or forward the call to the store it wraps.");

    /// <summary>Finds the unfinished runs that pin any of <paramref name="versionIds"/> or any version of the workflows <paramref name="workflowIds"/>, one entry per pinned version, in admission order. A null or empty list matches nothing; when both match nothing the answer is empty. A finished run, a refused one and a stood-aside one pin nothing.</summary>
    Task<IReadOnlyList<MachineRunPinned>> FindPinnedAsync(
        IReadOnlyCollection<Guid>? versionIds, IReadOnlyCollection<Guid>? workflowIds, CancellationToken cancellationToken = default);

    /// <summary>Finds the parked runs waiting on any of <paramref name="keys"/>.</summary>
    Task<IReadOnlyList<MachineRunWaiter>> FindWaitersAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken = default);
}
