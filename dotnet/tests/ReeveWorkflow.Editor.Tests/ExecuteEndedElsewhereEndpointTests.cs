using System.Net;
using System.Security.Claims;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Blocks;
using ReeveWorkflow.AspNetCore;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;

namespace ReeveWorkflow.Editor.Tests;

public sealed class ExecuteEndedElsewhereEndpointTests : IAsyncLifetime
{
    private static readonly Guid Owner = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-09-24T12:00:00Z");
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan TimeoutPatience = TimeSpan.FromSeconds(10);
    private const int RunTimeoutSeconds = 20;

    private readonly HoldBlock hold = new();
    private readonly SwitchableClock engineClock = new();
    private readonly Microsoft.Extensions.Time.Testing.FakeTimeProvider clock = new(T0);
    private SqliteConnection connection = null!;
    private WebApplication app = null!;
    private HttpClient client = null!;

    public async ValueTask InitializeAsync()
    {
        connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Error);
        builder.WebHost.UseSetting("urls", "http://127.0.0.1:0");
        builder.Services.AddStandardWorkflowBlocks();
        builder.Services.AddSingleton<IWorkflowBlockFactory>(hold);
        builder.Services.AddSingleton<TimeProvider>(engineClock);
        builder.Services.AddWorkflows(options =>
            {
                options.ConfigureDbContext(db => db.UseSqlite(connection));
                options.Defaults.ReplicaId = "replica-a";
            })
            .AddWorkflowEngine(options => options.RunHeartbeatInterval = TimeSpan.FromMilliseconds(20));

        app = builder.Build();
        app.Use((context, next) =>
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, Owner.ToString())], "test"));
            return next(context);
        });
        app.MapWorkflowApi("api/workflows").AllowAnonymous();

        using (var scope = app.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<WorkflowDbContext>().Database.EnsureCreatedAsync();

        await app.StartAsync();
        client = new HttpClient { BaseAddress = new Uri(app.Urls.First()), Timeout = Patience };
    }

    public async ValueTask DisposeAsync()
    {
        client.Dispose();
        await app.StopAsync();
        await app.DisposeAsync();
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task A_run_cancelled_in_the_store_while_a_block_runs_answers_499_and_the_block_is_stopped()
    {
        var id = await SeedAsync(timeoutSeconds: null);

        var response = client.PostAsync($"/api/workflows/{id}/execute", null);
        await hold.Entered.Task.WaitAsync(Patience);
        await CancelRowAsync(id);

        using var answered = await response.WaitAsync(Patience);
        answered.StatusCode.Should().Be((HttpStatusCode)499);
        await hold.Stopped.Task.WaitAsync(Patience);
        var row = await RowOfAsync(id);
        row.Status.Should().Be(WorkflowRunStateStatus.Cancelled);
        row.FailureReason.Should().Be("cancelled by the user");
        (await JournalStatusOfAsync(id)).Should().Be(WorkflowExecutionStatus.Running,
            "the row names the entry, so whoever cancelled the row closes it");
    }

    [Fact]
    public async Task A_parent_whose_child_run_timed_out_fails_its_node_and_answers_200_with_no_outputs()
    {
        engineClock.Use(clock);
        var child = await SeedAsync(timeoutSeconds: RunTimeoutSeconds);
        var parent = await SeedAsync(timeoutSeconds: null, CallGraph(child));

        var response = client.PostAsync($"/api/workflows/{parent}/execute", null);
        await hold.Entered.Task.WaitAsync(Patience);
        clock.Advance(TimeSpan.FromSeconds(RunTimeoutSeconds));

        using var answered = await response.WaitAsync(TimeoutPatience);
        answered.StatusCode.Should().Be(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await answered.Content.ReadAsStringAsync());
        body.RootElement.EnumerateObject().Should().BeEmpty();
        (await JournalStatusOfAsync(child)).Should().Be(WorkflowExecutionStatus.TimedOut);
        (await JournalStatusOfAsync(parent)).Should().Be(WorkflowExecutionStatus.Failed);
    }

    [Fact]
    public async Task A_parent_whose_child_run_was_cancelled_in_the_store_fails_its_node_and_answers_200_with_no_outputs()
    {
        var child = await SeedAsync(timeoutSeconds: null);
        var parent = await SeedAsync(timeoutSeconds: null, CallGraph(child));

        var response = client.PostAsync($"/api/workflows/{parent}/execute", null);
        await hold.Entered.Task.WaitAsync(Patience);
        await CancelRowAsync(child);

        using var answered = await response.WaitAsync(Patience);
        answered.StatusCode.Should().Be(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await answered.Content.ReadAsStringAsync());
        body.RootElement.EnumerateObject().Should().BeEmpty();
        (await JournalStatusOfAsync(child)).Should().Be(WorkflowExecutionStatus.Running,
            "the child row names its entry, so whoever cancelled the row closes it");
        (await JournalStatusOfAsync(parent)).Should().Be(WorkflowExecutionStatus.Failed);
    }

    [Fact]
    public async Task A_run_the_workflow_timeout_stopped_answers_200_with_no_outputs()
    {
        engineClock.Use(clock);
        var id = await SeedAsync(timeoutSeconds: RunTimeoutSeconds);

        var response = client.PostAsync($"/api/workflows/{id}/execute", null);
        await hold.Entered.Task.WaitAsync(Patience);
        clock.Advance(TimeSpan.FromSeconds(RunTimeoutSeconds));

        using var answered = await response.WaitAsync(TimeoutPatience);
        answered.StatusCode.Should().Be(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await answered.Content.ReadAsStringAsync());
        body.RootElement.EnumerateObject().Should().BeEmpty();
        await hold.Stopped.Task.WaitAsync(Patience);
    }

    private async Task<WorkflowRunStateRow> RowOfAsync(Guid workflowId)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkflowRunStateStore>();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
        var rowId = await db.WorkflowExecutionStates.AsNoTracking()
            .Where(state => state.WorkflowId == workflowId).Select(state => state.ExecutionId).SingleAsync();
        return (await store.GetAsync(rowId, CancellationToken.None))!;
    }

    private async Task<WorkflowExecutionStatus> JournalStatusOfAsync(Guid workflowId)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
        return await db.WorkflowExecutionLogs.AsNoTracking()
            .Where(log => log.WorkflowId == workflowId).Select(log => log.Status).SingleAsync();
    }

    private async Task CancelRowAsync(Guid workflowId)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkflowRunStateStore>();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
        var rowId = await db.WorkflowExecutionStates.AsNoTracking()
            .Where(state => state.WorkflowId == workflowId).Select(state => state.ExecutionId).SingleAsync();
        (await store.CompleteAsync(rowId, WorkflowRunStateStatus.Cancelled, "cancelled by the user", CancellationToken.None))
            .Should().BeTrue();
    }

    private async Task<Guid> SeedAsync(int? timeoutSeconds, string? graph = null)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
        var workflow = new Workflow(Guid.NewGuid(), "wf", null, Owner, T0, executionTimeoutSeconds: timeoutSeconds);
        var version = new WorkflowVersion(
            Guid.NewGuid(), workflow.Id, 1, graph ?? Graph(), null, null, Owner, T0, isPublished: true);
        db.Workflows.Add(workflow);
        db.WorkflowVersions.Add(version);
        await db.SaveChangesAsync();
        workflow.SetCurrentVersion(version, T0);
        await db.SaveChangesAsync();
        return workflow.Id;
    }

    private static readonly object Position = new { x = 0, y = 0 };

    private static string CallGraph(Guid child) => JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "start", blockTypeId = WorkflowGraphHelpers.WorkflowInputBlockTypeId, position = Position, configuration = new { } },
            new { id = "call", blockTypeId = "SubWorkflow", position = Position, configuration = new { WorkflowId = child.ToString() } }
        },
        edges = new object[] { new { id = "e", sourceNodeId = "start", targetNodeId = "call", mappings = new { } } }
    });

    private static string Graph() => JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "start", blockTypeId = WorkflowGraphHelpers.WorkflowInputBlockTypeId, position = Position, configuration = new { } },
            new { id = "hold", blockTypeId = HoldBlock.TypeId, position = Position, configuration = new { } }
        },
        edges = new object[] { new { id = "e", sourceNodeId = "start", targetNodeId = "hold", mappings = new { } } }
    });

    private sealed class SwitchableClock : TimeProvider
    {
        private volatile TimeProvider inner = System;

        public void Use(TimeProvider clock) => inner = clock;

        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

        public override long GetTimestamp() => inner.GetTimestamp();

        public override long TimestampFrequency => inner.TimestampFrequency;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            inner.CreateTimer(callback, state, dueTime, period);
    }

    private sealed class HoldBlock : IWorkflowBlockFactory, IWorkflowBlockPlugin
    {
        public const string TypeId = "hold";

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string BlockTypeId => TypeId;
        public string DisplayName => TypeId;
        public string Description => string.Empty;
        public string Category => "test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [];

        public IWorkflowBlockPlugin Create() => this;

        public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            finally
            {
                Stopped.TrySetResult();
            }

            return new Dictionary<string, object?>();
        }
    }
}
