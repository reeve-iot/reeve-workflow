using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Core.Execution;

/// <summary>The one question admission and every re-entry ask before a version that holds a privileged block runs:
/// does the workflow's owner still hold <see cref="WorkflowCapabilities.Scripting"/>?</summary>
/// <remarks>Asked at admission and again whenever a parked or recovering run is re-entered, so a capability revoked
/// while a run waits takes effect before any of its blocks runs again. A denial is audited as
/// <see cref="WorkflowAuditEventKinds.ScriptingDenied"/>; an audit write that fails is logged and the denial stands.</remarks>
[Experimental("RWMACHINE001")]
public static class WorkflowScriptingGate
{
    /// <summary>The reason recorded on the audit when a start is refused.</summary>
    public const string AtAdmission = "execution-time";

    /// <summary>The reason recorded on the audit when a parked or recovering run is refused re-entry.</summary>
    public const string AtResume = "resume-time";

    /// <summary>True when the version holds no privileged block, or its owner may script.</summary>
    /// <param name="blocks">The catalogue that says which blocks are privileged.</param>
    /// <param name="authorization">Asked whether the owner holds <see cref="WorkflowCapabilities.Scripting"/>.</param>
    /// <param name="auditSink">Where a denial is written.</param>
    /// <param name="logger">Where a failed audit write is logged.</param>
    /// <param name="workflow">The workflow the version belongs to; its creator is the owner asked about.</param>
    /// <param name="version">The version about to run. Only its own nodes are judged, not those of the workflows it calls.</param>
    /// <param name="reason">The door that asks, <see cref="AtAdmission"/> or <see cref="AtResume"/>, recorded on the audit.</param>
    /// <param name="subjectId">What the audit is about: the workflow at admission, the run at a re-entry.</param>
    /// <param name="cancellationToken">Handed to the authorization question.</param>
    public static async Task<bool> PermitsAsync(
        IWorkflowBlocks blocks, IWorkflowAuthorization authorization, IWorkflowAuditSink auditSink, ILogger logger,
        Workflow workflow, WorkflowVersion version, string reason, Guid subjectId, CancellationToken cancellationToken)
    {
        var cached = WorkflowVersionDataCache.Get(version);
        if (!blocks.ContainsPrivilegedBlock(cached.BlockTypes))
            return true;

        if (await authorization.HasCapabilityAsync(
                workflow.CreatedByUserId, WorkflowCapabilities.Scripting, cancellationToken).ConfigureAwait(false))
            return true;

        try
        {
            await auditSink.WriteAsync(new WorkflowAuditEvent(
                Kind: WorkflowAuditEventKinds.ScriptingDenied,
                ActorId: workflow.CreatedByUserId,
                SubjectId: subjectId,
                Data: new { Reason = reason, WorkflowId = workflow.Id, WorkflowVersionId = version.Id }),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception auditEx)
        {
            logger.LogWarning(auditEx,
                "Failed to write the scripting-denied audit for workflow {WorkflowId}; the denial itself still stands.",
                workflow.Id);
        }

        return false;
    }
}
