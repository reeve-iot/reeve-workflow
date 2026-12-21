using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ReeveWorkflow.EntityFrameworkCore.PostgreSql.Migrations;

/// <inheritdoc />
public partial class WorkflowMachineRunPins : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "machine_run_pins",
            schema: "automation",
            columns: table => new
            {
                execution_id = table.Column<Guid>(type: "uuid", nullable: false),
                workflow_id = table.Column<Guid>(type: "uuid", nullable: false),
                version_id = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_machine_run_pins", x => new { x.execution_id, x.workflow_id, x.version_id });
                table.ForeignKey(
                    name: "FK_machine_run_pins_machine_runs_execution_id",
                    column: x => x.execution_id,
                    principalSchema: "automation",
                    principalTable: "machine_runs",
                    principalColumn: "execution_id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_machine_run_pins_version_id",
            schema: "automation",
            table: "machine_run_pins",
            column: "version_id");

        migrationBuilder.CreateIndex(
            name: "IX_machine_run_pins_workflow_id",
            schema: "automation",
            table: "machine_run_pins",
            column: "workflow_id");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "machine_run_pins",
            schema: "automation");
    }
}
