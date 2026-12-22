#pragma warning disable RWMACHINE001

using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;

namespace Dispatch.Host.Tests;

[Collection(TwoInstanceCollection.Name), DropTestDatabases]
[Trait("Category", "Docker")]
public sealed class MachineRunPinsOnPostgresTests(ClusterBackends backends)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);

    private static readonly Guid Owner = Guid.Parse("55555555-5555-5555-5555-555555555555");

    [Fact]
    public async Task The_versions_an_image_pins_are_written_with_the_admission_and_found_again()
    {
        var world = await WorldAsync("dispatch_pins_admission", WorkflowMode.Parallel);
        var callee = Guid.NewGuid();
        var pins = new[] { new MachineRunPin(world.WorkflowId, world.VersionId), new MachineRunPin(callee, Guid.NewGuid()) };

        var id = await world.AdmitAsync(pins);

        (await world.PinCountAsync(id)).Should().Be(2);
        (await world.Store.FindPinnedAsync(null, [world.WorkflowId])).Should().Equal(new MachineRunPinned(id, pins[0].WorkflowId, pins[0].VersionId));
    }

    [Fact]
    public async Task An_admission_with_no_pins_or_a_repeated_pin_is_refused_by_name_and_writes_nothing()
    {
        var world = await WorldAsync("dispatch_pins_invalid", WorkflowMode.Parallel);
        var pin = new MachineRunPin(world.WorkflowId, world.VersionId);

        var none = async () => await world.AdmitAsync([]);
        var repeated = async () => await world.AdmitAsync([pin, pin]);

        (await none.Should().ThrowAsync<MachineRunStoreException>()).Which.Code.Should().Be(MachineRunStoreRules.PinsInvalid);
        (await repeated.Should().ThrowAsync<MachineRunStoreException>()).Which.Code.Should().Be(MachineRunStoreRules.PinsInvalid);
        (await world.Store.ListUnfinishedAsync(null)).Should().BeEmpty();
        (await world.CountAsync("SELECT count(*) FROM automation.machine_run_pins")).Should().Be(0);
    }

    [Fact]
    public async Task The_pins_of_a_run_are_gone_once_it_finishes_by_a_commit_and_stay_while_it_walks_or_parks()
    {
        var world = await WorldAsync("dispatch_pins_finish", WorkflowMode.Parallel);
        var id = await world.AdmitAsync();
        var kept = await world.AdmitAsync();
        var granted = (await world.Store.DecideAsync(id, Now, world.Opening)).Should().BeOfType<MachineRunDecision.Granted>().Subject;
        var parked = await CommitAsync(world, id, granted.Row.Revision, new MachineRunTarget.Parked(MachineRunParkedKind.Sleep, []));
        (await world.PinCountAsync(id)).Should().Be(1);
        var walking = await CommitAsync(world, id, parked.Row.Revision, new MachineRunTarget.Running());
        (await world.PinCountAsync(id)).Should().Be(1);

        await CommitAsync(world, id, walking.Row.Revision, new MachineRunTarget.Finished(MachineRunOutcome.Completed));

        (await world.PinCountAsync(id)).Should().Be(0);
        (await world.PinCountAsync(kept)).Should().Be(1);
        (await world.Store.FindPinnedAsync([world.VersionId], null)).Select(pinned => pinned.ExecutionId).Should().Equal(kept);
    }

    [Fact]
    public async Task The_pins_of_a_run_cancelled_while_pending_are_gone()
    {
        var world = await WorldAsync("dispatch_pins_cancel", WorkflowMode.Parallel);
        var id = await world.AdmitAsync();
        var kept = await world.AdmitAsync();

        (await world.Store.CancelPendingAsync(id, Now)).Should().BeOfType<MachineRunCancellation.Cancelled>();

        (await world.PinCountAsync(id)).Should().Be(0);
        (await world.PinCountAsync(kept)).Should().Be(1);
    }

    [Fact]
    public async Task The_pins_of_a_run_the_budget_refuses_go_with_its_row()
    {
        var world = await WorldAsync("dispatch_pins_refused", WorkflowMode.Single);
        var first = await world.AdmitAsync();
        var second = await world.AdmitAsync();
        await world.Store.DecideAsync(first, Now, world.Opening);

        (await world.Store.DecideAsync(second, Now, world.Opening)).Should().BeOfType<MachineRunDecision.Refused>();

        (await world.Store.FindAsync(second)).Should().BeNull();
        (await world.PinCountAsync(second)).Should().Be(0);
        (await world.PinCountAsync(first)).Should().Be(1);
    }

    [Fact]
    public async Task Unfinished_runs_are_found_by_a_pinned_version_or_by_any_version_of_a_workflow_and_finished_runs_are_not()
    {
        var world = await WorldAsync("dispatch_pins_query", WorkflowMode.Parallel);
        var calleeWorkflow = Guid.NewGuid();
        var calleeVersion = Guid.NewGuid();
        var otherVersion = Guid.NewGuid();
        var root = new MachineRunPin(world.WorkflowId, world.VersionId);
        var withCallee = await world.AdmitAsync([root, new MachineRunPin(calleeWorkflow, calleeVersion)]);
        var otherVersionOfCallee = await world.AdmitAsync([root, new MachineRunPin(calleeWorkflow, otherVersion)]);
        var rootOnly = await world.AdmitAsync([root]);
        var finished = await world.AdmitAsync([new MachineRunPin(calleeWorkflow, calleeVersion)]);
        await world.Store.CancelPendingAsync(finished, Now);

        var byVersion = await world.Store.FindPinnedAsync([calleeVersion], null);
        var byWorkflow = await world.Store.FindPinnedAsync(null, [calleeWorkflow]);
        var both = await world.Store.FindPinnedAsync([otherVersion], [world.WorkflowId]);

        byVersion.Should().Equal(new MachineRunPinned(withCallee, calleeWorkflow, calleeVersion));
        byWorkflow.Should().Equal(
            new MachineRunPinned(withCallee, calleeWorkflow, calleeVersion),
            new MachineRunPinned(otherVersionOfCallee, calleeWorkflow, otherVersion));
        both.Should().HaveCount(4);
        both.Select(pinned => pinned.ExecutionId).Distinct().Should().Equal(withCallee, otherVersionOfCallee, rootOnly);
        (await world.Store.FindPinnedAsync(null, null)).Should().BeEmpty();
        (await world.Store.FindPinnedAsync([], [])).Should().BeEmpty();
        (await world.Store.FindPinnedAsync([Guid.NewGuid()], [Guid.NewGuid()])).Should().BeEmpty();
    }

    [Fact]
    public async Task The_pins_of_a_start_that_a_newer_restart_stands_aside_at_its_decision_go_with_its_row()
    {
        var world = await WorldAsync("dispatch_pins_stand_aside_decide", WorkflowMode.Restart);
        var holder = await world.AdmitAsync();
        var older = await world.AdmitAsync();
        var newer = await world.AdmitAsync();
        await world.Store.DecideAsync(holder, Now, world.Opening);
        await world.Store.DecideAsync(older, Now, world.Opening);

        var decision = await world.Store.DecideAsync(newer, Now, world.Opening);

        decision.Should().BeOfType<MachineRunDecision.RestartPending>().Which.StoodAside.Select(row => row.ExecutionId).Should().Equal(older);
        (await world.PinCountAsync(older)).Should().Be(0);
        (await world.PinCountAsync(newer)).Should().Be(1);
        (await world.PinCountAsync(holder)).Should().Be(1);
    }

    [Fact]
    public async Task The_pins_of_a_start_that_a_promotion_stands_aside_go_with_its_row()
    {
        var world = await WorldAsync("dispatch_pins_stand_aside_promote", WorkflowMode.Queued, concurrent: 1);
        var holder = await world.AdmitAsync();
        var older = await world.AdmitAsync();
        var newer = await world.AdmitAsync();
        var granted = (await world.Store.DecideAsync(holder, Now, world.Opening)).Should().BeOfType<MachineRunDecision.Granted>().Subject;
        (await world.Store.DecideAsync(older, Now, world.Opening)).Should().BeOfType<MachineRunDecision.Queued>();
        (await world.Store.DecideAsync(newer, Now, world.Opening)).Should().BeOfType<MachineRunDecision.Queued>();
        await world.ExecuteAsync($"UPDATE automation.workflows SET mode = {(int)WorkflowMode.Restart} WHERE id = '{world.WorkflowId}'");
        await CommitAsync(world, holder, granted.Row.Revision, new MachineRunTarget.Finished(MachineRunOutcome.Completed));

        var promotion = await world.Store.PromoteAsync(world.WorkflowId, Now, world.Opening);

        promotion.StoodAside.Select(row => row.ExecutionId).Should().Equal(older);
        promotion.Granted.Select(grant => grant.Row.ExecutionId).Should().Equal(newer);
        (await world.PinCountAsync(older)).Should().Be(0);
        (await world.PinCountAsync(newer)).Should().Be(1);
    }

    [Fact]
    public async Task Deleting_a_workflow_removes_the_pins_of_its_own_runs_and_leaves_the_pins_that_name_it_as_a_callee()
    {
        var world = await WorldAsync("dispatch_pins_workflow_delete", WorkflowMode.Parallel);
        var other = await world.NewWorkflowAsync();
        var own = await world.AdmitAsync();
        var caller = await world.AdmitAsync(otherWorkflow: other, pins: [new MachineRunPin(other, Guid.NewGuid()), new MachineRunPin(world.WorkflowId, world.VersionId)]);

        await world.ExecuteAsync($"DELETE FROM automation.workflows WHERE id = '{world.WorkflowId}'");

        (await world.CountAsync("SELECT count(*) FROM automation.machine_runs")).Should().Be(1);
        (await world.PinCountAsync(own)).Should().Be(0);
        (await world.PinCountAsync(caller)).Should().Be(2);
        (await world.Store.FindPinnedAsync(null, [world.WorkflowId])).Select(pinned => pinned.ExecutionId).Should().Equal(caller);
    }

    private static async Task<MachineRunCommitResult.Committed> CommitAsync(World world, Guid id, long revision, MachineRunTarget target) =>
        (await world.Store.CommitAsync(new MachineRunCommit(id, revision, [1, 2, 3], target, null, Now)))
            .Should().BeOfType<MachineRunCommitResult.Committed>().Subject;

    private async Task<World> WorldAsync(string database, WorkflowMode mode, int concurrent = 5)
    {
        var connectionString = await backends.CreateDatabaseAsync(database);
        var workflowId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var services = new ServiceCollection()
            .AddDbContext<WorkflowDbContext>(options => options.UseNpgsql(connectionString).UseWorkflowPostgreSqlSchema())
            .BuildServiceProvider();
        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
            await db.Database.MigrateAsync();
            db.Workflows.Add(new Workflow(workflowId, "run pins", null, Guid.NewGuid(), Now));
            await db.SaveChangesAsync();
            db.WorkflowVersions.Add(new WorkflowVersion(versionId, workflowId, 1, "{}", null, null, Guid.NewGuid(), Now, isPublished: true));
            await db.SaveChangesAsync();
        }

        await ExecuteAsync(connectionString, $"""
            UPDATE automation.workflows SET mode = {(int)mode}, max_concurrent_runs = {concurrent}, max_queued_runs = 10, overflow_behavior = {(int)WorkflowOverflowBehavior.Drop}
            WHERE id = '{workflowId}'
            """);
        await ExecuteAsync(connectionString, $"INSERT INTO automation.machine_run_budgets (workflow_id) VALUES ('{workflowId}')");
        return new World(connectionString, workflowId, versionId, new EfMachineRunStore(services.GetRequiredService<IServiceScopeFactory>()), services);
    }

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

    private sealed record World(string ConnectionString, Guid WorkflowId, Guid VersionId, EfMachineRunStore Store, IServiceProvider Services)
    {
        public MachineRunHistory Opening(MachineRunSnapshot snapshot)
        {
            var log = new WorkflowExecutionLog(snapshot.Row.ExecutionId, null, WorkflowId, VersionId, null, WorkflowExecutionStatus.Running, Now);
            return new MachineRunHistory(new WorkflowHistoryBatch(snapshot.Row.ExecutionId, log, null, null, [], []), "opened");
        }

        public async Task<Guid> NewWorkflowAsync()
        {
            var id = Guid.NewGuid();
            await using var scope = Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
            db.Workflows.Add(new Workflow(id, "caller", null, Guid.NewGuid(), Now));
            await db.SaveChangesAsync();
            return id;
        }

        public Task ExecuteAsync(string sql) => MachineRunPinsOnPostgresTests.ExecuteAsync(ConnectionString, sql);

        public async Task<Guid> AdmitAsync(IReadOnlyList<MachineRunPin>? pins = null, Guid? otherWorkflow = null)
        {
            var id = Guid.NewGuid();
            await Store.AdmitAsync(new MachineRunAdmission(
                id, otherWorkflow ?? WorkflowId, [1], "{}", Owner, null, WorkflowStartKind.Manual, WorkflowTraceMode.Full, true, Now,
                pins ?? [new MachineRunPin(WorkflowId, VersionId)]));
            return id;
        }

        public async Task<long> CountAsync(string sql) => long.Parse((await ScalarAsync(ConnectionString, sql))!);

        public Task<long> PinCountAsync(Guid executionId) => CountAsync($"SELECT count(*) FROM automation.machine_run_pins WHERE execution_id = '{executionId}'");
    }
}
