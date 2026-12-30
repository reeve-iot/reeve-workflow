using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ReeveWorkflow.EntityFrameworkCore.PostgreSql.Migrations;

/// <inheritdoc />
public partial class WorkflowMachineRunImageScrub : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "image_scrubbed",
            schema: "automation",
            table: "machine_runs",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.CreateIndex(
            name: "ix_machine_runs_unscrubbed",
            schema: "automation",
            table: "machine_runs",
            column: "finished_at",
            filter: "state = 'Finished' AND NOT image_scrubbed");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "ix_machine_runs_unscrubbed",
            schema: "automation",
            table: "machine_runs");

        migrationBuilder.DropColumn(
            name: "image_scrubbed",
            schema: "automation",
            table: "machine_runs");
    }
}
