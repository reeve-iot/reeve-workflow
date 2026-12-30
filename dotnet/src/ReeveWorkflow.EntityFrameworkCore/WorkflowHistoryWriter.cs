using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.EntityFrameworkCore;

/// <summary>Stages what one commit of a run adds to its history on the caller's context: the run's row, its steps and its log entries.
/// The writer saves and commits nothing. The caller owns the transaction, saves the context in it together with the run state the history belongs to, and
/// commits; a rolled back transaction leaves no history.</summary>
public static class WorkflowHistoryWriter
{
    /// <summary>Adds <paramref name="batch"/> to the change tracker of <paramref name="db"/>.</summary>
    /// <exception cref="WorkflowHistoryWriteException"><see cref="WorkflowHistoryWriteRules.BatchInconsistent"/>: the row the batch opens, or a step or an entry in it,
    /// belongs to another run than <see cref="WorkflowHistoryBatch.RunId"/>; nothing was touched. <see cref="WorkflowHistoryWriteRules.TransactionRequired"/>: the context has no open transaction;
    /// nothing was touched. <see cref="WorkflowHistoryWriteRules.RunMissing"/>: the batch adds to or changes a row that does not exist.
    /// <see cref="WorkflowHistoryWriteRules.RunNotRunning"/>: the batch adds to or changes a row that is no longer running.</exception>
    public static async Task StageAsync(WorkflowDbContext db, WorkflowHistoryBatch batch, CancellationToken cancellationToken = default)
    {
        RefuseUnusable(db, batch);
        if (WritesToAnOpenRow(batch))
            Change(await LoadRunningAsync(db, batch.RunId, cancellationToken).ConfigureAwait(false), batch);
        Add(db, batch);
    }

    internal static bool WritesToAnOpenRow(WorkflowHistoryBatch batch) =>
        batch.Opened is null && (batch.Attempt is not null || batch.Ending is not null || batch.Steps.Count > 0 || batch.Entries.Count > 0);

    internal static async Task StageOnRowKnownToRunAsync(WorkflowDbContext db, WorkflowHistoryBatch batch, CancellationToken cancellationToken)
    {
        RefuseUnusable(db, batch);
        if (WritesToAnOpenRow(batch) && (batch.Attempt is not null || batch.Ending is not null)
            && await db.WorkflowExecutionLogs.Where(log => log.Id == batch.RunId && log.Status == WorkflowExecutionStatus.Running)
                .ExecuteUpdateAsync(set => Change(set, batch), cancellationToken).ConfigureAwait(false) == 0)
            await RefuseUnlessRunningAsync(db, batch.RunId, cancellationToken).ConfigureAwait(false);
        Add(db, batch);
    }

    internal static Task RefuseUnlessRunningAsync(WorkflowDbContext db, Guid runId, CancellationToken cancellationToken) =>
        LoadRunningAsync(db, runId, cancellationToken);

    private static void RefuseUnusable(WorkflowDbContext db, WorkflowHistoryBatch batch)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(batch);
        if (batch.Opened is { } row && row.Id != batch.RunId
            || batch.Steps.Any(step => step.ExecutionLogId != batch.RunId)
            || batch.Entries.Any(entry => entry.ExecutionLogId != batch.RunId))
            throw new WorkflowHistoryWriteException(WorkflowHistoryWriteRules.BatchInconsistent,
                $"The batch is for run {batch.RunId}, and its row, a step or a log entry belongs to another run. A batch comes from one projection of one run's events; "
                + "do not mix the batches of two runs, and do not edit one.");
        if (db.Database.CurrentTransaction is null)
            throw new WorkflowHistoryWriteException(WorkflowHistoryWriteRules.TransactionRequired,
                "The history of a run is written inside the transaction that holds its run state, and this context has none open. "
                + "Open one with Database.BeginTransaction, write the run state and the history, save, and commit.");
    }

    private static void Add(WorkflowDbContext db, WorkflowHistoryBatch batch)
    {
        if (batch.Opened is { } opened)
        {
            db.WorkflowExecutionLogs.Add(opened);
            Change(opened, batch);
        }

        db.WorkflowExecutionSteps.AddRange(batch.Steps);
        db.WorkflowExecutionLogEntries.AddRange(batch.Entries);
    }

    private static void Change(WorkflowExecutionLog log, WorkflowHistoryBatch batch)
    {
        if (batch.Attempt is { } attempt)
            log.MoveToAttempt(attempt);
        if (batch.Ending is { } ending)
            log.Complete(ending.Status, ending.CompletedAtUtc, ending.ErrorMessage, ending.OutputsJson);
    }

    private static void Change(UpdateSettersBuilder<WorkflowExecutionLog> set, WorkflowHistoryBatch batch)
    {
        if (batch.Attempt is { } attempt)
            set.SetProperty(log => log.AttemptNumber, attempt);
        if (batch.Ending is not { } ending)
            return;
        set.SetProperty(log => log.Status, ending.Status)
            .SetProperty(log => log.CompletedAtUtc, ending.CompletedAtUtc)
            .SetProperty(log => log.ErrorMessage, ending.ErrorMessage);
        if (ending.OutputsJson is { } outputs)
            set.SetProperty(log => log.OutputsJson, outputs);
    }

    private static async Task<WorkflowExecutionLog> LoadRunningAsync(WorkflowDbContext db, Guid runId, CancellationToken cancellationToken)
    {
        var log = await db.WorkflowExecutionLogs.FindAsync([runId], cancellationToken).ConfigureAwait(false)
            ?? throw new WorkflowHistoryWriteException(WorkflowHistoryWriteRules.RunMissing,
                $"The history of run {runId} writes to its row, and the row does not exist. The batch that opens a run must be saved before a later one; end the run instead of writing its history.");
        return log.Status == WorkflowExecutionStatus.Running
            ? log
            : throw new WorkflowHistoryWriteException(WorkflowHistoryWriteRules.RunNotRunning,
                $"The history of run {runId} writes to its row, and the row is {log.Status}: something else ended it. End the run instead of writing its history.");
    }
}
