#pragma warning disable RWMACHINE001

using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.AspNetCore;
using ReeveWorkflow.Blocks;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Editor;
using ReeveWorkflow.TestHosting;

namespace ReeveWorkflow.EntityFrameworkCore.PostgreSql.Tests;

internal sealed class EditorHost : IAsyncDisposable
{
    private readonly WebApplication app;
    private readonly HttpClient client;

    private EditorHost(WebApplication app)
    {
        this.app = app;
        client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
    }

    public IServiceProvider Services => app.Services;

    public static WebApplication Build(string connectionString, params string[] args) =>
        Build(connectionString, TimeProvider.System, _ => { }, args);

    private static WebApplication Build(
        string connectionString, TimeProvider clock, Action<IServiceCollection> configure, string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.WebHost.UseSetting("urls", "http://127.0.0.1:0");
        builder.Services.AddSingleton(clock);
        configure(builder.Services);
        builder.Services.AddSingleton<IWorkflowBlockFactory, StampBlockFactory>();
        builder.Services.AddStandardWorkflowBlocks();
        builder.Services.AddSingleton<IWorkflowSecretCodec, EphemeralSecretCodec>();
        builder.Services.AddWorkflows(workflows => workflows.ConfigureDbContext(db => db.UseNpgsql(connectionString)))
            .AddPostgreSqlSchema()
            .AddWorkflowEditor()
            .AddWorkflowEngine(engine => engine.TraceMode = WorkflowTraceMode.Full);
        builder.Services.AddScoped<IWorkflowExecuteStarter, MachineExecuteStarter>();

        var app = builder.Build();
        app.Use((context, next) =>
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, TestDatabase.Owner.ToString())], "test"));
            return next(context);
        });
        app.MapWorkflowApi("api/workflows").AllowAnonymous();
        app.MapWorkflowEditorApi("api/workflows").AllowAnonymous();
        return app;
    }

    public static async Task<EditorHost> StartAsync(
        string connectionString, TimeProvider? clock = null, Action<IServiceCollection>? configure = null)
    {
        await TestDatabase.MigrateAsync(connectionString);
        var app = Build(connectionString, clock ?? TimeProvider.System, configure ?? (_ => { }), []);
        await app.StartAsync();
        return new EditorHost(app);
    }

    public Task<EditorAnswer> ExecuteAsync(Guid workflowId) =>
        SendAsync(HttpMethod.Post, $"/api/workflows/{workflowId}/execute", new { debugMode = false });

    public async Task<EditorAnswer> SendAsync(HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
            request.Content = JsonContent.Create(body);

        using var response = await client.SendAsync(request);
        return new EditorAnswer(response.StatusCode, response.Headers.Location?.ToString(), await response.Content.ReadAsStringAsync());
    }

    public async ValueTask DisposeAsync()
    {
        client.Dispose();
        await app.StopAsync();
        await app.DisposeAsync();
    }
}

internal sealed record EditorAnswer(HttpStatusCode Status, string? Location, string Body)
{
    public JsonElement Json => JsonSerializer.Deserialize<JsonElement>(Body);
}

internal sealed class StampBlockFactory : IWorkflowBlockFactory
{
    public string BlockTypeId => "stamp";

    public string DisplayName => "Stamp";

    public string Description => "Answers its text in capitals.";

    public string Category => "Test";

    public IReadOnlyCollection<BlockPortDefinition> Inputs => [new("text", "Text", PortValueType.String, IsRequired: true)];

    public IReadOnlyCollection<BlockPortDefinition> Outputs => [new("stamp", "Stamp", PortValueType.String, IsRequired: true)];

    public bool IsIdempotent => true;

    public IWorkflowBlockPlugin Create() => new Plugin();

    private sealed class Plugin : IWorkflowBlockPlugin
    {
        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<string, object?>>(
                new Dictionary<string, object?> { ["stamp"] = inputs["text"]!.ToString()!.ToUpperInvariant() });
    }
}
