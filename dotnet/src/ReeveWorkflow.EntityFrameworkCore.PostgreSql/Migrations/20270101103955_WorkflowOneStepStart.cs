using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ReeveWorkflow.EntityFrameworkCore.PostgreSql.Migrations;

/// <inheritdoc />
public partial class _20270101103955_WorkflowOneStepStart : Migration
{
    private const string QueueTheUndecidedRuns = "UPDATE automation.machine_runs SET state = 'Queued' WHERE state = 'Admitted';";

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(QueueTheUndecidedRuns);

        migrationBuilder.DropCheckConstraint(
            name: "ck_machine_runs_state",
            schema: "automation",
            table: "machine_runs");

        migrationBuilder.DropColumn(
            name: "wait_poll_interval_seconds",
            schema: "automation",
            table: "workflows");

        migrationBuilder.AddCheckConstraint(
            name: "ck_machine_runs_state",
            schema: "automation",
            table: "machine_runs",
            sql: "state IN ('Queued', 'RestartPending', 'Running', 'Parked', 'Finished')");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(
            name: "ck_machine_runs_state",
            schema: "automation",
            table: "machine_runs");

        migrationBuilder.AddColumn<int>(
            name: "wait_poll_interval_seconds",
            schema: "automation",
            table: "workflows",
            type: "integer",
            nullable: true);

        migrationBuilder.AddCheckConstraint(
            name: "ck_machine_runs_state",
            schema: "automation",
            table: "machine_runs",
            sql: "state IN ('Admitted', 'Queued', 'RestartPending', 'Running', 'Parked', 'Finished')");
    }
}
