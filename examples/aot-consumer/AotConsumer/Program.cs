using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using AotConsumer;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.AspNetCore;
using ReeveWorkflow.Blocks;
using ReeveWorkflow.Core.Catalog;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Hosting.Defaults;
using ReeveWorkflow.Npgsql;

var connectionString = Environment.GetEnvironmentVariable("REEVE_AOT_POSTGRES") is { Length: > 0 } configured
    ? configured
    : throw new InvalidOperationException("Set REEVE_AOT_POSTGRES to the connection string of a PostgreSQL database the fixture may write to.");

var checks = new Checks(RuntimeFeature.IsDynamicCodeSupported ? "JIT" : "NativeAOT");
using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(2));
var cancellationToken = cancellation.Token;

var registry = new WorkflowTypeRegistry(
[
    WorkflowTypeRecord.For<Celsius>("Celsius") with
    {
        JsonTypeInfo = FixtureJsonContext.Default.Celsius,
        Claims = new HashSet<WorkflowCapability> { WorkflowCapability.Equatable, WorkflowCapability.JsonSerializable },
    },
]);
CheckVocabulary(checks, registry);

await CheckRunLockAsync(checks, connectionString, cancellationToken);

await using var dataSource = NpgsqlDataSource.Create(connectionString);
var store = new PostgresWorkflowStore(dataSource);
await store.CreateSchemaAsync(cancellationToken);

var ownerId = Guid.NewGuid();
var workflowId = Guid.NewGuid();
await store.SaveAsync(House.Workflow(workflowId, ownerId), cancellationToken);

var builder = WebApplication.CreateSlimBuilder();
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.WebHost.UseUrls("http://127.0.0.1:0");
builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.TypeInfoResolverChain.Insert(0, FixtureWebJsonContext.Default));
builder.Services.AddSingleton(store);
builder.Services.AddStandardWorkflowBlocks();
builder.Services.AddSingleton<IWorkflowBlockFactory, ThermometerBlockFactory>();
builder.Services.AddSingleton<IWorkflowBlocks>(sp => new RegisteredWorkflowBlocks(sp.GetServices<IWorkflowBlockFactory>()));
builder.Services.AddSingleton<IWorkflowRunScopeFactory>(sp => new FixtureRunScopes(store, sp));
builder.Services.AddSingleton(new CompilationOptions { TypeRegistry = registry });
builder.Services.AddSingleton(sp => new WorkflowCompilationService(
    sp.GetRequiredService<IWorkflowBlocks>(), sp.GetRequiredService<IWorkflowRunScopeFactory>(), sp.GetRequiredService<CompilationOptions>()));
builder.Services.AddSingleton<IWorkflowEngine>(sp => new WorkflowEngine(
    new WorkflowEngineSeams
    {
        RunScopes = sp.GetRequiredService<IWorkflowRunScopeFactory>(),
        Blocks = sp.GetRequiredService<IWorkflowBlocks>(),
        Compiler = sp.GetRequiredService<WorkflowCompilationService>(),
        ExecutionGate = AlwaysRunningExecutionGate.Instance,
        Metrics = NullWorkflowMetrics.Instance,
        NodeObserver = NullWorkflowNodeObserver.Instance,
    },
    new WorkflowEngineSettings { ReplicaId = "aot-fixture" },
    sp.GetRequiredService<ILoggerFactory>()));
builder.Services.AddSingleton<IWorkflowCatalog>(new FixtureCatalog(store));
builder.Services.AddSingleton(new ExpressionPreviewService());

await using var app = builder.Build();
app.Use((context, next) =>
{
    context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, ownerId.ToString())], "fixture"));
    return next(context);
});
app.MapWorkflowApi("api/workflows").AllowAnonymous();
app.MapWorkflowBlockApi("api/workflow-blocks").AllowAnonymous();
app.MapWorkflowExpressionApi("api/workflow-expressions").AllowAnonymous();
await app.StartAsync(cancellationToken);

var address = app.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.Single();
using var http = new HttpClient { BaseAddress = new Uri(address) };

await CheckBlockCatalogueAsync(checks, http, cancellationToken);
await CheckExpressionPreviewAsync(checks, http, cancellationToken);
await CheckRunAsync(checks, http, store, workflowId, cancellationToken);
await CheckRefusalsAsync(checks, http, workflowId, cancellationToken);

await app.StopAsync(cancellationToken);
return checks.Report();

static void CheckVocabulary(Checks checks, WorkflowTypeRegistry registry)
{
    var vocabulary = registry.Current;
    var celsius = PortTerm.Atom("Celsius");
    checks.Equal("Collection<Celsius> is a read-only list of Celsius", typeof(IReadOnlyList<Celsius>), vocabulary.ClrTypeOf(PortTerm.CollectionOf(celsius)));
    checks.Equal("Map<String,Celsius> is a read-only dictionary of Celsius", typeof(IReadOnlyDictionary<string, Celsius>), vocabulary.ClrTypeOf(PortTerm.MapOf(celsius)));
    checks.Equal("Celsius? is a nullable Celsius", typeof(Celsius?), vocabulary.ClrTypeOf(PortTerm.Atom("Celsius", isNullable: true)));

    var result = registry.Register("plugin:fixture", [new WorkflowTypeRecord("Fahrenheit", typeof(Fahrenheit))]);
    if (RuntimeFeature.IsDynamicCodeSupported)
    {
        checks.True("a value type registered with the constructor is accepted where code can be generated", result.Accepted);
    }
    else
    {
        var refusal = result.Refusals.SingleOrDefault();
        checks.Equal("a value type registered with the constructor is refused under NativeAOT",
            WorkflowRegistrationCodes.PortTypeRegistrationInvalid, refusal?.Code);
        checks.True("the refusal names the For<T> factory", refusal?.Message.Contains("WorkflowTypeRecord.For<Fahrenheit>(\"Fahrenheit\")", StringComparison.Ordinal) == true);
    }
}

static async Task CheckRunLockAsync(Checks checks, string connectionString, CancellationToken cancellationToken)
{
    var options = new NpgsqlWorkflowLockOptions { ConnectionString = connectionString, KeyPrefix = "aot-fixture:" };
    await using var first = new NpgsqlWorkflowRunLockProvider(options, NullLogger<NpgsqlWorkflowRunLockProvider>.Instance);
    await using var second = new NpgsqlWorkflowRunLockProvider(options, NullLogger<NpgsqlWorkflowRunLockProvider>.Instance);

    var key = Guid.NewGuid().ToString("N");
    var held = await first.TryAcquireAsync(key, cancellationToken);
    checks.True("the Npgsql run lock is taken on PostgreSQL", held is not null && await held.IsValidAsync(cancellationToken));
    checks.True("a second session cannot take a held run lock", await second.TryAcquireAsync(key, cancellationToken) is null);
    if (held is not null)
        await held.DisposeAsync();
    await using var again = await second.TryAcquireAsync(key, cancellationToken);
    checks.True("a released run lock can be taken again", again is not null);
}

static async Task CheckBlockCatalogueAsync(Checks checks, HttpClient http, CancellationToken cancellationToken)
{
    using var response = await http.GetAsync("api/workflow-blocks", cancellationToken);
    checks.Equal("the block catalogue answers 200", HttpStatusCode.OK, response.StatusCode);
    using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
    var thermometer = body.RootElement.EnumerateArray()
        .SingleOrDefault(block => block.GetProperty("blockTypeId").GetString() == ThermometerBlockFactory.TypeId);
    checks.True("the block catalogue lists the host's block", thermometer.ValueKind == JsonValueKind.Object);
    checks.True("the block catalogue lists the standard blocks", body.RootElement.EnumerateArray()
        .Any(block => block.GetProperty("blockTypeId").GetString() == "Expression"));
    if (thermometer.ValueKind == JsonValueKind.Object)
    {
        checks.Equal("the catalogue writes the host block's outputs", "latest,series,rooms,missing",
            string.Join(',', thermometer.GetProperty("outputs").EnumerateArray().Select(port => port.GetProperty("name").GetString())));
    }
}

static async Task CheckExpressionPreviewAsync(Checks checks, HttpClient http, CancellationToken cancellationToken)
{
    using var response = await http.PostAsync("api/workflow-expressions/preview", Json("""{ "expression": "1 + 2 * 3" }"""), cancellationToken);
    checks.Equal("the expression preview answers 200", HttpStatusCode.OK, response.StatusCode);
    using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
    checks.True("the expression preview evaluates", body.RootElement.GetProperty("ok").GetBoolean());
    checks.Json("the expression preview writes the value", "7", body.RootElement.GetProperty("value"));
}

static async Task CheckRunAsync(Checks checks, HttpClient http, PostgresWorkflowStore store, Guid workflowId, CancellationToken cancellationToken)
{
    using var response = await http.PostAsync(
        $"api/workflows/{workflowId}/execute", Json("""{ "inputParameters": { "label": "upstairs" }, "debugMode": false }"""), cancellationToken);
    var text = await response.Content.ReadAsStringAsync(cancellationToken);
    checks.Equal("the run answers 200", HttpStatusCode.OK, response.StatusCode, text);
    using var body = JsonDocument.Parse(text);
    checks.Json("the run's outputs are written over HTTP", House.ExpectedOutputs, body.RootElement);

    var run = await store.FindRunAsync(workflowId, cancellationToken);
    checks.Equal("the run is journalled on PostgreSQL as succeeded", "Succeeded", run?.Status);
    if (run?.OutputsJson is { } persisted)
    {
        using var stored = JsonDocument.Parse(persisted);
        checks.Json("the run's outputs come back from PostgreSQL as written", House.ExpectedStoredOutputs, stored.RootElement);
    }
    else
    {
        checks.True("the run's outputs are stored on PostgreSQL", false);
    }
}

static async Task CheckRefusalsAsync(Checks checks, HttpClient http, Guid workflowId, CancellationToken cancellationToken)
{
    using (var duplicate = await http.PostAsync(
        $"api/workflows/{workflowId}/execute", Json("""{ "inputParameters": { "label": "a", "label": "b" } }"""), cancellationToken))
    {
        var text = await duplicate.Content.ReadAsStringAsync(cancellationToken);
        checks.Equal("a body with a repeated member is a 400", HttpStatusCode.BadRequest, duplicate.StatusCode, text);
        using var problem = JsonDocument.Parse(text);
        checks.Json("the 400 is the compile problem with no diagnostics", "[]", problem.RootElement.GetProperty("diagnostics"));
    }

    using (var missing = await http.PostAsync($"api/workflows/{Guid.NewGuid()}/execute", Json("{}"), cancellationToken))
    {
        var text = await missing.Content.ReadAsStringAsync(cancellationToken);
        checks.Equal("an unknown workflow is a 404", HttpStatusCode.NotFound, missing.StatusCode, text);
        using var problem = JsonDocument.Parse(text);
        checks.JsonHas("the 404 is a problem document", """{ "status": 404, "detail": "Workflow not found" }""", problem.RootElement);
    }
}

static StringContent Json(string json) => new(json, Encoding.UTF8, new MediaTypeHeaderValue("application/json"));

public readonly record struct Fahrenheit(double Degrees);

internal static class House
{
    public const string ExpectedOutputs = """
        {
          "latest": { "degrees": 21.5 },
          "series": [ { "degrees": 19 }, { "degrees": 20.25 }, { "degrees": 21.5 } ],
          "rooms": { "kitchen": { "degrees": 22 }, "hall": { "degrees": 18.5 } },
          "missing": null,
          "label": "upstairs",
          "size": 7
        }
        """;

    public const string ExpectedStoredOutputs = """
        {
          "latest": { "Degrees": 21.5 },
          "series": [ { "Degrees": 19 }, { "Degrees": 20.25 }, { "Degrees": 21.5 } ],
          "rooms": { "kitchen": { "Degrees": 22 }, "hall": { "Degrees": 18.5 } },
          "missing": null,
          "label": "upstairs",
          "size": 7
        }
        """;

    public static StoredWorkflow Workflow(Guid workflowId, Guid ownerId) => new(
        workflowId, Guid.NewGuid(), ownerId, "House", Definition,
        """[{ "name": "label", "type": "String", "isRequired": true }]""",
        """
        [
          { "name": "latest", "type": "Celsius", "isRequired": true },
          { "name": "series", "type": "Collection<Celsius>", "isRequired": true },
          { "name": "rooms", "type": "Map<String,Celsius>", "isRequired": true },
          { "name": "missing", "type": "Celsius?", "isRequired": false },
          { "name": "label", "type": "String", "isRequired": true },
          { "name": "size", "type": "Int", "isRequired": true }
        ]
        """,
        DateTimeOffset.UtcNow);

    private const string Definition = """
        {
          "nodes": [
            { "id": "start", "blockTypeId": "WorkflowInput", "position": { "x": 0, "y": 0 }, "configuration": {} },
            { "id": "thermometer", "blockTypeId": "fixture.thermometer", "position": { "x": 240, "y": 0 }, "configuration": {} },
            { "id": "size", "blockTypeId": "Expression", "position": { "x": 240, "y": 160 }, "configuration": { "Expression": "expr:1 + 2 * 3" } },
            { "id": "end", "blockTypeId": "WorkflowOutput", "position": { "x": 480, "y": 0 }, "configuration": {} }
          ],
          "edges": [
            { "id": "start-to-thermometer", "sourceNodeId": "start", "targetNodeId": "thermometer", "mappings": {} },
            { "id": "start-to-size", "sourceNodeId": "start", "targetNodeId": "size", "mappings": {} },
            {
              "id": "thermometer-to-end", "sourceNodeId": "thermometer", "targetNodeId": "end",
              "mappings": {
                "latest": { "type": "direct", "sourceOutputName": "latest" },
                "series": { "type": "direct", "sourceOutputName": "series" },
                "rooms": { "type": "direct", "sourceOutputName": "rooms" },
                "missing": { "type": "direct", "sourceOutputName": "missing" }
              }
            },
            {
              "id": "start-to-end", "sourceNodeId": "start", "targetNodeId": "end",
              "mappings": { "label": { "type": "direct", "sourceOutputName": "label" } }
            },
            {
              "id": "size-to-end", "sourceNodeId": "size", "targetNodeId": "end",
              "mappings": { "size": { "type": "direct", "sourceOutputName": "Result" } }
            }
          ]
        }
        """;
}

internal sealed class Checks(string runtime)
{
    private readonly List<string> failures = [];
    private int passed;

    public void True(string name, bool holds, string? detail = null) => Record(name, holds, detail);

    public void Equal<T>(string name, T expected, T actual, string? detail = null) =>
        Record(name, EqualityComparer<T>.Default.Equals(expected, actual), $"expected {expected}, got {actual}{(detail is null ? "" : $": {detail}")}");

    public void Json(string name, string expected, JsonElement actual)
    {
        using var wanted = JsonDocument.Parse(expected);
        Record(name, JsonElement.DeepEquals(wanted.RootElement, actual), $"expected {wanted.RootElement.GetRawText()}, got {actual.GetRawText()}");
    }

    public void JsonHas(string name, string expected, JsonElement actual)
    {
        using var wanted = JsonDocument.Parse(expected);
        Record(name, Contains(wanted.RootElement, actual), $"expected at least {wanted.RootElement.GetRawText()}, got {actual.GetRawText()}");
    }

    public int Report()
    {
        Console.WriteLine($"{runtime}: {passed} passed, {failures.Count} failed");
        foreach (var failure in failures)
            Console.WriteLine($"  FAILED {failure}");
        return failures.Count == 0 ? 0 : 1;
    }

    private static bool Contains(JsonElement expected, JsonElement actual) =>
        expected.ValueKind == JsonValueKind.Object && actual.ValueKind == JsonValueKind.Object
            ? expected.EnumerateObject().All(member => actual.TryGetProperty(member.Name, out var value) && Contains(member.Value, value))
            : JsonElement.DeepEquals(expected, actual);

    private void Record(string name, bool holds, string? detail)
    {
        if (holds)
            passed++;
        else
            failures.Add(detail is null ? name : $"{name} ({detail})");
    }
}
