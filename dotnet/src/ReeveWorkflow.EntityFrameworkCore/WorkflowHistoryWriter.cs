#pragma warning disable RWMACHINE001

using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.EntityFrameworkCore;

/// <summary>Stages what one commit of a run adds to its history on the caller's context: the run's row, its steps and its log entries.
/// The writer saves and commits nothing. The caller owns the transaction, saves the context in it together with the run state the history belongs to, and
/// commits; a rolled back transaction leaves no history.</summary>
[Experimental("RWMACHINE001")]
public static class WorkflowHistoryWriter
{
    /// <summary>Adds <paramref name="batch"/> to the change tracker of <paramref name="db"/>.</summary>
    /// <exception cref="WorkflowHistoryWriteException"><see cref="WorkflowHistoryWriteRules.BatchInconsistent"/>: the row the batch opens, or a step or an entry in it,
    /// belongs to another run than <see cref="WorkflowHistoryBatch.RunId"/>; nothing was touched. <see cref="WorkflowHistoryWriteRules.TransactionRequired"/>: the context has no open transaction;
    /// nothing was touched. <see cref="WorkflowHistoryWriteRules.RunMissing"/>: the batch adds to or changes a row that does not exist.
    /// <see cref="WorkflowHistoryWriteRules.RunNotRunning"/>: the batch adds to or changes a row that is no longer running.</exception>
    public static async Task StageAsync(WorkflowDbContext db, WorkflowHistoryBatch batch, CancellationToken cancellationToken = default)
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

        if (batch.Opened is { } opened)
        {
            db.WorkflowExecutionLogs.Add(opened);
            Change(opened, batch);
        }
        else if (!IsEmpty(batch))
        {
            Change(await LoadRunningAsync(db, batch.RunId, cancellationToken).ConfigureAwait(false), batch);
        }

        db.WorkflowExecutionSteps.AddRange(batch.Steps);
        db.WorkflowExecutionLogEntries.AddRange(batch.Entries);
    }

    private static bool IsEmpty(WorkflowHistoryBatch batch) =>
        batch.Attempt is null && batch.Ending is null && batch.Steps.Count == 0 && batch.Entries.Count == 0;

    private static void Change(WorkflowExecutionLog log, WorkflowHistoryBatch batch)
    {
        if (batch.Attempt is { } attempt)
            log.MoveToAttempt(attempt);
        if (batch.Ending is { } ending)
            log.Complete(ending.Status, ending.CompletedAtUtc, ending.ErrorMessage, ending.OutputsJson);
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
