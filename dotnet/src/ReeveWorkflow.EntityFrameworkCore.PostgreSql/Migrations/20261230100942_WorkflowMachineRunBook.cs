using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ReeveWorkflow.EntityFrameworkCore.PostgreSql.Migrations;

/// <inheritdoc />
public partial class WorkflowMachineRunBook : Migration
{
    private const string MovePinsIntoTheRuns = """
        UPDATE automation.machine_runs AS run
        SET pinned_workflow_ids = pins.workflow_ids, pinned_version_ids = pins.version_ids
        FROM (SELECT execution_id,
                     array_agg(workflow_id ORDER BY workflow_id, version_id) AS workflow_ids,
                     array_agg(version_id ORDER BY workflow_id, version_id) AS version_ids
              FROM automation.machine_run_pins
              GROUP BY execution_id) AS pins
        WHERE run.execution_id = pins.execution_id;
        """;

    private const string MovePinsOutOfTheRuns = """
        INSERT INTO automation.machine_run_pins (execution_id, workflow_id, version_id)
        SELECT run.execution_id, pin.workflow_id, pin.version_id
        FROM automation.machine_runs AS run
        CROSS JOIN LATERAL unnest(run.pinned_workflow_ids, run.pinned_version_ids) AS pin(workflow_id, version_id)
        WHERE run.state <> 'Finished';
        """;

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid[]>(
            name: "pinned_version_ids",
            schema: "automation",
            table: "machine_runs",
            type: "uuid[]",
            nullable: false,
            defaultValue: new Guid[0]);

        migrationBuilder.AddColumn<Guid[]>(
            name: "pinned_workflow_ids",
            schema: "automation",
            table: "machine_runs",
            type: "uuid[]",
            nullable: false,
            defaultValue: new Guid[0]);

        migrationBuilder.AddColumn<Guid>(
            name: "book",
            schema: "automation",
            table: "machine_run_budgets",
            type: "uuid",
            nullable: false,
            defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

        migrationBuilder.Sql(MovePinsIntoTheRuns);

        migrationBuilder.DropTable(
            name: "machine_run_pins",
            schema: "automation");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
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

        migrationBuilder.Sql(MovePinsOutOfTheRuns);

        migrationBuilder.DropColumn(
            name: "pinned_version_ids",
            schema: "automation",
            table: "machine_runs");

        migrationBuilder.DropColumn(
            name: "pinned_workflow_ids",
            schema: "automation",
            table: "machine_runs");

        migrationBuilder.DropColumn(
            name: "book",
            schema: "automation",
            table: "machine_run_budgets");
    }
}
