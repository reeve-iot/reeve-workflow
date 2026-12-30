using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ReeveWorkflow.EntityFrameworkCore.PostgreSql.Migrations;

/// <inheritdoc />
public partial class WorkflowExecutionNodeLogPlainTable : Migration
{
    private const string LockLogsBeforeSteps = "LOCK TABLE automation.workflow_execution_logs IN ACCESS EXCLUSIVE MODE;";

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(LockLogsBeforeSteps);

        migrationBuilder.DropTable(
            name: "execution_node_log",
            schema: "automation");

        migrationBuilder.CreateTable(
            name: "execution_node_log",
            schema: "automation",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                ExecutionLogId = table.Column<Guid>(type: "uuid", nullable: false),
                NodeId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                NodeType = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                EndedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                DurationMs = table.Column<long>(type: "bigint", nullable: false),
                Status = table.Column<int>(type: "integer", nullable: false),
                SortOrder = table.Column<int>(type: "integer", nullable: false),
                InputsJson = table.Column<string>(type: "jsonb", nullable: true),
                OutputsJson = table.Column<string>(type: "jsonb", nullable: true),
                ErrorMessage = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                ErrorStackTrace = table.Column<string>(type: "character varying(8000)", maxLength: 8000, nullable: true),
                ErrorJson = table.Column<string>(type: "jsonb", nullable: true),
                AttemptNumber = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                CallStackJson = table.Column<string>(type: "jsonb", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_execution_node_log", x => x.Id);
                table.ForeignKey(
                    name: "FK_execution_node_log_workflow_execution_logs_ExecutionLogId",
                    column: x => x.ExecutionLogId,
                    principalSchema: "automation",
                    principalTable: "workflow_execution_logs",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_execution_node_log_ExecutionLogId_SortOrder",
            schema: "automation",
            table: "execution_node_log",
            columns: new[] { "ExecutionLogId", "SortOrder" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException(
            "WorkflowExecutionNodeLogPlainTable cannot be reverted: the recorded steps it deleted cannot be brought back. "
            + "A 3.1.0 replica runs against the plain table, so going back to it needs no revert.");
}
