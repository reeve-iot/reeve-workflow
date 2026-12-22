using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ReeveWorkflow.EntityFrameworkCore.PostgreSql.Migrations;

/// <inheritdoc />
public partial class WorkflowMachineRunHistoryReads : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "root_version_id",
            schema: "automation",
            table: "machine_runs",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "CallStackJson",
            schema: "automation",
            table: "execution_node_log",
            type: "jsonb",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_machine_runs_admitted_at_execution_id",
            schema: "automation",
            table: "machine_runs",
            columns: new[] { "admitted_at", "execution_id" });

        migrationBuilder.CreateIndex(
            name: "IX_machine_runs_workflow_id_admitted_at_execution_id",
            schema: "automation",
            table: "machine_runs",
            columns: new[] { "workflow_id", "admitted_at", "execution_id" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_machine_runs_admitted_at_execution_id",
            schema: "automation",
            table: "machine_runs");

        migrationBuilder.DropIndex(
            name: "IX_machine_runs_workflow_id_admitted_at_execution_id",
            schema: "automation",
            table: "machine_runs");

        migrationBuilder.DropColumn(
            name: "root_version_id",
            schema: "automation",
            table: "machine_runs");

        migrationBuilder.DropColumn(
            name: "CallStackJson",
            schema: "automation",
            table: "execution_node_log");
    }
}
