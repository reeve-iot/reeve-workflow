using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using ReeveWorkflow.Core.Catalog;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;

namespace ReeveWorkflow.EntityFrameworkCore.PostgreSql.Tests;

[Collection(PostgresCollection.Name), DropTestDatabases]
[Trait("Category", "Docker")]
public sealed class ExecutionListPlanOnPostgresTests(PostgresServer server)
{
    private const int Workflows = 10;

    private const int RunsPerWorkflow = 2000;

    private static readonly DateTimeOffset Start = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_page_of_one_workflows_runs_is_read_in_start_order_from_the_index_without_sorting()
    {
        var connectionString = await server.CreateDatabaseAsync("execution_list_plan");
        await TestDatabase.MigrateAsync(connectionString);
        var workflows = new List<Guid>();
        for (var index = 0; index < Workflows; index++)
            workflows.Add(await TestDatabase.SeedAsync(connectionString, $"listed {index}", "{\"nodes\":[],\"edges\":[]}"));
        await TestDatabase.ExecuteSqlAsync(connectionString, $"""
            INSERT INTO automation.workflow_execution_logs
                (id, workflow_id, workflow_version_id, status, started_at_utc, attempt_number)
            SELECT gen_random_uuid(), v.workflow_id, v.id, {(int)WorkflowExecutionStatus.Succeeded},
                   timestamptz '{Start:O}' + run * interval '1 minute', 1
            FROM automation.workflow_versions v CROSS JOIN generate_series(1, {RunsPerWorkflow}) AS run;
            ANALYZE automation.workflow_execution_logs;
            """);

        var commands = new QueryPlans.RecordingCommands();
        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddWorkflows(builder =>
        {
            builder.ConfigureDbContext(context => context.UseNpgsql(connectionString).AddInterceptors(commands));
        }).AddPostgreSqlSchema();
        await using var services = collection.BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();

        var page = await scope.ServiceProvider.GetRequiredService<IWorkflowCatalog>()
            .GetExecutionsPagedAsync(TestDatabase.Owner, workflows[3], skip: 50, take: 50);

        page.TotalCount.Should().Be(RunsPerWorkflow);
        page.Items.Select(item => (item.WorkflowId, item.StartedAtUtc)).Should().Equal(
            Enumerable.Range(0, 50).Select(index => (workflows[3], Start.AddMinutes(RunsPerWorkflow - 50 - index))));
        var read = commands.Readers.Should().ContainSingle(command =>
            command.Text.Contains("workflow_execution_logs", StringComparison.Ordinal)
            && command.Text.Contains("ORDER BY", StringComparison.Ordinal)).Which;

        var plan = await ExplainAsync(connectionString, read);

        plan.Should().NotContain(line => line.Contains("Sort", StringComparison.Ordinal));
        plan.Should().Contain(line => line.Contains("IX_workflow_execution_logs_workflow_id_started_at_utc", StringComparison.Ordinal));
        plan.Should().Contain(line => line.Contains("Index Cond", StringComparison.Ordinal)
            && line.Contains("workflow_id", StringComparison.Ordinal));
    }

    private static async Task<List<string>> ExplainAsync(string connectionString, QueryPlans.RecordedCommand read)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var explain = new NpgsqlCommand("EXPLAIN " + read.Text, connection);
        foreach (var parameter in read.Parameters)
            explain.Parameters.Add(parameter.Clone());
        var plan = new List<string>();
        await using var reader = await explain.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            plan.Add(reader.GetString(0));
        return plan;
    }
}
