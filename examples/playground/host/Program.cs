#pragma warning disable RWMACHINE001

using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Playground.Host;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.AspNetCore;
using ReeveWorkflow.Blocks;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Editor;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;
using ReeveWorkflow.TestHosting;

const string OperatorHeader = "X-Dispatch-Operator";

var builder = WebApplication.CreateBuilder(args);
var connectionString = Required("PLAYGROUND_POSTGRES");
var pageRoot = Path.GetFullPath(Required("PLAYGROUND_STATIC_ROOT"));
if (!Directory.Exists(pageRoot))
    throw new InvalidOperationException($"PLAYGROUND_STATIC_ROOT names {pageRoot}, which is not a directory.");

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IWorkflowBlockFactory, EchoJsonBlockFactory>();
builder.Services.AddSingleton<IWorkflowBlockFactory, RequireLabelBlockFactory>();
builder.Services.AddSingleton<IWorkflowBlockFactory, EnumFieldBlockFactory>();
builder.Services.AddStandardWorkflowBlocks();
builder.Services.AddSingleton<IWorkflowSecretCodec, EphemeralSecretCodec>();
builder.Services.AddWorkflows(workflows =>
{
    workflows.Seams.ExpressionNamespaces.Add(new WorkflowExpressionNamespace(
        "e2e", 1, new TestNamespaceStaticCheck(),
        (_, _) => Task.FromResult<IExpressionNamespaceResolver>(new TestNamespaceResolver())));
    workflows.ConfigureDbContext(context => context.UseNpgsql(connectionString));
})
    .AddPostgreSqlSchema()
    .AddWorkflowEditor()
    .AddWorkflowEngine(engine => engine.TraceMode = WorkflowTraceMode.Full);
builder.Services.AddScoped<IWorkflowExecuteStarter, MachineExecuteStarter>();

var app = builder.Build();
await app.Services.EnsureWorkflowsDatabaseAsync(WorkflowDatabaseMode.MigrateThenVerify);

app.MapTestPage(pageRoot);
app.Use((context, next) =>
{
    if (Guid.TryParse(context.Request.Headers[OperatorHeader], out var operatorId))
    {
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, operatorId.ToString())], "operator-header"));
    }

    return next(context);
});

app.MapGet("/health", () => Results.Ok());
app.MapWorkflowApi("api/workflows").AllowAnonymous();
app.MapWorkflowEditorApi("api/workflows").AllowAnonymous();
app.MapWorkflowBlockApi("api/workflow-blocks").AllowAnonymous();
app.MapWorkflowExpressionApi("api/expressions").AllowAnonymous();

await app.RunAsync();

static string Required(string name) =>
    Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
        ? value
        : throw new InvalidOperationException($"Set {name} before starting this host.");
