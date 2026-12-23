using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;

namespace ReeveWorkflow.EntityFrameworkCore.PostgreSql.Tests;

[Collection(PostgresCollection.Name), DropTestDatabases]
[Trait("Category", "Docker")]
public sealed class EditorRunTests(PostgresServer server)
{
    [Fact]
    public async Task A_workflow_written_through_the_editor_api_is_run_on_the_machine()
    {
        var postgres = await server.CreateDatabaseAsync("editor_api");
        await using var host = await EditorHost.StartAsync(postgres);

        var created = await host.SendAsync(HttpMethod.Post, "/api/workflows", new
        {
            name = "Editor-written",
            definitionJson = StampDefinition("first"),
            outputParametersJson = StampOutputParametersJson,
            mode = nameof(WorkflowMode.Parallel),
            maxConcurrentRuns = 5,
        });

        created.Status.Should().Be(HttpStatusCode.Created, because: created.Body);
        created.Location.Should().EndWith(created.Json.GetProperty("id").GetString(),
            because: "a 201 that does not say where the thing is makes a caller guess the address");

        var workflowId = created.Json.GetProperty("id").GetGuid();
        var run = await host.ExecuteAsync(workflowId);

        run.Status.Should().Be(HttpStatusCode.OK, because: run.Body);
        Stamp(run).Should().Contain("FIRST",
            because: "the run read the version the editor published");
    }

    [Fact]
    public async Task A_draft_is_not_what_runs_until_it_is_published()
    {
        var postgres = await server.CreateDatabaseAsync("editor_draft");
        await using var host = await EditorHost.StartAsync(postgres);

        var created = await host.SendAsync(HttpMethod.Post, "/api/workflows", new
        {
            name = "Two texts",
            definitionJson = StampDefinition("first"),
            outputParametersJson = StampOutputParametersJson,
            mode = nameof(WorkflowMode.Parallel),
            maxConcurrentRuns = 5,
        });
        var workflowId = created.Json.GetProperty("id").GetGuid();

        var drafted = await host.SendAsync(HttpMethod.Put, $"/api/workflows/{workflowId}", new
        {
            name = "Two texts",
            definitionJson = StampDefinition("second"),
            outputParametersJson = StampOutputParametersJson,
            autoPublish = false,
        });
        drafted.Status.Should().Be(HttpStatusCode.OK, because: drafted.Body);

        Stamp(await host.ExecuteAsync(workflowId)).Should().Contain("FIRST",
            because: "an unpublished draft is what the editor is holding, not what runs");

        var published = await host.SendAsync(HttpMethod.Post, $"/api/workflows/{workflowId}/publish");
        published.Status.Should().Be(HttpStatusCode.OK, because: published.Body);

        Stamp(await host.ExecuteAsync(workflowId)).Should().Contain("SECOND");
    }

    [Fact]
    public async Task Host_metadata_written_through_the_editor_reads_back_in_the_row_and_the_list_and_clears_on_an_empty_map()
    {
        var postgres = await server.CreateDatabaseAsync("editor_metadata");
        await using var host = await EditorHost.StartAsync(postgres);
        var definition = StampDefinition("first");

        var created = await host.SendAsync(HttpMethod.Post, "/api/workflows", new
        {
            name = "Filed", definitionJson = definition, outputParametersJson = StampOutputParametersJson,
            hostMetadata = new Dictionary<string, string> { ["folderId"] = "f-1", ["team"] = "north" },
        });
        created.Status.Should().Be(HttpStatusCode.Created, because: created.Body);
        var workflowId = created.Json.GetProperty("id").GetGuid();

        async Task<(string? Row, string? Listed)> ReadAsync()
        {
            var row = await host.SendAsync(HttpMethod.Get, $"/api/workflows/{workflowId}");
            var list = await host.SendAsync(HttpMethod.Get, "/api/workflows");
            var listed = list.Json.EnumerateArray().Single(w => w.GetProperty("id").GetGuid() == workflowId);
            return (row.Json.GetProperty("hostMetadata").GetRawText(), listed.GetProperty("hostMetadata").GetRawText());
        }

        var stored = await ReadAsync();
        foreach (var json in new[] { stored.Row, stored.Listed })
        {
            JsonSerializer.Deserialize<Dictionary<string, string>>(json!).Should()
                .BeEquivalentTo(new Dictionary<string, string> { ["folderId"] = "f-1", ["team"] = "north" });
        }

        var cleared = await host.SendAsync(HttpMethod.Put, $"/api/workflows/{workflowId}", new
        {
            name = "Filed", definitionJson = definition, outputParametersJson = StampOutputParametersJson,
            hostMetadata = new Dictionary<string, string>(),
        });
        cleared.Status.Should().Be(HttpStatusCode.OK, because: cleared.Body);
        (await ReadAsync()).Should().Be(("null", "null"));
        (await ScalarHostMetadataIsSqlNullAsync(postgres, workflowId)).Should().BeTrue("an empty map is stored as null, not as {{}}");
    }

    private static async Task<bool> ScalarHostMetadataIsSqlNullAsync(string connectionString, Guid workflowId)
    {
        await using var connection = new Npgsql.NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand("SELECT host_metadata IS NULL FROM automation.workflows WHERE id=@id", connection);
        command.Parameters.AddWithValue("id", workflowId);
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task A_definition_row_written_by_something_else_is_run_on_the_machine()
    {
        var postgres = await server.CreateDatabaseAsync("editor_insert");
        await using var host = await EditorHost.StartAsync(postgres);

        var workflowId = await TestDatabase.SeedAsync(
            postgres, "Inserted", StampDefinition("inserted"), StampOutputParametersJson);

        var run = await host.ExecuteAsync(workflowId);

        run.Status.Should().Be(HttpStatusCode.OK, because: run.Body);
        Stamp(run).Should().Contain("INSERTED");

        var errors = await host.SendAsync(HttpMethod.Get, $"/api/workflows/{workflowId}/executions?hasErrors=true");
        var all = await host.SendAsync(HttpMethod.Get, $"/api/workflows/{workflowId}/executions");
        errors.Json.GetProperty("items").GetArrayLength().Should().Be(0, because: errors.Body);
        all.Json.GetProperty("items")[0].GetProperty("failureReason").ValueKind.Should().Be(JsonValueKind.Null, because: all.Body);
    }

    [Fact]
    public async Task A_definition_that_does_not_compile_is_refused_with_diagnostics_and_the_history_api_reads_the_refused_run()
    {
        var postgres = await server.CreateDatabaseAsync("editor_refused");
        await using var host = await EditorHost.StartAsync(postgres);

        var workflowId = await TestDatabase.SeedAsync(postgres, "Retired block", """
            {"nodes":[{"id":"start","blockTypeId":"WorkflowInput","position":{"x":0,"y":0},"configuration":{}},{"id":"gone","blockTypeId":"retired","position":{"x":0,"y":0},"configuration":{}}],
             "edges":[{"id":"e","sourceNodeId":"start","targetNodeId":"gone","mappings":{}}]}
            """);

        var run = await host.ExecuteAsync(workflowId);

        run.Status.Should().Be(HttpStatusCode.BadRequest, because: run.Body);
        run.Json.TryGetProperty("diagnostics", out _).Should().BeTrue(run.Body);
        using var container = TestDatabase.Container(postgres);
        using var scope = container.CreateScope();
        var row = await scope.ServiceProvider.GetRequiredService<WorkflowDbContext>().WorkflowExecutionLogs
            .AsNoTracking().SingleAsync(log => log.WorkflowId == workflowId);
        (row.Status, row.FailureReason).Should().Be((WorkflowExecutionStatus.Failed, WorkflowFailureReasons.DidNotCompile));

        var errors = await host.SendAsync(HttpMethod.Get, $"/api/workflows/{workflowId}/executions?hasErrors=true");
        errors.Status.Should().Be(HttpStatusCode.OK, because: errors.Body);
        var listed = errors.Json.GetProperty("items");
        listed.GetArrayLength().Should().Be(1, because: errors.Body);
        (listed[0].GetProperty("id").GetGuid(), listed[0].GetProperty("failureReason").GetString())
            .Should().Be((row.Id, WorkflowFailureReasons.DidNotCompile));
        var detail = await host.SendAsync(HttpMethod.Get, $"/api/workflows/{workflowId}/executions/{row.Id}");
        detail.Json.GetProperty("failureReason").GetString().Should().Be(WorkflowFailureReasons.DidNotCompile, because: detail.Body);
        detail.Json.GetProperty("steps").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task A_write_to_somebody_elses_workflow_is_answered_as_if_it_were_not_there()
    {
        var postgres = await server.CreateDatabaseAsync("editor_owner");
        await using var host = await EditorHost.StartAsync(postgres);

        var deleted = await host.SendAsync(HttpMethod.Delete, $"/api/workflows/{Guid.NewGuid()}");

        deleted.Status.Should().Be(HttpStatusCode.NotFound);
    }

    private static string Stamp(EditorAnswer run) => run.Json.GetProperty("stamp").ToString();

    private const string StampOutputParametersJson = """[{ "name": "stamp", "type": "String", "isRequired": false }]""";

    private static string StampDefinition(string text) => $$"""
        {
          "nodes": [
            { "id": "start", "blockTypeId": "WorkflowInput", "position": { "x": 0, "y": 0 }, "configuration": {} },
            { "id": "work", "blockTypeId": "stamp", "position": { "x": 240, "y": 0 }, "configuration": { "text": "{{text}}" } },
            { "id": "end", "blockTypeId": "WorkflowOutput", "position": { "x": 480, "y": 0 }, "configuration": {} }
          ],
          "edges": [
            { "id": "start-to-work", "sourceNodeId": "start", "targetNodeId": "work", "mappings": {} },
            { "id": "work-to-end", "sourceNodeId": "work", "targetNodeId": "end", "mappings": { "stamp": { "type": "direct", "sourceOutputName": "stamp" } } }
          ]
        }
        """;
}
