using Microsoft.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore;

namespace ReeveWorkflow.Editor.Tests;

internal static class MachineRunRows
{
    public static async Task<Guid> InsertAsync(
        WorkflowDbContext context, Guid workflowId, Guid ownerId, string state, string? parkedKind = null, string? outcome = null,
        long admissionOrder = 1, (Guid WorkflowId, Guid VersionId)? pin = null)
    {
        var executionId = Guid.NewGuid();
        var now = SqliteEditorDatabase.Clock.GetUtcNow();
        await context.Database.ExecuteSqlAsync($"""
            INSERT INTO machine_runs
                (execution_id, workflow_id, state, parked_kind, outcome, revision, wait_sequence, admission_order, image,
                 history_cursor, owner_user_id, start_kind, trace_mode, record_log_entries, admitted_at, updated_at,
                 pinned_workflow_ids, pinned_version_ids)
            VALUES ({executionId}, {workflowId}, {state}, {parkedKind}, {outcome}, 1, 0, {admissionOrder}, {new byte[] { 1 }},
                {"{}"}, {ownerId}, 0, 0, 0, {now}, {now},
                {Array(pin?.WorkflowId)}, {Array(pin?.VersionId)})
            """);
        return executionId;
    }

    private static string Array(Guid? id) => id is { } one ? $"[\"{one.ToString().ToUpperInvariant()}\"]" : "[]";

    public static Task<int> CountAsync(WorkflowDbContext context) =>
        context.Database.SqlQuery<int>($"SELECT count(*) AS Value FROM machine_runs").SingleAsync();
}
