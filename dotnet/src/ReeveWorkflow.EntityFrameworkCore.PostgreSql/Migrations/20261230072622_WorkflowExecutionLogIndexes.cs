using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ReeveWorkflow.EntityFrameworkCore.PostgreSql.Migrations;

/// <inheritdoc />
public partial class WorkflowExecutionLogIndexes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_workflow_execution_logs_workflow_id_started_at_utc",
            schema: "automation",
            table: "workflow_execution_logs",
            columns: new[] { "workflow_id", "started_at_utc" },
            descending: new[] { false, true });

        migrationBuilder.DropIndex(
            name: "IX_workflow_execution_logs_trigger_id",
            schema: "automation",
            table: "workflow_execution_logs");

        migrationBuilder.DropIndex(
            name: "IX_workflow_execution_logs_workflow_id",
            schema: "automation",
            table: "workflow_execution_logs");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_workflow_execution_logs_trigger_id",
            schema: "automation",
            table: "workflow_execution_logs",
            column: "trigger_id");

        migrationBuilder.CreateIndex(
            name: "IX_workflow_execution_logs_workflow_id",
            schema: "automation",
            table: "workflow_execution_logs",
            column: "workflow_id");

        migrationBuilder.DropIndex(
            name: "IX_workflow_execution_logs_workflow_id_started_at_utc",
            schema: "automation",
            table: "workflow_execution_logs");
    }
}
