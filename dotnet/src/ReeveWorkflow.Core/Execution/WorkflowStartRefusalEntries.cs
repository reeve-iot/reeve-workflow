using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Core.Execution;

/// <summary>The log entries of a refused start, as the engine writes them on the ended row of a start it refused: one
/// for each finding or diagnostic, and one when whether a version compiles could not be answered, for a host that drives
/// runs itself and records its own refusals.</summary>
[Experimental("RWMACHINE001")]
public static class WorkflowStartRefusalEntries
{
    /// <summary>The entry of one finding of a host validator.</summary>
    /// <param name="executionId">The row the entry belongs to.</param>
    /// <param name="finding">The finding.</param>
    /// <param name="workflowId">The workflow that was asked to start.</param>
    /// <param name="workflowVersionId">The version the finding is about.</param>
    /// <param name="at">The instant of the refusal.</param>
    public static WorkflowExecutionLogEntry For(
        Guid executionId, WorkflowValidationFinding finding, Guid workflowId, Guid workflowVersionId, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(finding);
        return Of(executionId, finding.NodeId, $"{finding.Code}: {finding.Message}",
            JsonSerializer.Serialize(
                new WorkflowFindingLogData(finding.Code, finding.NodeId, finding.Port, finding.Parameter,
                    finding.CanvasPath?.Segments ?? [], workflowId, workflowVersionId),
                CoreJson.Web<WorkflowFindingLogData>()),
            at);
    }

    /// <summary>The entry of one diagnostic of a version that does not compile.</summary>
    /// <param name="executionId">The row the entry belongs to.</param>
    /// <param name="diagnostic">The diagnostic.</param>
    /// <param name="workflowId">The workflow whose version does not compile.</param>
    /// <param name="workflowVersionId">The version that does not compile.</param>
    /// <param name="at">The instant of the refusal.</param>
    public static WorkflowExecutionLogEntry For(
        Guid executionId, CompilationDiagnostic diagnostic, Guid workflowId, Guid workflowVersionId, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        return Of(executionId, diagnostic.NodeId, $"{diagnostic.RuleId}: {diagnostic.Message}",
            JsonSerializer.Serialize(
                new WorkflowDiagnosticLogData(diagnostic.RuleId, diagnostic.NodeId, diagnostic.PortName, diagnostic.CanvasPath,
                    diagnostic.BlockSource, workflowId, workflowVersionId),
                CoreJson.Web<WorkflowDiagnosticLogData>()),
            at);
    }

    /// <summary>The entry of a start refused because whether a version compiles could not be answered. It names the type
    /// of the fault and none of its message.</summary>
    /// <param name="executionId">The row the entry belongs to.</param>
    /// <param name="refusal">The refusal, with the fault as its inner exception.</param>
    /// <param name="at">The instant of the refusal.</param>
    public static WorkflowExecutionLogEntry For(
        Guid executionId, WorkflowCompilationUnansweredException refusal, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(refusal);
        return Of(executionId, null,
            $"{refusal.Message} The fault was a {refusal.InnerException!.GetType().FullName}; this host's log has it.",
            null, at);
    }

    private static WorkflowExecutionLogEntry Of(Guid executionId, string? nodeId, string message, string? data, DateTimeOffset at) =>
        new(Guid.NewGuid(), executionId, nodeId ?? string.Empty, string.Empty, LogEntryLevel.Error,
            WorkflowLogEntryRules.Cut(message), data, null, null, at);
}
