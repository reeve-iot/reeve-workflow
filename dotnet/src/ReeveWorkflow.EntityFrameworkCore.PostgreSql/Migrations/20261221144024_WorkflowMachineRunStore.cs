using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace ReeveWorkflow.EntityFrameworkCore.PostgreSql.Migrations;

/// <inheritdoc />
public partial class _20261221144024_WorkflowMachineRunStore : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "machine_run_budgets",
            schema: "automation",
            columns: table => new
            {
                workflow_id = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_machine_run_budgets", x => x.workflow_id);
                table.ForeignKey(
                    name: "FK_machine_run_budgets_workflows_workflow_id",
                    column: x => x.workflow_id,
                    principalSchema: "automation",
                    principalTable: "workflows",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "machine_runs",
            schema: "automation",
            columns: table => new
            {
                execution_id = table.Column<Guid>(type: "uuid", nullable: false),
                workflow_id = table.Column<Guid>(type: "uuid", nullable: false),
                state = table.Column<string>(type: "text", nullable: false),
                parked_kind = table.Column<string>(type: "text", nullable: true),
                outcome = table.Column<string>(type: "text", nullable: true),
                revision = table.Column<long>(type: "bigint", nullable: false),
                wait_sequence = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                admission_order = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                image = table.Column<byte[]>(type: "bytea", nullable: false),
                history_cursor = table.Column<string>(type: "text", nullable: false),
                owner_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                automation_id = table.Column<Guid>(type: "uuid", nullable: true),
                start_kind = table.Column<int>(type: "integer", nullable: false),
                trace_mode = table.Column<int>(type: "integer", nullable: false),
                record_log_entries = table.Column<bool>(type: "boolean", nullable: false),
                admitted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                granted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                finished_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_machine_runs", x => x.execution_id);
                table.CheckConstraint("ck_machine_runs_outcome", "outcome IN ('Completed', 'Failed', 'Cancelled', 'TimedOut')");
                table.CheckConstraint("ck_machine_runs_outcome_matches_state", "(state = 'Finished') = (outcome IS NOT NULL)");
                table.CheckConstraint("ck_machine_runs_parked_kind", "parked_kind IN ('Sleep', 'Trigger', 'Recheck')");
                table.CheckConstraint("ck_machine_runs_parked_kind_matches_state", "(state = 'Parked') = (parked_kind IS NOT NULL)");
                table.CheckConstraint("ck_machine_runs_state", "state IN ('Admitted', 'Queued', 'RestartPending', 'Running', 'Parked', 'Finished')");
                table.ForeignKey(
                    name: "FK_machine_runs_workflows_workflow_id",
                    column: x => x.workflow_id,
                    principalSchema: "automation",
                    principalTable: "workflows",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "machine_run_waits",
            schema: "automation",
            columns: table => new
            {
                execution_id = table.Column<Guid>(type: "uuid", nullable: false),
                wait_sequence = table.Column<long>(type: "bigint", nullable: false),
                key = table.Column<string>(type: "text", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_machine_run_waits", x => new { x.execution_id, x.wait_sequence, x.key });
                table.ForeignKey(
                    name: "FK_machine_run_waits_machine_runs_execution_id",
                    column: x => x.execution_id,
                    principalSchema: "automation",
                    principalTable: "machine_runs",
                    principalColumn: "execution_id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_machine_run_waits_key",
            schema: "automation",
            table: "machine_run_waits",
            column: "key");

        migrationBuilder.CreateIndex(
            name: "IX_machine_runs_admission_order",
            schema: "automation",
            table: "machine_runs",
            column: "admission_order",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_machine_runs_workflow_id_admission_order",
            schema: "automation",
            table: "machine_runs",
            columns: new[] { "workflow_id", "admission_order" },
            filter: "state <> 'Finished'");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "machine_run_budgets",
            schema: "automation");

        migrationBuilder.DropTable(
            name: "machine_run_waits",
            schema: "automation");

        migrationBuilder.DropTable(
            name: "machine_runs",
            schema: "automation");
    }
}
