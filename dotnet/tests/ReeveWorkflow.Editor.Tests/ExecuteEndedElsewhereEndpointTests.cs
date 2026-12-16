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

    private readonly HoldBlock hold = new();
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
        builder.Services.AddSingleton<IWorkflowBlockFactory>(hold);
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
    }

    [Fact]
    public async Task A_run_the_workflow_timeout_stopped_answers_200_with_no_outputs()
    {
        var id = await SeedAsync(timeoutSeconds: 1);

        using var answered = await client.PostAsync($"/api/workflows/{id}/execute", null).WaitAsync(Patience);

        answered.StatusCode.Should().Be(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await answered.Content.ReadAsStringAsync());
        body.RootElement.EnumerateObject().Should().BeEmpty();
        await hold.Stopped.Task.WaitAsync(Patience);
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

    private async Task<Guid> SeedAsync(int? timeoutSeconds)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
        var workflow = new Workflow(Guid.NewGuid(), "wf", null, Owner, T0, executionTimeoutSeconds: timeoutSeconds);
        var version = new WorkflowVersion(
            Guid.NewGuid(), workflow.Id, 1, Graph(), null, null, Owner, T0, isPublished: true);
        db.Workflows.Add(workflow);
        db.WorkflowVersions.Add(version);
        await db.SaveChangesAsync();
        workflow.SetCurrentVersion(version, T0);
        await db.SaveChangesAsync();
        return workflow.Id;
    }

    private static readonly object Position = new { x = 0, y = 0 };

    private static string Graph() => JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "start", blockTypeId = WorkflowGraphHelpers.WorkflowInputBlockTypeId, position = Position, configuration = new { } },
            new { id = "hold", blockTypeId = HoldBlock.TypeId, position = Position, configuration = new { } }
        },
        edges = new object[] { new { id = "e", sourceNodeId = "start", targetNodeId = "hold", mappings = new { } } }
    });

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
