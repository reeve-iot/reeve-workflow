using System.Diagnostics.CodeAnalysis;

namespace ReeveWorkflow.EntityFrameworkCore;

/// <summary>The snake_case codes of the refusals of <see cref="WorkflowHistoryWriter"/>.</summary>
[Experimental("RWMACHINE001")]
public static class WorkflowHistoryWriteRules
{
    /// <summary>The row the batch opens, or a step or a log entry in it, belongs to another run than the batch names. A batch built by the projection never does; refused before anything is staged.</summary>
    public const string BatchInconsistent = "history_writer_batch_inconsistent";

    /// <summary>The context has no open transaction, so the history would not commit or roll back with the run state it belongs to. Open one with
    /// <c>Database.BeginTransaction</c> or hand the context the connection's with <c>Database.UseTransaction</c>, write, save, and commit.</summary>
    public const string TransactionRequired = "history_writer_transaction_required";

    /// <summary>The batch writes to the row of a run that has no row. The batch that opens a run comes first and must have been saved by the transaction
    /// that holds this one, or the history of the run is out of order; end the run by name instead of writing the rest.</summary>
    public const string RunMissing = "history_writer_run_missing";

    /// <summary>The batch writes to the row of a run that is no longer running: something else ended it (a retention sweep, an operator).</summary>
    public const string RunNotRunning = "history_writer_run_not_running";
}

/// <summary>A refusal of <see cref="WorkflowHistoryWriter"/>; <see cref="Code"/> is one of <see cref="WorkflowHistoryWriteRules"/>.</summary>
[Experimental("RWMACHINE001")]
public sealed class WorkflowHistoryWriteException(string code, string message) : Exception(message)
{
    /// <summary>The refusal's code.</summary>
    public string Code { get; } = code;
}
