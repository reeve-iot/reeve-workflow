using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;

namespace ReeveWorkflow.EntityFrameworkCore.PostgreSql.Tests;

[Collection(PostgresCollection.Name), DropTestDatabases]
[Trait("Category", "Docker")]
public sealed class MachineRunListOnPostgresTests(PostgresServer server)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);

    private static readonly Guid Owner = Guid.Parse("66666666-6666-6666-6666-666666666666");

    [Theory]
    [InlineData(6, 3, new[] { 3, 3 })]
    [InlineData(7, 3, new[] { 3, 3, 1 })]
    [InlineData(7, 7, new[] { 7 })]
    public async Task Paging_visits_every_run_once_latest_admitted_first_and_says_whether_more_follows(int runs, int pageSize, int[] sizes)
    {
        var world = await WorldAsync($"run_pages_{runs}_{pageSize}");
        for (var index = 1; index <= runs; index++)
            await InsertAsync(world, Id(index), MachineRunState.Queued, admitted: Now.AddSeconds(index / 3));

        var seen = new List<Guid>();
        var pages = new List<(int Size, bool HasMore)>();
        for (var page = 1; page <= sizes.Length; page++)
        {
            var read = await world.Store.ListAsync(new MachineRunQuery { Page = page, PageSize = pageSize });
            seen.AddRange(read.Rows.Select(row => row.ExecutionId));
            pages.Add((read.Rows.Count, read.HasMore));
        }

        pages.Should().Equal(sizes.Select((size, index) => (size, index < sizes.Length - 1)));
        seen.Should().Equal(Enumerable.Range(1, runs).Reverse().Select(Id));
        var past = await world.Store.ListAsync(new MachineRunQuery { Page = sizes.Length + 1, PageSize = pageSize });
        past.Rows.Should().BeEmpty();
        past.HasMore.Should().BeFalse();
    }

    [Fact]
    public async Task Each_filter_narrows_the_list_a_status_choice_matches_any_of_its_members_and_filters_combine()
    {
        var world = await WorldAsync("run_filters");
        var other = await WorkflowAsync(world);
        await InsertAsync(world, Id(1), MachineRunState.Queued, admitted: Now);
        await InsertAsync(world, Id(2), MachineRunState.Queued, admitted: Now.AddMinutes(1));
        await InsertAsync(world, Id(3), MachineRunState.Running, admitted: Now.AddMinutes(2));
        await InsertAsync(world, Id(4), MachineRunState.Parked, MachineRunParkedKind.Sleep, admitted: Now.AddMinutes(3));
        await InsertAsync(world, Id(5), MachineRunState.Parked, MachineRunParkedKind.Trigger, admitted: Now.AddMinutes(4));
        await InsertAsync(world, Id(6), MachineRunState.Finished, outcome: MachineRunOutcome.Completed, admitted: Now.AddMinutes(5));
        await InsertAsync(world, Id(7), MachineRunState.Finished, outcome: MachineRunOutcome.Failed, admitted: Now.AddMinutes(6));
        await InsertAsync(world, Id(8), MachineRunState.Running, admitted: Now.AddMinutes(7), workflowId: other);

        async Task<IEnumerable<Guid>> ListAsync(MachineRunQuery query) =>
            (await world.Store.ListAsync(query)).Rows.Select(row => row.ExecutionId);

        (await ListAsync(new MachineRunQuery())).Should().Equal(Id(8), Id(7), Id(6), Id(5), Id(4), Id(3), Id(2), Id(1));
        (await ListAsync(new MachineRunQuery { WorkflowId = other })).Should().Equal(Id(8));
        (await ListAsync(new MachineRunQuery { Statuses = new() { States = [MachineRunState.Queued, MachineRunState.Parked] } }))
            .Should().Equal(Id(5), Id(4), Id(2), Id(1));
        (await ListAsync(new MachineRunQuery { Statuses = new() { ParkedKinds = [MachineRunParkedKind.Trigger, MachineRunParkedKind.Recheck] } }))
            .Should().Equal(Id(5));
        (await ListAsync(new MachineRunQuery { Statuses = new() { Outcomes = [MachineRunOutcome.Failed] } })).Should().Equal(Id(7));
        (await ListAsync(new MachineRunQuery
        {
            Statuses = new() { States = [MachineRunState.Running], ParkedKinds = [MachineRunParkedKind.Sleep], Outcomes = [MachineRunOutcome.Failed] },
        })).Should().Equal(Id(8), Id(7), Id(4), Id(3));
        (await ListAsync(new MachineRunQuery { Statuses = new() })).Should().BeEmpty();
        (await ListAsync(new MachineRunQuery { ExecutionIds = [Id(2), Id(6), Guid.NewGuid()] })).Should().Equal(Id(6), Id(2));
        (await ListAsync(new MachineRunQuery { ExecutionIds = [] })).Should().BeEmpty();
        var offset = TimeSpan.FromHours(2);
        (await ListAsync(new MachineRunQuery { StartedFrom = Now.AddMinutes(5).ToOffset(offset) })).Should().Equal(Id(8), Id(7), Id(6));
        (await ListAsync(new MachineRunQuery { StartedUntil = Now.AddMinutes(1).ToOffset(offset) })).Should().Equal(Id(2), Id(1));
        (await ListAsync(new MachineRunQuery
        {
            WorkflowId = world.WorkflowId,
            Statuses = new() { States = [MachineRunState.Running], Outcomes = [MachineRunOutcome.Completed] },
            ExecutionIds = [Id(3), Id(6), Id(7), Id(8)],
            StartedFrom = Now.AddMinutes(3),
            StartedUntil = Now.AddMinutes(7),
        })).Should().Equal(Id(6));
    }

    [Theory]
    [InlineData(0, 50)]
    [InlineData(-1, 50)]
    [InlineData(1, 0)]
    [InlineData(1, MachineRunQuery.MaxPageSize + 1)]
    [InlineData(int.MaxValue, MachineRunQuery.MaxPageSize)]
    public async Task A_page_the_store_cannot_read_is_refused_before_anything_is_read(int page, int pageSize)
    {
        var commands = new QueryPlans.RecordingCommands();
        await using var container = QueryPlans.Container("Host=nowhere.invalid", commands);
        var store = new EfMachineRunStore(container.GetRequiredService<IServiceScopeFactory>());

        var read = () => store.ListAsync(new MachineRunQuery { Page = page, PageSize = pageSize });

        await read.Should().ThrowAsync<ArgumentOutOfRangeException>();
        commands.All.Should().BeEmpty();
    }

    [Fact]
    public async Task A_list_reads_neither_the_images_nor_the_history_cursors()
    {
        var world = await WorldAsync("run_list_columns_machine");
        await InsertAsync(world, Id(1), MachineRunState.Queued, admitted: Now);
        var commands = new QueryPlans.RecordingCommands();
        await using var container = QueryPlans.Container(world.ConnectionString, commands);
        var recorded = new EfMachineRunStore(container.GetRequiredService<IServiceScopeFactory>());

        (await recorded.ListAsync(new MachineRunQuery())).Rows.Should().ContainSingle();

        var sql = commands.All.Should().ContainSingle().Which;
        sql.Should().NotContain("image").And.NotContain("history_cursor").And.Contain("admitted_at");
    }

    [Fact]
    public async Task A_listed_row_keeps_its_root_version_after_the_run_finished_and_moves_its_update_instant_with_a_commit()
    {
        var world = await WorldAsync("run_list_root_version");
        var version = Guid.NewGuid();
        var callee = new MachineRunPin(Guid.NewGuid(), Guid.NewGuid());
        await InsertAsync(world, Id(3), MachineRunState.Running, admitted: Now);
        await TestDatabase.ExecuteSqlAsync(world.ConnectionString, $"UPDATE automation.workflows SET mode = {(int)WorkflowMode.Queued}");
        await StartQueuedAsync(world, Admission(Id(1), world.WorkflowId, [callee, new MachineRunPin(world.WorkflowId, version)]));
        await StartQueuedAsync(world, Admission(Id(2), world.WorkflowId, [callee]));
        var admitted = (await world.Store.ListAsync(new MachineRunQuery { ExecutionIds = [Id(1)] })).Rows.Single();

        await world.Store.CancelPendingAsync(Id(1), Now.AddMinutes(3));
        var rows = (await world.Store.ListAsync(new MachineRunQuery())).Rows.ToDictionary(row => row.ExecutionId);

        (admitted.UpdatedAt, admitted.RootVersionId).Should().Be((Now, version));
        (rows[Id(1)].UpdatedAt, rows[Id(1)].RootVersionId).Should().Be((Now.AddMinutes(3), version));
        (await world.Store.FindPinnedAsync(null, [world.WorkflowId])).Should().BeEmpty();
        rows[Id(2)].RootVersionId.Should().BeNull();
        rows[Id(3)].RootVersionId.Should().BeNull();
        (await world.Store.FindAsync(Id(1)))!.Row.Should().Be(rows[Id(1)]);
    }

    private static Guid Id(int index) => Guid.Parse($"00000000-0000-0000-0000-{index:D12}");

    private static MachineRunAdmission Admission(Guid id, Guid workflowId, IReadOnlyList<MachineRunPin> pins) =>
        new(id, workflowId, [1], "{}", Owner, null, WorkflowStartKind.Manual, WorkflowTraceMode.Full, true, Now, pins);

    private static async Task StartQueuedAsync(World world, MachineRunAdmission admission) =>
        (await world.Store.StartAsync(admission, Now, _ => throw new InvalidOperationException("A queued run opens no history.")))
            .Should().BeOfType<MachineRunDecision.Queued>();

    private static async Task InsertAsync(
        World world, Guid id, MachineRunState state, MachineRunParkedKind? kind = null, MachineRunOutcome? outcome = null,
        DateTimeOffset admitted = default, Guid? workflowId = null)
    {
        await using var connection = new NpgsqlConnection(world.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO automation.machine_runs
                (execution_id, workflow_id, state, parked_kind, outcome, revision, wait_sequence, image, history_cursor,
                 owner_user_id, start_kind, trace_mode, record_log_entries, admitted_at, updated_at)
            VALUES ($1, $2, $3, $4, $5, 1, 0, '\x01', '{}', $6, 0, 0, false, $7, $7)
            """, connection)
        {
            Parameters =
            {
                new() { Value = id },
                new() { Value = workflowId ?? world.WorkflowId },
                new() { Value = state.ToString() },
                new() { Value = (object?)kind?.ToString() ?? DBNull.Value },
                new() { Value = (object?)outcome?.ToString() ?? DBNull.Value },
                new() { Value = Owner },
                new() { Value = admitted },
            },
        };
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<Guid> WorkflowAsync(World world)
    {
        var id = Guid.NewGuid();
        await using var db = new WorkflowDbContext(
            new DbContextOptionsBuilder<WorkflowDbContext>().UseNpgsql(world.ConnectionString).UseWorkflowPostgreSqlSchema().Options);
        db.Workflows.Add(new Workflow(id, $"run list {id}", null, Owner, Now));
        await db.SaveChangesAsync();
        return id;
    }

    private async Task<World> WorldAsync(string database)
    {
        var connectionString = await server.CreateDatabaseAsync(database);
        var services = new ServiceCollection()
            .AddDbContext<WorkflowDbContext>(options => options.UseNpgsql(connectionString).UseWorkflowPostgreSqlSchema())
            .BuildServiceProvider();
        await using (var scope = services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<WorkflowDbContext>().Database.MigrateAsync();
        var world = new World(connectionString, Guid.Empty, new EfMachineRunStore(services.GetRequiredService<IServiceScopeFactory>()));
        return world with { WorkflowId = await WorkflowAsync(world) };
    }

    private sealed record World(string ConnectionString, Guid WorkflowId, EfMachineRunStore Store);
}
