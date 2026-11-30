namespace ReeveWorkflow.Debug;

/// <summary>The debug session operations a user drives, limited to the sessions that user owns. A session another
/// user owns is answered exactly as one that does not exist: null, an empty list, false or
/// <see cref="WorkflowDebugCommandOutcome.NotFound"/>, and nothing is done to it.</summary>
/// <remarks>Obtained from <see cref="IWorkflowDebugSessionService.ForOwner"/>. The ownership read and the operation are
/// two calls: a session's owner never changes, so nothing can slip between them.</remarks>
public sealed class WorkflowOwnedDebugSessions
{
    private readonly IWorkflowDebugSessionService sessions;

    /// <param name="sessions">The unscoped service.</param>
    /// <param name="ownerUserId">The user whose sessions this view reaches.</param>
    public WorkflowOwnedDebugSessions(IWorkflowDebugSessionService sessions, Guid ownerUserId)
    {
        this.sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        OwnerUserId = ownerUserId;
    }

    /// <summary>The user whose sessions this view reaches.</summary>
    public Guid OwnerUserId { get; }

    /// <summary>The session, or null when it does not exist or another user owns it.</summary>
    public async Task<WorkflowDebugSessionResponse?> GetAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        var session = await sessions.GetAsync(sessionId, cancellationToken).ConfigureAwait(false);
        return session?.OwnerUserId == OwnerUserId ? session : null;
    }

    /// <summary>Whether the session exists and this user owns it.</summary>
    public async Task<bool> OwnsAsync(Guid sessionId, CancellationToken cancellationToken = default) =>
        await GetAsync(sessionId, cancellationToken).ConfigureAwait(false) is not null;

    /// <summary>The session's snapshots; empty when it does not exist or another user owns it.</summary>
    public async Task<IReadOnlyList<WorkflowDebugSnapshotResponse>> GetSnapshotsAsync(
        Guid sessionId, CancellationToken cancellationToken = default) =>
        await OwnsAsync(sessionId, cancellationToken).ConfigureAwait(false)
            ? await sessions.GetSnapshotsAsync(sessionId, cancellationToken).ConfigureAwait(false)
            : [];

    /// <summary>Replaces the session's breakpoints. False, with nothing changed, when it does not exist or another user
    /// owns it.</summary>
    public async Task<bool> SetBreakpointsAsync(
        Guid sessionId, IReadOnlyList<string> nodeIds, CancellationToken cancellationToken = default)
    {
        if (!await OwnsAsync(sessionId, cancellationToken).ConfigureAwait(false))
            return false;
        await sessions.SetBreakpointsAsync(sessionId, nodeIds, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc cref="IWorkflowDebugSessionService.StepAsync"/>
    public Task<WorkflowDebugCommandResult> StepAsync(Guid sessionId) =>
        IfOwnedAsync(sessionId, () => sessions.StepAsync(sessionId));

    /// <inheritdoc cref="IWorkflowDebugSessionService.StepIntoAsync"/>
    public Task<WorkflowDebugCommandResult> StepIntoAsync(Guid sessionId) =>
        IfOwnedAsync(sessionId, () => sessions.StepIntoAsync(sessionId));

    /// <inheritdoc cref="IWorkflowDebugSessionService.StepOverAsync"/>
    public Task<WorkflowDebugCommandResult> StepOverAsync(Guid sessionId) =>
        IfOwnedAsync(sessionId, () => sessions.StepOverAsync(sessionId));

    /// <summary>Resumes the session's run, audited as this user.</summary>
    public Task<WorkflowDebugCommandResult> ResumeAsync(Guid sessionId) =>
        IfOwnedAsync(sessionId, () => sessions.ResumeAsync(sessionId, OwnerUserId));

    /// <summary>Kills the session's run, audited as this user.</summary>
    public Task<WorkflowDebugCommandResult> KillAsync(Guid sessionId, string? reason = null) =>
        IfOwnedAsync(sessionId, () => sessions.KillAsync(sessionId, OwnerUserId, reason));

    /// <inheritdoc cref="IWorkflowDebugSessionService.DeleteAsync"/>
    public Task<WorkflowDebugCommandResult> DeleteAsync(
        Guid sessionId, bool force = false, CancellationToken cancellationToken = default) =>
        IfOwnedAsync(sessionId, () => sessions.DeleteAsync(sessionId, force, cancellationToken), cancellationToken);

    private async Task<WorkflowDebugCommandResult> IfOwnedAsync(
        Guid sessionId, Func<Task<WorkflowDebugCommandResult>> command, CancellationToken cancellationToken = default) =>
        await OwnsAsync(sessionId, cancellationToken).ConfigureAwait(false)
            ? await command().ConfigureAwait(false)
            : new WorkflowDebugCommandResult(WorkflowDebugCommandOutcome.NotFound);
}
