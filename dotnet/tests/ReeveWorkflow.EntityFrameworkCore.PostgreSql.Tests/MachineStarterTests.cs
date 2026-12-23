using System.Net;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.AspNetCore;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.Machine;

namespace ReeveWorkflow.EntityFrameworkCore.PostgreSql.Tests;

[Collection(PostgresCollection.Name), DropTestDatabases]
[Trait("Category", "Docker")]
public sealed class MachineStarterTests(PostgresServer server)
{
    [Fact]
    public async Task A_run_that_outlives_its_workflows_timeout_ends_timed_out()
    {
        var postgres = await server.CreateDatabaseAsync("starter_timeout");
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var host = await StartAsync(postgres, new TestBlock("slow", () =>
        {
            clock.Advance(TimeSpan.FromMinutes(2));
            return Task.CompletedTask;
        }), clock);
        var workflowId = await TestDatabase.SeedAsync(postgres, "Slow", TwoSteps("slow"));
        await ChangeAsync(postgres, workflowId, workflow =>
            workflow.Update(workflow.Name, null, DateTimeOffset.UtcNow, executionTimeoutSeconds: 60));

        await host.ExecuteAsync(workflowId);

        (await StatusesAsync(postgres, workflowId)).Should().Equal(WorkflowExecutionStatus.TimedOut);
    }

    [Fact]
    public async Task A_run_whose_block_fails_once_succeeds_on_the_workflows_second_attempt()
    {
        var postgres = await server.CreateDatabaseAsync("starter_retry");
        var clock = new BackoffClock(TimeSpan.FromHours(1));
        var calls = 0;
        await using var host = await StartAsync(postgres, new TestBlock("flaky", () =>
            ++calls == 1 ? Task.FromException(new InvalidOperationException("Once.")) : Task.CompletedTask), clock);
        var workflowId = await TestDatabase.SeedAsync(postgres, "Flaky", Definition("flaky"));
        await ChangeAsync(postgres, workflowId, workflow => workflow.Update(
            workflow.Name, null, DateTimeOffset.UtcNow,
            retryPolicyJson: """{"maxAttempts":2,"backoffStrategy":"fixed","initialDelayMs":3600000}"""));
        var run = host.ExecuteAsync(workflowId);
        await await Task.WhenAny(clock.BackingOff, run);

        clock.Advance(TimeSpan.FromHours(1));
        await run;

        using var container = TestDatabase.Container(postgres);
        using var scope = container.CreateScope();
        var row = await scope.ServiceProvider.GetRequiredService<WorkflowDbContext>().WorkflowExecutionLogs
            .AsNoTracking().SingleAsync(log => log.WorkflowId == workflowId);
        (row.Status, row.AttemptNumber).Should().Be((WorkflowExecutionStatus.Succeeded, 2));
    }

    [Fact]
    public async Task A_call_of_a_workflow_with_a_run_policy_of_its_own_is_refused_by_name()
    {
        var postgres = await server.CreateDatabaseAsync("starter_callee_policy");
        await using var host = await EditorHost.StartAsync(postgres);
        var child = await TestDatabase.SeedAsync(postgres, "Child", Definition("WorkflowOutput"));
        await ChangeAsync(postgres, child, workflow =>
            workflow.Update(workflow.Name, null, DateTimeOffset.UtcNow, executionTimeoutSeconds: 60));
        var parent = await TestDatabase.SeedAsync(postgres, "Parent", Calling(child));

        var start = () => ExecuteDirectlyAsync(host, parent, default);

        (await start.Should().ThrowAsync<MachineLinkException>()).Which.Code.Should().Be(MachineLinkRules.CalleeRunPolicy);
    }

    [Fact]
    public async Task A_run_whose_caller_goes_away_ends_cancelled()
    {
        var postgres = await server.CreateDatabaseAsync("starter_abort");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await StartAsync(postgres, new TestBlock("hold", () =>
        {
            entered.TrySetResult();
            return release.Task;
        }));
        var workflowId = await TestDatabase.SeedAsync(postgres, "Held", Definition("hold"));
        using var caller = new CancellationTokenSource();
        var run = ExecuteDirectlyAsync(host, workflowId, caller.Token);
        await await Task.WhenAny(entered.Task, run);

        await caller.CancelAsync();
        await run;

        (await StatusesAsync(postgres, workflowId)).Should().Equal(WorkflowExecutionStatus.Cancelled);
    }

    [Fact]
    public async Task A_start_that_gets_no_place_is_answered_409_and_leaves_nothing_in_the_way_of_the_next()
    {
        var postgres = await server.CreateDatabaseAsync("starter_no_place");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await StartAsync(postgres, new TestBlock("hold", () =>
        {
            entered.TrySetResult();
            return release.Task;
        }));
        var workflowId = await TestDatabase.SeedAsync(postgres, "One place", Definition("hold"));
        await ChangeAsync(postgres, workflowId, workflow => workflow.ConfigureConcurrency(
            WorkflowMode.Queued, 1, 5, WorkflowOverflowBehavior.Error, DateTimeOffset.UtcNow));
        var first = host.ExecuteAsync(workflowId);
        await await Task.WhenAny(entered.Task, first);

        var refused = await host.ExecuteAsync(workflowId);
        release.SetResult();
        await first;
        var next = await host.ExecuteAsync(workflowId);

        refused.Status.Should().Be(HttpStatusCode.Conflict, because: refused.Body);
        next.Status.Should().Be(HttpStatusCode.OK, because: next.Body);
        await using var scope = host.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<IMachineRunStore>().ListUnfinishedAsync(workflowId, default))
            .Should().BeEmpty();
    }

    [Fact]
    public async Task A_callee_whose_owner_may_not_script_refuses_the_whole_start()
    {
        var postgres = await server.CreateDatabaseAsync("starter_scripting");
        await using var host = await StartAsync(postgres, new TestBlock("script", () => Task.CompletedTask, privileged: true));
        var child = await TestDatabase.SeedAsync(postgres, "Script", Definition("script"));
        var parent = await TestDatabase.SeedAsync(postgres, "Parent", Calling(child));

        var run = await host.ExecuteAsync(parent);

        run.Status.Should().Be(HttpStatusCode.Forbidden, because: run.Body);
        (await StatusesAsync(postgres, parent)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_callee_with_import_warnings_refuses_the_whole_start()
    {
        var postgres = await server.CreateDatabaseAsync("starter_callee_warnings");
        await using var host = await EditorHost.StartAsync(postgres);
        var child = await TestDatabase.SeedAsync(postgres, "Imported", Definition("WorkflowOutput"));
        await ChangeAsync(postgres, child, workflow => workflow.SetImportWarnings("""["missing"]"""));
        var parent = await TestDatabase.SeedAsync(postgres, "Parent", Calling(child));

        var start = () => ExecuteDirectlyAsync(host, parent, default);

        (await start.Should().ThrowAsync<WorkflowValidationException>()).Which.Message.Should().Contain(child.ToString());
        (await StatusesAsync(postgres, parent)).Should().BeEmpty();
    }

    private static Task<EditorHost> StartAsync(string postgres, TestBlock block, TimeProvider? clock = null) =>
        EditorHost.StartAsync(postgres, clock, services => services.AddSingleton<IWorkflowBlockFactory>(block));

    private static async Task ExecuteDirectlyAsync(EditorHost host, Guid workflowId, CancellationToken cancellationToken)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IWorkflowExecuteStarter>().ExecuteAsync(
            new WorkflowExecuteStart(workflowId, TestDatabase.Owner, null, true), cancellationToken);
    }

    private static async Task ChangeAsync(string postgres, Guid workflowId, Action<Workflow> change)
    {
        using var container = TestDatabase.Container(postgres);
        using var scope = container.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
        change(await db.Workflows.SingleAsync(found => found.Id == workflowId));
        await db.SaveChangesAsync();
    }

    private static async Task<List<WorkflowExecutionStatus>> StatusesAsync(string postgres, Guid workflowId)
    {
        using var container = TestDatabase.Container(postgres);
        using var scope = container.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<WorkflowDbContext>().WorkflowExecutionLogs
            .AsNoTracking().Where(log => log.WorkflowId == workflowId).Select(log => log.Status).ToListAsync();
    }

    private static string Definition(string blockTypeId) => $$$"""
        {"nodes":[{"id":"start","blockTypeId":"WorkflowInput","position":{"x":0,"y":0},"configuration":{}},
                  {"id":"work","blockTypeId":"{{{blockTypeId}}}","position":{"x":240,"y":0},"configuration":{}}],
         "edges":[{"id":"e","sourceNodeId":"start","targetNodeId":"work","mappings":{}}]}
        """;

    private static string TwoSteps(string blockTypeId) => $$$"""
        {"nodes":[{"id":"start","blockTypeId":"WorkflowInput","position":{"x":0,"y":0},"configuration":{}},
                  {"id":"first","blockTypeId":"{{{blockTypeId}}}","position":{"x":240,"y":0},"configuration":{}},
                  {"id":"second","blockTypeId":"{{{blockTypeId}}}","position":{"x":480,"y":0},"configuration":{}}],
         "edges":[{"id":"a","sourceNodeId":"start","targetNodeId":"first","mappings":{}},
                  {"id":"b","sourceNodeId":"first","targetNodeId":"second","mappings":{}}]}
        """;

    private static string Calling(Guid callee) => $$$"""
        {"nodes":[{"id":"start","blockTypeId":"WorkflowInput","position":{"x":0,"y":0},"configuration":{}},
                  {"id":"call","blockTypeId":"SubWorkflow","position":{"x":240,"y":0},"configuration":{"WorkflowId":"{{{callee}}}"}}],
         "edges":[{"id":"e","sourceNodeId":"start","targetNodeId":"call","mappings":{}}]}
        """;

    private sealed class BackoffClock(TimeSpan atLeast) : FakeTimeProvider(DateTimeOffset.UtcNow)
    {
        private readonly TaskCompletionSource backingOff = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task BackingOff => backingOff.Task;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime > atLeast / 2)
                backingOff.TrySetResult();
            return timer;
        }
    }

    private sealed class TestBlock(string id, Func<Task> run, bool privileged = false) : IWorkflowBlockFactory
    {
        public string BlockTypeId => id;

        public string DisplayName => id;

        public string Description => id;

        public string Category => "Test";

        public IReadOnlyCollection<BlockPortDefinition> Inputs => [];

        public IReadOnlyCollection<BlockPortDefinition> Outputs => [];

        public bool IsIdempotent => true;

        public bool IsPrivileged => privileged;

        public IWorkflowBlockPlugin Create() => new Plugin(run);

        private sealed class Plugin(Func<Task> run) : IWorkflowBlockPlugin
        {
            public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
                IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
            {
                await run().WaitAsync(cancellationToken);
                return new Dictionary<string, object?>();
            }
        }
    }
}
