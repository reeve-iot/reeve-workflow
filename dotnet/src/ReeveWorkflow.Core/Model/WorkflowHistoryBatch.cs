using System.Diagnostics.CodeAnalysis;

namespace ReeveWorkflow.Core.Model;

/// <summary>How a run's row ends: what <see cref="WorkflowExecutionLog.Complete"/> takes.</summary>
/// <param name="Status">The status the run ended with.</param>
/// <param name="CompletedAtUtc">When it ended.</param>
/// <param name="ErrorMessage">Why it did not succeed, or null.</param>
/// <param name="OutputsJson">The run's outputs as the 1.x executor writes them, or null.</param>
[Experimental("RWMACHINE001")]
public sealed record WorkflowHistoryEnding(
    WorkflowExecutionStatus Status, DateTimeOffset CompletedAtUtc, string? ErrorMessage, string? OutputsJson);

/// <summary>What one commit of a run adds to its history: the row to open or the change to the row it already has, and the steps
/// and log entries under it. The row of a run that was opened earlier is changed only by <see cref="Attempt"/> and
/// <see cref="Ending"/>; <see cref="Opened"/> is null then.</summary>
/// <param name="RunId">The run's row id.</param>
/// <param name="Opened">The row to add, or null when the run's row exists.</param>
/// <param name="Attempt">The attempt number the row moves to, or null when it stays.</param>
/// <param name="Ending">How the row ends, or null when it stays running.</param>
/// <param name="Steps">The steps to add, in the order they happened.</param>
/// <param name="Entries">The log entries to add, in the order they happened.</param>
[Experimental("RWMACHINE001")]
public sealed record WorkflowHistoryBatch(
    Guid RunId, WorkflowExecutionLog? Opened, int? Attempt, WorkflowHistoryEnding? Ending,
    IReadOnlyList<WorkflowExecutionStep> Steps, IReadOnlyList<WorkflowExecutionLogEntry> Entries);
