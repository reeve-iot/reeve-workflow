using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ReeveWorkflow.EntityFrameworkCore.PostgreSql.Migrations;

/// <inheritdoc />
public partial class WorkflowRemoveOneXRuns : Migration
{
    private const string EndUnfinishedRuns = """
        LOCK TABLE automation.workflows, automation.workflow_execution_logs, automation.workflow_executions_state,
            automation.workflow_suspensions IN ACCESS EXCLUSIVE MODE;

        WITH
        ended AS (
            UPDATE automation.workflow_execution_logs AS log
            SET status = 3,
                completed_at_utc = now(),
                failure_reason = 'cancelled-by-upgrade',
                error_message = 'The upgrade to 2.0 ended this run: the executor that ran it is gone, so it cannot continue.'
            WHERE log.status = 0
              AND log.start_kind IS NULL
              AND NOT EXISTS (SELECT 1 FROM automation.machine_runs AS run WHERE run.execution_id = log.id)
            RETURNING log.id, log.attempt_number
        ),
        found AS (SELECT ended.id::text AS log_id, state_row.status AS state,
                   nullif(state_row.current_block_path, '') AS node,
                   CASE WHEN state_row.status IN ('Pending', 'Running', 'Sleeping', 'Waiting', 'Suspended') THEN 0 ELSE 2 END AS preference,
                   state_row.last_transition_utc AS seen_at
            FROM ended
            JOIN automation.workflow_executions_state AS state_row
              ON state_row.variables_json ->> 'JournalExecutionId' = ended.id::text
            WHERE state_row.variables_json ->> 'CheckpointFormat' = 'reeve-workflow/checkpoint@1'
              AND state_row.variables_json ->> 'ExecutionStateId' = state_row.execution_id::text
            UNION ALL SELECT park.execution_log_id::text, state_row.status, nullif(state_row.current_block_path, ''),
                   CASE WHEN state_row.status IN ('Pending', 'Running', 'Sleeping', 'Waiting', 'Suspended') THEN 0 ELSE 2 END,
                   state_row.last_transition_utc
            FROM ended
            JOIN automation.workflow_suspensions AS park ON park.execution_log_id = ended.id
            JOIN automation.workflow_executions_state AS state_row
              ON state_row.execution_id::text = park.state_payload_json ->> 'ExecutionStateId'
            UNION ALL SELECT park.execution_log_id::text, 'Suspended', park.block_id, 1, park.suspended_at_utc
            FROM ended
            JOIN automation.workflow_suspensions AS park ON park.execution_log_id = ended.id
            WHERE park.status = 'Suspended'
        ),
        last_known AS (SELECT DISTINCT ON (log_id) log_id, state, node
            FROM found
            ORDER BY log_id, preference, seen_at DESC
        )
        INSERT INTO automation.workflow_execution_log_entries
            ("Id", "ExecutionLogId", "NodeId", "BlockTypeId", "Level", "Message", "Timestamp", "AttemptNumber") SELECT gen_random_uuid(), ended.id, '', '', 2,
               'The upgrade to 2.0 cancelled this run: the executor that ran it is gone, so it cannot continue.'
                   || coalesce(' It was ' || last_known.state || coalesce(' at node ''' || last_known.node || '''', '') || '.', ''),
               greatest(now(), (SELECT max(entry."Timestamp") + interval '1 microsecond'
                                FROM automation.workflow_execution_log_entries AS entry
                                WHERE entry."ExecutionLogId" = ended.id)),
               ended.attempt_number
        FROM ended
        LEFT JOIN last_known ON last_known.log_id = ended.id::text;
        """;

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(EndUnfinishedRuns);

        migrationBuilder.DropTable(
            name: "workflow_debug_blobs",
            schema: "automation");

        migrationBuilder.DropTable(
            name: "workflow_debug_snapshots",
            schema: "automation");

        migrationBuilder.DropTable(
            name: "workflow_executions_state",
            schema: "automation");

        migrationBuilder.DropTable(
            name: "workflow_restart_generations",
            schema: "automation");

        migrationBuilder.DropTable(
            name: "workflow_restart_waiters",
            schema: "automation");

        migrationBuilder.DropTable(
            name: "workflow_suspension_dependency_keys",
            schema: "automation");

        migrationBuilder.DropTable(
            name: "workflow_debug_sessions",
            schema: "automation");

        migrationBuilder.DropTable(
            name: "workflow_suspensions",
            schema: "automation");

        migrationBuilder.DropColumn(
            name: "result_outputs_json",
            schema: "automation",
            table: "workflow_execution_logs");

        migrationBuilder.DropColumn(
            name: "checkpoint_policy_json",
            schema: "automation",
            table: "workflows");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException(
            "WorkflowRemoveOneXRuns cannot be reverted: it ended the unfinished runs of the 1.x executor and dropped their tables and the checkpoint policy. "
            + "To go back, restore the database backup taken before the upgrade.");
}
