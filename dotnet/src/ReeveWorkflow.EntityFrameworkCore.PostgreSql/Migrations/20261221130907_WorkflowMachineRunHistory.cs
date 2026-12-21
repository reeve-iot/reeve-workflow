using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ReeveWorkflow.EntityFrameworkCore.PostgreSql.Migrations;

/// <inheritdoc />
public partial class WorkflowMachineRunHistory : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "owner_user_id",
            schema: "automation",
            table: "workflow_execution_logs",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "start_chain",
            schema: "automation",
            table: "workflow_execution_logs",
            type: "jsonb",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "start_kind",
            schema: "automation",
            table: "workflow_execution_logs",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "AttemptNumber",
            schema: "automation",
            table: "workflow_execution_log_entries",
            type: "integer",
            nullable: false,
            defaultValue: 1);

        migrationBuilder.AddColumn<int>(
            name: "AttemptNumber",
            schema: "automation",
            table: "execution_node_log",
            type: "integer",
            nullable: false,
            defaultValue: 1);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "owner_user_id",
            schema: "automation",
            table: "workflow_execution_logs");

        migrationBuilder.DropColumn(
            name: "start_chain",
            schema: "automation",
            table: "workflow_execution_logs");

        migrationBuilder.DropColumn(
            name: "start_kind",
            schema: "automation",
            table: "workflow_execution_logs");

        migrationBuilder.DropColumn(
            name: "AttemptNumber",
            schema: "automation",
            table: "workflow_execution_log_entries");

        migrationBuilder.DropColumn(
            name: "AttemptNumber",
            schema: "automation",
            table: "execution_node_log");
    }
}
