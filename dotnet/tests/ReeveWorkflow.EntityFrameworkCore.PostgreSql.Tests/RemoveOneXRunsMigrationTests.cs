using System.Net;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.History;

namespace ReeveWorkflow.EntityFrameworkCore.PostgreSql.Tests;

[Collection(PostgresCollection.Name), DropTestDatabases]
[Trait("Category", "Docker")]
public sealed class RemoveOneXRunsMigrationTests(PostgresServer server)
{
    private const string Previous = "20261222210048_WorkflowMachineRunHistoryReads";

    private const string Removal = "20261223121912_WorkflowRemoveOneXRuns";

    private const string Definition = """{"nodes":[{"id":"start","blockTypeId":"WorkflowInput","position":{"x":0,"y":0},"configuration":{}}],"edges":[]}""";

    private const string Changed = """{"nodes":[{"id":"start","blockTypeId":"WorkflowInput","position":{"x":1,"y":1},"configuration":{}}],"edges":[]}""";

    private const string Ended = "The upgrade to 2.0 cancelled this run: the executor that ran it is gone, so it cannot continue.";

    private const string Running = "Running";

    private static readonly string[] DroppedTables =
    [
        "workflow_debug_blobs", "workflow_debug_sessions", "workflow_debug_snapshots", "workflow_executions_state",
        "workflow_restart_generations", "workflow_restart_waiters", "workflow_suspension_dependency_keys", "workflow_suspensions",
    ];

    [Fact]
    public async Task The_upgrade_cancels_every_unfinished_1x_run_and_names_the_state_it_was_in()
    {
        var world = await WorldAsync("remove_one_x_ended");

        await MigrateAsync(world.ConnectionString, Removal);

        foreach (var (run, state) in world.Unfinished)
        {
            (await TextAsync(world.ConnectionString, $"""
                SELECT format('%s %s %s', status, failure_reason, completed_at_utc IS NOT NULL)
                FROM automation.workflow_execution_logs WHERE id = '{run}'
                """)).Should().Be($"3 {WorkflowFailureReason} t");
            (await TextAsync(world.ConnectionString, $"""
                SELECT error_message FROM automation.workflow_execution_logs WHERE id = '{run}'
                """)).Should().Contain("The upgrade to 2.0 ended this run");
            (await TextAsync(world.ConnectionString, $"""
                SELECT format('%s|%s|%s|%s', count(*) OVER (), "Level", "AttemptNumber", "Message")
                FROM automation.workflow_execution_log_entries WHERE "ExecutionLogId" = '{run}' AND "Message" LIKE 'The upgrade%'
                """)).Should().Be($"1|2|2|{Ended}{state}");
            (await TextAsync(world.ConnectionString, $"""
                SELECT "Message" FROM automation.workflow_execution_log_entries WHERE "ExecutionLogId" = '{run}' ORDER BY "Timestamp" DESC LIMIT 1
                """)).Should().StartWith(Ended);
        }
    }

    [Fact]
    public async Task The_upgrade_leaves_finished_1x_runs_and_every_machine_run_as_they_were_and_drops_the_tables()
    {
        var world = await WorldAsync("remove_one_x_untouched");
        var before = await KeptAsync(world);

        await MigrateAsync(world.ConnectionString, Removal);

        (await KeptAsync(world)).Should().Be(before);
        (await TextAsync(world.ConnectionString, $"""
            SELECT count(*) FROM information_schema.tables
            WHERE table_schema = 'automation' AND table_name IN ({string.Join(", ", DroppedTables.Select(name => $"'{name}'"))})
            """)).Should().Be("0");
        (await TextAsync(world.ConnectionString, """
            SELECT count(*) FROM information_schema.columns
            WHERE table_schema = 'automation' AND column_name = 'result_outputs_json'
            """)).Should().Be("0");
    }

    [Fact]
    public async Task The_read_api_history_retention_and_delete_work_on_the_upgraded_database()
    {
        var world = await WorldAsync("remove_one_x_current");
        await MigrateAsync(world.ConnectionString, null);
        await using var host = await EditorHost.StartAsync(world.ConnectionString);
        var run = world.Unfinished[0].Run;

        var detail = await host.SendAsync(HttpMethod.Get, $"/api/workflows/{world.WorkflowId}/executions/{run}");
        var deleted = await host.SendAsync(HttpMethod.Delete, $"/api/workflows/{world.OnlyOneXWorkflowId}");

        detail.Status.Should().Be(HttpStatusCode.OK);
        detail.Json.GetProperty("status").GetString().Should().Be("Cancelled");
        detail.Json.GetProperty("failureReason").GetString().Should().Be(WorkflowFailureReason);
        detail.Json.GetProperty("entries").EnumerateArray().Last().GetProperty("message").GetString().Should().StartWith(Ended);
        deleted.Status.Should().Be(HttpStatusCode.NoContent, deleted.Body);

        await using var container = TestDatabase.Container(world.ConnectionString);
        await new WorkflowExecutionHistoryRetentionService(
            container.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new WorkflowRetentionOptions()),
            new FakeTimeProvider(DateTimeOffset.UtcNow.AddDays(200)),
            new SingleReplicaLeaderGate(),
            NullLogger<WorkflowExecutionHistoryRetentionService>.Instance).SweepUnderLeaderAsync(default);

        (await IdsAsync(world.ConnectionString, "SELECT id FROM automation.workflow_execution_logs"))
            .Should().BeEquivalentTo(world.UnfinishedMachine);
    }

    [Fact]
    public async Task A_second_migration_changes_nothing_and_going_back_is_refused()
    {
        var world = await WorldAsync("remove_one_x_again");
        await MigrateAsync(world.ConnectionString, Removal);
        var removed = await EverythingAsync(world.ConnectionString);
        var back = () => MigrateAsync(world.ConnectionString, Previous);

        (await back.Should().ThrowAsync<NotSupportedException>())
            .WithMessage("WorkflowRemoveOneXRuns cannot be reverted*restore the database backup taken before the upgrade.");
        (await EverythingAsync(world.ConnectionString)).Should().Be(removed);

        await MigrateAsync(world.ConnectionString, null);
        var migrated = await EverythingAsync(world.ConnectionString);
        await MigrateAsync(world.ConnectionString, null);

        (await EverythingAsync(world.ConnectionString)).Should().Be(migrated);
    }

    [Fact]
    public async Task A_workflow_that_held_a_checkpoint_policy_opens_publishes_compares_and_restores_after_the_upgrade()
    {
        var connectionString = await server.CreateDatabaseAsync("remove_checkpoint_policy");
        await MigrateAsync(connectionString, Previous);
        var workflow = await ShipAsync(connectionString, "with a policy");
        await ExecuteAsync(connectionString, $$"""
            UPDATE automation.workflows SET checkpoint_policy_json = '{"Mode":"EveryBlock"}' WHERE id = '{{workflow.WorkflowId}}'
            """);
        await MigrateAsync(connectionString, null);
        await using var host = await EditorHost.StartAsync(connectionString);
        var path = $"/api/workflows/{workflow.WorkflowId}";

        var opened = await host.SendAsync(HttpMethod.Get, path);
        var saved = await host.SendAsync(HttpMethod.Put, path, new { name = "with a policy", definitionJson = Changed, autoPublish = false });
        var published = await host.SendAsync(HttpMethod.Post, $"{path}/publish", new { });
        var compared = await host.SendAsync(HttpMethod.Get, $"{path}/versions/1/diff/2");
        var restored = await host.SendAsync(HttpMethod.Post, $"{path}/versions/1/rollback");

        opened.Status.Should().Be(HttpStatusCode.OK, opened.Body);
        opened.Json.TryGetProperty("checkpointPolicyJson", out _).Should().BeFalse();
        saved.Status.Should().Be(HttpStatusCode.OK, saved.Body);
        published.Status.Should().Be(HttpStatusCode.OK, published.Body);
        compared.Status.Should().Be(HttpStatusCode.OK, compared.Body);
        restored.Status.Should().Be(HttpStatusCode.OK, restored.Body);
    }

    [Fact]
    public async Task A_request_or_an_export_file_that_still_names_a_checkpoint_policy_is_refused()
    {
        var connectionString = await server.CreateDatabaseAsync("refuse_checkpoint_policy");
        await using var host = await EditorHost.StartAsync(connectionString);
        const string Policy = """{"Mode":"EveryBlock"}""";

        var created = await host.SendAsync(
            HttpMethod.Post, "/api/workflows", new { name = "w", definitionJson = Definition, checkpointPolicyJson = Policy });
        var imported = await host.SendAsync(HttpMethod.Post, "/api/workflows/import/validate", new
        {
            schemaVersion = "1",
            exportedAtUtc = DateTimeOffset.UnixEpoch,
            name = "w",
            definitionJson = Definition,
            checkpointPolicyJson = Policy,
        });

        created.Status.Should().Be(HttpStatusCode.BadRequest, created.Body);
        imported.Status.Should().Be(HttpStatusCode.BadRequest, imported.Body);
        imported.Body.Should().Contain("checkpointPolicyJson");
    }

    [Fact]
    public async Task A_1x_run_inserted_while_the_upgrade_runs_waits_for_it_and_is_refused()
    {
        var world = await WorldAsync("remove_one_x_concurrent");
        await using var gate = new NpgsqlConnection(Named(world.ConnectionString, "gate"));
        await gate.OpenAsync();
        await using var held = await gate.BeginTransactionAsync();
        await using (var hold = new NpgsqlCommand("LOCK TABLE automation.workflow_debug_blobs IN ACCESS SHARE MODE", gate, held))
            await hold.ExecuteNonQueryAsync();

        var migration = MigrateAsync(Named(world.ConnectionString, "upgrade"), Removal);
        await UntilBlockedAsync(world.ConnectionString, "upgrade", "gate", migration);
        var insert = LogAsync(new World(Named(world.ConnectionString, "insert"), world.WorkflowId, world.VersionId), 0);
        await UntilBlockedAsync(world.ConnectionString, "insert", "upgrade", insert);
        await held.CommitAsync();
        await migration;

        (await FluentActions.Awaiting(() => insert).Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be(PostgresErrorCodes.UndefinedColumn);
        (await TextAsync(world.ConnectionString, """
            SELECT count(*) FROM automation.workflow_execution_logs WHERE status = 0 AND start_kind IS NULL
              AND id NOT IN (SELECT execution_id FROM automation.machine_runs)
            """)).Should().Be("0");
    }

    private static string Named(string connectionString, string session) =>
        new NpgsqlConnectionStringBuilder(connectionString) { ApplicationName = session }.ConnectionString;

    private static async Task UntilBlockedAsync(string connectionString, string blocked, string blocker, Task done)
    {
        while (!done.IsCompleted && await TextAsync(connectionString, $"""
                   SELECT count(*)
                   FROM pg_stat_activity AS waiting
                   JOIN pg_stat_activity AS holding ON holding.pid = ANY (pg_blocking_pids(waiting.pid))
                   WHERE waiting.datname = current_database() AND waiting.application_name = '{blocked}' AND holding.application_name = '{blocker}'
                   """) == "0")
        {
        }
    }

    private static string WorkflowFailureReason => Core.Model.WorkflowFailureReasons.CancelledByUpgrade;

    private sealed class World(string connectionString, Guid workflowId, Guid versionId)
    {
        public string ConnectionString => connectionString;

        public Guid WorkflowId => workflowId;

        public Guid VersionId => versionId;

        public Guid OnlyOneXWorkflowId { get; set; }

        public List<(Guid Run, string State)> Unfinished { get; } = [];

        public List<Guid> Finished { get; } = [];

        public List<Guid> UnfinishedMachine { get; } = [];

        public List<Guid> FinishedMachine { get; } = [];
    }

    private async Task<World> WorldAsync(string name)
    {
        var connectionString = await server.CreateDatabaseAsync(name);
        await MigrateAsync(connectionString, Previous);
        var world = await ShipAsync(connectionString, "upgraded");

        foreach (var status in new[] { "Pending", Running, "Sleeping", "Waiting", "Suspended" })
        {
            var run = await LogAsync(world, 0);
            await StateAsync(world, status, "node-" + status, checkpointOf: run);
            world.Unfinished.Add((run, $" It was {status} at node 'node-{status}'."));
        }

        var parked = await LogAsync(world, 0);
        var parkedState = await StateAsync(world, "Suspended", "wait", checkpointOf: null);
        var park = await SuspensionAsync(world, parked, "Suspended", "wait", parkedState);
        await ExecuteAsync(connectionString, $"""
            INSERT INTO automation.workflow_suspension_dependency_keys (suspension_id, dependency_key) VALUES ('{park}', 'key-a'), ('{park}', 'key-b')
            """);
        world.Unfinished.Add((parked, " It was Suspended at node 'wait'."));

        var parkedWithoutState = await LogAsync(world, 0);
        await SuspensionAsync(world, parkedWithoutState, "Suspended", "park-only", Guid.NewGuid());
        world.Unfinished.Add((parkedWithoutState, " It was Suspended at node 'park-only'."));

        var parent = world.Unfinished[1].Run;
        var child = await LogAsync(world, 0);
        await StateAsync(world, Running, "child-node", checkpointOf: child, parentExecutionId: parent);
        world.Unfinished.Add((child, " It was Running at node 'child-node'."));

        var stateless = await LogAsync(world, 0);
        world.Unfinished.Add((stateless, ""));

        var endedState = await LogAsync(world, 0);
        await StateAsync(world, "Completed", "node-done", checkpointOf: endedState);
        world.Unfinished.Add((endedState, " It was Completed at node 'node-done'."));

        var twice = await LogAsync(world, 0);
        await StateAsync(world, "Waiting", "earlier", checkpointOf: twice, minutesAgo: 30);
        await StateAsync(world, Running, "later", checkpointOf: twice);
        world.Unfinished.Add((twice, " It was Running at node 'later'."));

        var outlived = await LogAsync(world, 0);
        await StateAsync(world, Running, "live", checkpointOf: outlived, minutesAgo: 30);
        await StateAsync(world, "Failed", "newer", checkpointOf: outlived);
        world.Unfinished.Add((outlived, " It was Running at node 'live'."));

        var ahead = await LogAsync(world, 0);
        await ExecuteAsync(connectionString, $"""
            INSERT INTO automation.workflow_execution_log_entries ("Id", "ExecutionLogId", "NodeId", "BlockTypeId", "Level", "Message", "Timestamp", "AttemptNumber")
            VALUES (gen_random_uuid(), '{ahead}', 'a', 'b', 1, 'from a replica whose clock ran ahead', now() + interval '1 day', 2)
            """);
        world.Unfinished.Add((ahead, ""));

        foreach (var (status, state) in new[] { (1, "Completed"), (2, "Failed"), (3, "Cancelled"), (4, "Failed") })
        {
            var run = await LogAsync(world, status);
            await StateAsync(world, state, "end", checkpointOf: run);
            await EntryAsync(connectionString, run);
            world.Finished.Add(run);
        }

        var resolved = await LogAsync(world, 1);
        await SuspensionAsync(world, resolved, "Resumed", "wait", Guid.NewGuid());
        world.Finished.Add(resolved);

        await DebugAsync(world, world.Unfinished[1].Run);
        await ExecuteAsync(connectionString, $"""
            INSERT INTO automation.workflow_restart_generations (workflow_id, issued, started) VALUES ('{world.WorkflowId}', 2, 1);
            INSERT INTO automation.workflow_restart_waiters (workflow_id, generation, live_until_unix_ms) VALUES ('{world.WorkflowId}', 2, 1)
            """);

        foreach (var (state, parkedKind) in new[] { ("Admitted", (string?)null), ("Queued", null), ("RestartPending", null) })
            await MachineRunAsync(world, Guid.NewGuid(), state, parkedKind, outcome: null);

        foreach (var (state, parkedKind) in new[] { (Running, (string?)null), ("Parked", "Sleep"), ("Parked", "Trigger"), ("Parked", "Recheck") })
        {
            var run = await LogAsync(world, 0, machine: true);
            await EntryAsync(connectionString, run);
            await MachineRunAsync(world, run, state, parkedKind, outcome: null);
            world.UnfinishedMachine.Add(run);
        }

        var done = await LogAsync(world, 1, machine: true);
        await EntryAsync(connectionString, done);
        await MachineRunAsync(world, done, "Finished", parkedKind: null, outcome: "Completed");
        world.FinishedMachine.Add(done);

        var storedByTheHost = await LogAsync(world, 0, machine: true);
        world.UnfinishedMachine.Add(storedByTheHost);

        var kindless = await LogAsync(world, 0);
        await MachineRunAsync(world, kindless, Running, parkedKind: null, outcome: null);
        world.UnfinishedMachine.Add(kindless);

        var only = await ShipAsync(connectionString, "only one x");
        var lonely = await LogAsync(only, 0);
        await StateAsync(only, Running, "n", checkpointOf: lonely);
        await SuspensionAsync(only, lonely, "Suspended", "n", Guid.NewGuid());
        world.OnlyOneXWorkflowId = only.WorkflowId;

        return world;
    }

    private static async Task<World> ShipAsync(string connectionString, string name)
    {
        var workflowId = await TestDatabase.SeedAsync(connectionString, name, Definition);
        var versionId = Guid.Parse((await TextAsync(
            connectionString, $"SELECT current_version_id FROM automation.workflows WHERE id = '{workflowId}'"))!);
        return new World(connectionString, workflowId, versionId);
    }

    private static async Task<Guid> LogAsync(World world, int status, bool machine = false)
    {
        var id = Guid.NewGuid();
        await ExecuteAsync(world.ConnectionString, $"""
            INSERT INTO automation.workflow_execution_logs
                (id, attempt_number, workflow_id, workflow_version_id, status, started_at_utc, completed_at_utc, result_outputs_json,
                 owner_user_id, start_kind)
            VALUES ('{id}', 2, '{world.WorkflowId}', '{world.VersionId}', {status}, now() - interval '1 hour',
                    {(status == 0 ? "NULL" : "now() - interval '1 minute'")}, '1', {(machine ? $"'{TestDatabase.Owner}'" : "NULL")},
                    {(machine ? "0" : "NULL")})
            """);
        return id;
    }

    private static Task EntryAsync(string connectionString, Guid run) => ExecuteAsync(connectionString, $"""
        INSERT INTO automation.workflow_execution_log_entries ("Id", "ExecutionLogId", "NodeId", "BlockTypeId", "Level", "Message", "Timestamp", "AttemptNumber")
        VALUES (gen_random_uuid(), '{run}', 'a', 'b', 1, 'kept', now() - interval '30 minutes', 2)
        """);

    private static async Task<Guid> StateAsync(
        World world, string status, string node, Guid? checkpointOf, Guid? parentExecutionId = null, int minutesAgo = 0)
    {
        var id = Guid.NewGuid();
        var variables = checkpointOf is { } run
            ? $$"""{"CheckpointFormat":"reeve-workflow/checkpoint@1","JournalExecutionId":"{{run}}","ExecutionStateId":"{{id}}"}"""
            : """{"JournalExecutionId":"not a checkpoint"}""";
        await ExecuteAsync(world.ConnectionString, $"""
            INSERT INTO automation.workflow_executions_state
                (execution_id, workflow_id, workflow_version, status, current_block_path, variables_json, last_transition_utc,
                 started_at_utc, version, parent_execution_id)
            VALUES ('{id}', '{world.WorkflowId}', 1, '{status}', '{node}', '{variables}', now() - interval '{minutesAgo} minutes', now(), 1,
                    {(parentExecutionId is { } parent ? $"'{parent}'" : "NULL")})
            """);
        return id;
    }

    private static async Task<Guid> SuspensionAsync(World world, Guid run, string status, string node, Guid stateExecutionId)
    {
        var id = Guid.NewGuid();
        await ExecuteAsync(world.ConnectionString, $$"""
            INSERT INTO automation.workflow_suspensions
                (id, execution_log_id, workflow_id, block_id, config_json, kind, state_payload_json, status, suspended_at_utc, timeout_at_utc)
            VALUES ('{{id}}', '{{run}}', '{{world.WorkflowId}}', '{{node}}', '{}', 0,
                    '{"ExecutionStateId":"{{stateExecutionId}}"}', '{{status}}', now(), now() + interval '1 day')
            """);
        return id;
    }

    private static Task DebugAsync(World world, Guid run)
    {
        var session = Guid.NewGuid();
        return ExecuteAsync(world.ConnectionString, $"""
            INSERT INTO automation.workflow_debug_sessions (id, workflow_id, workflow_execution_log_id, owner_user_id, status, created_at_utc, last_activity_utc)
            VALUES ('{session}', '{world.WorkflowId}', '{run}', '{TestDatabase.Owner}', 3, now(), now());
            INSERT INTO automation.workflow_debug_snapshots (id, debug_session_id, node_id, captured_at_utc)
            VALUES (gen_random_uuid(), '{session}', 'n', now());
            INSERT INTO automation.workflow_debug_blobs (key, content, written_at_utc) VALUES ('{session}', '\x01', now())
            """);
    }

    private static Task MachineRunAsync(World world, Guid id, string state, string? parkedKind, string? outcome) =>
        ExecuteAsync(world.ConnectionString, $"""
            INSERT INTO automation.machine_runs
                (execution_id, workflow_id, state, parked_kind, outcome, revision, wait_sequence, image, history_cursor,
                 owner_user_id, start_kind, trace_mode, record_log_entries, admitted_at, finished_at, updated_at)
            VALUES ('{id}', '{world.WorkflowId}', '{state}', {(parkedKind is null ? "NULL" : $"'{parkedKind}'")},
                    {(outcome is null ? "NULL" : $"'{outcome}'")}, 1, 0, '\x01', '', '{TestDatabase.Owner}', 0, 0, false, now(),
                    {(outcome is null ? "NULL" : "now()")}, now())
            """);

    private static async Task<string?> KeptAsync(World world)
    {
        var runs = string.Join(", ", world.Finished.Concat(world.UnfinishedMachine).Concat(world.FinishedMachine).Select(id => $"'{id}'"));
        return await TextAsync(world.ConnectionString, $"""
            SELECT string_agg(line, E'\n' ORDER BY line) FROM (
                SELECT (to_jsonb(log) - 'result_outputs_json')::text AS line FROM automation.workflow_execution_logs AS log WHERE id IN ({runs})
                UNION ALL SELECT to_jsonb(entry)::text FROM automation.workflow_execution_log_entries AS entry WHERE "ExecutionLogId" IN ({runs})
                UNION ALL SELECT to_jsonb(run)::text FROM automation.machine_runs AS run
            ) AS kept
            """);
    }

    private static Task<string?> EverythingAsync(string connectionString) => TextAsync(connectionString, """
        SELECT string_agg(line, E'\n' ORDER BY line) FROM (
            SELECT to_jsonb(log)::text AS line FROM automation.workflow_execution_logs AS log
            UNION ALL SELECT to_jsonb(entry)::text FROM automation.workflow_execution_log_entries AS entry
            UNION ALL SELECT to_jsonb(run)::text FROM automation.machine_runs AS run
            UNION ALL SELECT format('%s.%s', table_name, column_name) FROM information_schema.columns WHERE table_schema = 'automation'
            UNION ALL SELECT "MigrationId" FROM automation."__WorkflowMigrationsHistory"
        ) AS everything
        """);

    private static async Task MigrateAsync(string connectionString, string? target)
    {
        await using var context = new WorkflowDbContext(new DbContextOptionsBuilder<WorkflowDbContext>()
            .UseNpgsql(connectionString).UseWorkflowPostgreSqlSchema().Options);
        await context.GetService<IMigrator>().MigrateAsync(target);
    }

    private static Task ExecuteAsync(string connectionString, string sql) => TestDatabase.ExecuteSqlAsync(connectionString, sql);

    private static async Task<string?> TextAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return (await command.ExecuteScalarAsync())?.ToString();
    }

    private static async Task<List<Guid>> IdsAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var ids = new List<Guid>();
        while (await reader.ReadAsync())
            ids.Add(reader.GetGuid(0));
        return ids;
    }
}
