#pragma warning disable RWMACHINE001

using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;
using ReeveWorkflow.Machine;

namespace Dispatch.Host.Tests;

[Collection(TwoInstanceCollection.Name), DropTestDatabases]
[Trait("Category", "Docker")]
public sealed class WorkflowHistoryOnPostgresTests(ClusterBackends backends)
{
    private static readonly DateTimeOffset Start = new(2026, 12, 17, 10, 30, 0, TimeSpan.Zero);

    private static readonly Guid Owner = Guid.Parse("44444444-4444-4444-4444-444444444444");

    private static readonly MachineHistoryOptions Options = new(Owner, null, WorkflowStartKind.Manual, WorkflowTraceMode.Full, true);

    [Fact]
    public async Task The_migration_adds_the_history_columns_and_leaves_the_steps_table_a_hypertable()
    {
        var run = await RunAsync("dispatch_history_migration");

        (await ScalarAsync(run.ConnectionString, """
            SELECT string_agg(format('%s.%s %s %s %s', table_name, column_name, data_type, is_nullable, coalesce(column_default, '')), ';' ORDER BY table_name, column_name)
            FROM information_schema.columns
            WHERE table_schema = 'automation'
              AND ((table_name = 'workflow_execution_logs' AND column_name IN ('owner_user_id', 'start_chain', 'start_kind'))
                OR (table_name IN ('execution_node_log', 'workflow_execution_log_entries') AND column_name = 'AttemptNumber')
                OR (table_name = 'execution_node_log' AND column_name = 'CallStackJson'))
            """)).Should().Be(
            "execution_node_log.AttemptNumber integer NO 1;execution_node_log.CallStackJson jsonb YES ;workflow_execution_log_entries.AttemptNumber integer NO 1;"
            + "workflow_execution_logs.owner_user_id uuid YES ;workflow_execution_logs.start_chain jsonb YES ;workflow_execution_logs.start_kind integer YES ");
        (await ScalarAsync(run.ConnectionString, """
            SELECT hypertable_name FROM timescaledb_information.hypertables WHERE hypertable_schema = 'automation'
            """)).Should().Be("execution_node_log");
    }

    [Fact]
    public async Task A_row_the_one_x_executor_writes_reads_back_with_no_owner_chain_or_kind_and_attempt_one_under_its_steps()
    {
        var run = await RunAsync("dispatch_history_one_x");
        await using (var db = Context(run.ConnectionString))
        {
            var log = new WorkflowExecutionLog(run.ExecutionId, null, run.WorkflowId, run.VersionId, null, WorkflowExecutionStatus.Running, Start);
            db.WorkflowExecutionLogs.Add(log);
            db.WorkflowExecutionSteps.Add(new WorkflowExecutionStep(Guid.NewGuid(), log.Id, "a", "script", Start, Start, 0, WorkflowExecutionStepStatus.Succeeded, 0, null, null, null, null));
            db.WorkflowExecutionLogEntries.Add(new WorkflowExecutionLogEntry(Guid.NewGuid(), log.Id, "a", "script", LogEntryLevel.Info, "m", null, null, null, Start));
            await db.SaveChangesAsync();
        }

        await using var read = Context(run.ConnectionString);
        var row = await read.WorkflowExecutionLogs.SingleAsync(log => log.Id == run.ExecutionId);
        (row.OwnerUserId, row.StartChainJson, row.StartKind, row.AttemptNumber).Should().Be((null, null, null, 1));
        (await read.WorkflowExecutionSteps.SingleAsync()).AttemptNumber.Should().Be(1);
        (await read.WorkflowExecutionLogEntries.SingleAsync()).AttemptNumber.Should().Be(1);
    }

    [Fact]
    public async Task A_step_keeps_its_call_stack_and_a_step_a_host_of_1_9_0_writes_reads_with_none()
    {
        var run = await RunAsync("dispatch_history_call_stack");
        const string Stack = """[{"node": "c"}]""";
        await using (var db = Context(run.ConnectionString))
        {
            var log = new WorkflowExecutionLog(run.ExecutionId, null, run.WorkflowId, run.VersionId, null, WorkflowExecutionStatus.Running, Start);
            db.WorkflowExecutionLogs.Add(log);
            db.WorkflowExecutionSteps.Add(new WorkflowExecutionStep(Guid.NewGuid(), log.Id, "called", "script", Start, Start, 0, WorkflowExecutionStepStatus.Succeeded, 0, null, null, null, null)
            {
                CallStackJson = Stack,
            });
            await db.SaveChangesAsync();
        }

        await ExecuteAsync(run.ConnectionString, $"""
            INSERT INTO automation.execution_node_log ("Id", "ExecutionLogId", "NodeId", "NodeType", "StartedAt", "EndedAt", "DurationMs", "Status", "SortOrder", "AttemptNumber")
            VALUES ('{Guid.NewGuid()}', '{run.ExecutionId}', 'older', 'script', '{Start:O}', '{Start:O}', 0, {(int)WorkflowExecutionStepStatus.Succeeded}, 1, 1)
            """);

        await using var read = Context(run.ConnectionString);
        (await read.WorkflowExecutionSteps.OrderBy(step => step.SortOrder).Select(step => new { step.NodeId, step.CallStackJson }).ToListAsync())
            .Should().Equal(new { NodeId = "called", CallStackJson = (string?)Stack }, new { NodeId = "older", CallStackJson = (string?)null });
    }

    [Fact]
    public async Task The_read_api_answers_the_attempts_call_stacks_and_grant_of_a_machine_run_and_none_of_them_for_a_1x_run()
    {
        var run = await RunAsync("dispatch_history_read_api");
        const string Stack = """[{"node": "c"}]""";
        var granted = Start.AddSeconds(1);
        await using var services = new ServiceCollection()
            .AddDbContext<WorkflowDbContext>(db => db.UseNpgsql(run.ConnectionString).UseWorkflowPostgreSqlSchema())
            .BuildServiceProvider();
        var store = new EfMachineRunStore(services.GetRequiredService<IServiceScopeFactory>());
        var opened = MachineHistoryProjection.Project([Started(run, 1)], MachineHistoryCursor.Initial, Options);
        await store.AdmitAsync(new MachineRunAdmission(
            run.ExecutionId, run.WorkflowId, [1], "{}", Owner, null, WorkflowStartKind.Manual, WorkflowTraceMode.Full, true, Start,
            [new MachineRunPin(run.WorkflowId, run.VersionId)]));
        (await store.DecideAsync(run.ExecutionId, granted, _ => new MachineRunHistory(opened.Batch, opened.Cursor.ToJson())))
            .Should().BeOfType<MachineRunDecision.Granted>();
        var retried = MachineHistoryProjection.Project(
        [
            new RunFinished(Start, 1, WorkflowExecutionStatus.Failed, "boom", null, null, true, Start), Started(run, 2),
            new NodeLogged(Start, 2, MachineNodePath.Of("x"), "script", LogEntryLevel.Info, "hello", null, Stack),
            Finished(run, 2, "x", 0) with { CallStackJson = Stack },
        ], opened.Cursor, Options).Batch;
        var oneX = Guid.NewGuid();
        await using (var db = Context(run.ConnectionString))
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await WorkflowHistoryWriter.StageAsync(db, retried);
            var log = new WorkflowExecutionLog(oneX, null, run.WorkflowId, run.VersionId, null, WorkflowExecutionStatus.Running, Start);
            db.WorkflowExecutionLogs.Add(log);
            db.WorkflowExecutionSteps.Add(new WorkflowExecutionStep(Guid.NewGuid(), oneX, "a", "script", Start, Start, 0, WorkflowExecutionStepStatus.Succeeded, 0, null, null, null, null));
            db.WorkflowExecutionLogEntries.Add(new WorkflowExecutionLogEntry(Guid.NewGuid(), oneX, "a", "script", LogEntryLevel.Info, "m", null, null, null, Start));
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        await using var read = Context(run.ConnectionString);
        var catalog = new WorkflowCatalog(read, null!, null!, null!);
        var machine = await catalog.GetExecutionAsync(Owner, run.WorkflowId, run.ExecutionId);
        var replay = await catalog.GetExecutionReplayAsync(Owner, run.WorkflowId, run.ExecutionId);
        var old = await catalog.GetExecutionAsync(Owner, run.WorkflowId, oneX);

        machine.GrantedAtUtc.Should().Be(granted);
        machine.Steps.Select(step => (step.AttemptNumber, step.CallStackJson)).Should().Equal((2, Stack));
        machine.Entries.Select(entry => (entry.AttemptNumber, entry.CallStackJson)).Should().Equal((2, Stack));
        replay.Should().BeEquivalentTo(machine.Steps);
        old.GrantedAtUtc.Should().BeNull();
        old.Steps.Select(step => (step.AttemptNumber, step.CallStackJson)).Should().Equal((1, null));
        old.Entries.Select(entry => entry.AttemptNumber).Should().Equal(1);

        await ExecuteAsync(run.ConnectionString, $"DELETE FROM automation.machine_runs WHERE execution_id = '{run.ExecutionId}'");
        (await catalog.GetExecutionAsync(Owner, run.WorkflowId, run.ExecutionId)).GrantedAtUtc.Should().BeNull();
    }

    [Fact]
    public async Task Rows_land_only_when_the_callers_transaction_commits()
    {
        var run = await RunAsync("dispatch_history_commit");
        var first = MachineHistoryProjection.Project(FirstAttempt(run, retry: false), MachineHistoryCursor.Initial, Options);
        await using var db = Context(run.ConnectionString);
        await using var transaction = await db.Database.BeginTransactionAsync();

        await WorkflowHistoryWriter.StageAsync(db, first.Batch);
        await db.SaveChangesAsync();

        (await CountsAsync(run.ConnectionString)).Should().Be((0, 0, 0), "the test saved inside a transaction nobody had committed yet");
        await transaction.CommitAsync();
        (await CountsAsync(run.ConnectionString)).Should().Be((1, 2, 1));
    }

    [Fact]
    public async Task Nothing_lands_when_the_callers_transaction_rolls_back()
    {
        var run = await RunAsync("dispatch_history_rollback");
        var first = MachineHistoryProjection.Project(FirstAttempt(run, retry: false), MachineHistoryCursor.Initial, Options);
        await using (var db = Context(run.ConnectionString))
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await WorkflowHistoryWriter.StageAsync(db, first.Batch);
            await db.SaveChangesAsync();
            await transaction.RollbackAsync();
        }

        (await CountsAsync(run.ConnectionString)).Should().Be((0, 0, 0));
    }

    [Fact]
    public async Task A_context_with_no_open_transaction_is_refused_by_name_before_anything_is_staged()
    {
        var run = await RunAsync("dispatch_history_no_transaction");
        var first = MachineHistoryProjection.Project(FirstAttempt(run, retry: false), MachineHistoryCursor.Initial, Options);
        await using var db = Context(run.ConnectionString);

        var refused = async () => await WorkflowHistoryWriter.StageAsync(db, first.Batch);

        (await refused.Should().ThrowAsync<WorkflowHistoryWriteException>()).Which.Code.Should().Be(WorkflowHistoryWriteRules.TransactionRequired);
        db.ChangeTracker.Entries().Should().BeEmpty();
        (await CountsAsync(run.ConnectionString)).Should().Be((0, 0, 0));
    }

    [Fact]
    public async Task A_run_with_two_attempts_over_several_commits_reads_back_in_sort_order_with_its_attempt_numbers_under_one_row()
    {
        var run = await RunAsync("dispatch_history_attempts");
        var commits = new List<IReadOnlyList<MachineEvent>>
        {
            FirstAttempt(run, retry: true),
            new MachineEvent[] { Started(run, 2), Finished(run, 2, "a", 0), Finished(run, 2, "b", 0) },
            new MachineEvent[] { new RunFinished(Start.AddSeconds(9), 2, WorkflowExecutionStatus.Succeeded, null, null, Map("""{"Result":"done"}"""), false, null) },
        };
        var cursor = MachineHistoryCursor.Initial;
        var statuses = new List<(WorkflowExecutionStatus Status, int Attempt)>();

        foreach (var commit in commits)
        {
            var result = MachineHistoryProjection.Project(commit, MachineHistoryCursor.FromJson(cursor.ToJson()), Options);
            cursor = result.Cursor;
            await using var db = Context(run.ConnectionString);
            await using var transaction = await db.Database.BeginTransactionAsync();
            await WorkflowHistoryWriter.StageAsync(db, result.Batch);
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
            await using var read = Context(run.ConnectionString);
            var row = await read.WorkflowExecutionLogs.SingleAsync();
            statuses.Add((row.Status, row.AttemptNumber));
        }

        statuses.Should().Equal(
            (WorkflowExecutionStatus.Running, 1), (WorkflowExecutionStatus.Running, 2), (WorkflowExecutionStatus.Succeeded, 2));
        await using var final = Context(run.ConnectionString);
        var log = await final.WorkflowExecutionLogs.SingleAsync();
        (log.Id, log.OwnerUserId, log.StartKind, log.CompletedAtUtc, log.ErrorMessage).Should().Be(
            (run.ExecutionId, Owner, WorkflowStartKind.Manual, Start.AddSeconds(9), null));
        JsonSerializer.Deserialize<Dictionary<string, string>>(log.OutputsJson!)!["Result"].Should().Be("done");
        var steps = await final.WorkflowExecutionSteps.OrderBy(step => step.SortOrder).ToListAsync();
        steps.Select(step => (step.NodeId, step.SortOrder, step.AttemptNumber, step.Status)).Should().Equal(
        [
            ("a", 0, 1, WorkflowExecutionStepStatus.Succeeded), ("b", 1, 1, WorkflowExecutionStepStatus.Failed),
            ("a", 2, 2, WorkflowExecutionStepStatus.Succeeded), ("b", 3, 2, WorkflowExecutionStepStatus.Succeeded),
        ]);
        (await final.WorkflowExecutionLogEntries.OrderBy(entry => entry.Timestamp).ToListAsync()).Select(entry => (entry.Message, entry.AttemptNumber))
            .Should().Equal([("b failed", 1)]);
    }

    [Fact]
    public async Task A_change_to_a_row_that_is_missing_or_no_longer_running_is_refused_by_name()
    {
        var run = await RunAsync("dispatch_history_refusals");
        var changes = MachineHistoryProjection.Project([Started(run, 2)], MachineHistoryCursor.FromJson(
            MachineHistoryProjection.Project([Started(run, 1), new RunFinished(Start, 1, WorkflowExecutionStatus.Failed, "boom", null, null, true, Start)], MachineHistoryCursor.Initial, Options).Cursor.ToJson()), Options);
        await using (var db = Context(run.ConnectionString))
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            var missing = async () => await WorkflowHistoryWriter.StageAsync(db, changes.Batch);
            (await missing.Should().ThrowAsync<WorkflowHistoryWriteException>()).Which.Code.Should().Be(WorkflowHistoryWriteRules.RunMissing);
        }

        await ExecuteAsync(run.ConnectionString, $"""
            INSERT INTO automation.workflow_execution_logs (id, workflow_id, workflow_version_id, status, started_at_utc, attempt_number)
            VALUES ('{run.ExecutionId}', '{run.WorkflowId}', '{run.VersionId}', {(int)WorkflowExecutionStatus.Cancelled}, now(), 1)
            """);
        await using var ended = Context(run.ConnectionString);
        await using var endedTransaction = await ended.Database.BeginTransactionAsync();
        var notRunning = async () => await WorkflowHistoryWriter.StageAsync(ended, changes.Batch);
        (await notRunning.Should().ThrowAsync<WorkflowHistoryWriteException>()).Which.Code.Should().Be(WorkflowHistoryWriteRules.RunNotRunning);
    }

    [Fact]
    public async Task A_batch_whose_rows_belong_to_another_run_than_its_run_is_refused_before_anything_is_staged()
    {
        var run = await RunAsync("dispatch_history_inconsistent");
        var batch = MachineHistoryProjection.Project(FirstAttempt(run, retry: false), MachineHistoryCursor.Initial, Options).Batch;
        await using var db = Context(run.ConnectionString);
        await using var transaction = await db.Database.BeginTransactionAsync();

        var otherRun = async () => await WorkflowHistoryWriter.StageAsync(db, batch with { RunId = Guid.NewGuid() });

        (await otherRun.Should().ThrowAsync<WorkflowHistoryWriteException>()).Which.Code.Should().Be(WorkflowHistoryWriteRules.BatchInconsistent);
        db.ChangeTracker.Entries().Should().BeEmpty();
    }

    [Fact]
    public async Task A_batch_that_only_adds_steps_to_a_row_that_is_missing_or_no_longer_running_is_refused_by_name()
    {
        var run = await RunAsync("dispatch_history_steps_only");
        var cursor = MachineHistoryProjection.Project([Started(run, 1)], MachineHistoryCursor.Initial, Options).Cursor;
        var stepsOnly = MachineHistoryProjection.Project([Finished(run, 1, "a", 0)], cursor, Options).Batch;
        stepsOnly.Opened.Should().BeNull();
        (stepsOnly.Attempt, stepsOnly.Ending).Should().Be((null, null));
        stepsOnly.Steps.Should().ContainSingle();
        await using (var db = Context(run.ConnectionString))
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            var missing = async () => await WorkflowHistoryWriter.StageAsync(db, stepsOnly);
            (await missing.Should().ThrowAsync<WorkflowHistoryWriteException>()).Which.Code.Should().Be(WorkflowHistoryWriteRules.RunMissing);
        }

        await ExecuteAsync(run.ConnectionString, $"""
            INSERT INTO automation.workflow_execution_logs (id, workflow_id, workflow_version_id, status, started_at_utc, attempt_number)
            VALUES ('{run.ExecutionId}', '{run.WorkflowId}', '{run.VersionId}', {(int)WorkflowExecutionStatus.Succeeded}, now(), 1)
            """);
        await using var ended = Context(run.ConnectionString);
        await using var endedTransaction = await ended.Database.BeginTransactionAsync();
        var notRunning = async () => await WorkflowHistoryWriter.StageAsync(ended, stepsOnly);
        (await notRunning.Should().ThrowAsync<WorkflowHistoryWriteException>()).Which.Code.Should().Be(WorkflowHistoryWriteRules.RunNotRunning);
    }

    private static IReadOnlyList<MachineEvent> FirstAttempt(RunIds run, bool retry)
    {
        var failed = new NodeFinished(
            Start.AddSeconds(2), 1, MachineNodePath.Of("b"), "script", WorkflowExecutionStepStatus.Failed, Start.AddSeconds(1), Start.AddSeconds(2), 1000, null, null,
            new MachineNodeError("b failed", null, """{"message":"b failed"}"""));
        MachineEvent[] events =
        [
            Started(run, 1), Finished(run, 1, "a", 0),
            new NodeLogged(Start.AddSeconds(2), 1, MachineNodePath.Of("b"), "script", LogEntryLevel.Error, "b failed", null),
            failed,
            new RunFinished(Start.AddSeconds(3), 1, WorkflowExecutionStatus.Failed, "b failed", null, null, retry, retry ? Start.AddSeconds(4) : null),
        ];
        return events;
    }

    private static RunStarted Started(RunIds run, int attempt) =>
        new(Start.AddSeconds(attempt * 3), attempt, run.ExecutionId, run.WorkflowId, run.VersionId, null, [], Start, null, null);

    private static NodeFinished Finished(RunIds run, int attempt, string node, int seconds) =>
        new(Start.AddSeconds(attempt * 3 + seconds), attempt, MachineNodePath.Of(node), "script", WorkflowExecutionStepStatus.Succeeded,
            Start.AddSeconds(attempt * 3 + seconds), Start.AddSeconds(attempt * 3 + seconds), 0, null, Map("""{"Out":"x"}"""), null);

    private static IReadOnlyDictionary<string, JsonElement> Map(string json) => JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;

    private async Task<RunIds> RunAsync(string database)
    {
        var connectionString = await backends.CreateDatabaseAsync(database);
        var workflowId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        await using (var db = Context(connectionString))
        {
            await db.Database.MigrateAsync();
            var now = DateTimeOffset.UtcNow;
            db.Workflows.Add(new Workflow(workflowId, "history", null, Owner, now));
            await db.SaveChangesAsync();
            db.WorkflowVersions.Add(new WorkflowVersion(versionId, workflowId, 1, "{}", null, null, Guid.NewGuid(), now, isPublished: true));
            await db.SaveChangesAsync();
        }

        return new RunIds(connectionString, Guid.NewGuid(), workflowId, versionId);
    }

    private static WorkflowDbContext Context(string connectionString) =>
        new(new DbContextOptionsBuilder<WorkflowDbContext>().UseNpgsql(connectionString).UseWorkflowPostgreSqlSchema().Options);

    private static async Task<(long Logs, long Steps, long Entries)> CountsAsync(string connectionString) =>
        (long.Parse(await ScalarAsync(connectionString, "SELECT count(*) FROM automation.workflow_execution_logs") ?? "0"),
         long.Parse(await ScalarAsync(connectionString, "SELECT count(*) FROM automation.execution_node_log") ?? "0"),
         long.Parse(await ScalarAsync(connectionString, "SELECT count(*) FROM automation.workflow_execution_log_entries") ?? "0"));

    private static async Task<string?> ScalarAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return (await command.ExecuteScalarAsync())?.ToString();
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private sealed record RunIds(string ConnectionString, Guid ExecutionId, Guid WorkflowId, Guid VersionId);
}
