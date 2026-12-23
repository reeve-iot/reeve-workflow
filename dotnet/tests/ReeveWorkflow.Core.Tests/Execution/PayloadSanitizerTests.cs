using System.Text.Json;
using ReeveWorkflow.Core.Tests.TestSupport;
using ReeveWorkflow.Abstractions;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using ReeveWorkflow.Core.Hosting.Defaults;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Execution;

namespace ReeveWorkflow.Core.Tests.Execution;

public sealed class PayloadSanitizerTests
{
    [Fact]
    public void Nested_secrets_inside_arrays_are_masked_without_changing_siblings()
    {
        var payload = new Dictionary<string, object?>
        {
            ["items"] = new object?[]
            {
                new Dictionary<string, object?> { ["secretValue"] = "hidden", ["label"] = "visible" }
            }
        };

        var json = PayloadSanitizer.SerializeAndSanitize(payload, 256);

        json.Should().NotBeNull();
        var root = JsonNode.Parse(json!)!;
        root["items"]![0]!["secretValue"]!.GetValue<string>().Should().Be("***");
        root["items"]![0]!["label"]!.GetValue<string>().Should().Be("visible");
    }

    [Fact]
    public void A_sensitive_key_holding_a_colon_shows_nothing_after_the_colon_at_any_depth()
    {
        var payload = new Dictionary<string, object?>
        {
            ["Authorization: Bearer x"] = "",
            ["Headers"] = new Dictionary<string, string> { ["Authorization: Bearer y"] = "", ["Accept: text/plain"] = "ok" },
        };

        var json = PayloadSanitizer.SerializeAndSanitize(payload, 256)!;

        json.Should().NotContain("Bearer");
        var root = JsonNode.Parse(json)!;
        root["Authorization:***"]!.GetValue<string>().Should().Be("***");
        root["Headers"]!["Authorization:***"]!.GetValue<string>().Should().Be("***");
        root["Headers"]!["Accept: text/plain"]!.GetValue<string>().Should().Be("ok");
    }

    [Fact]
    public void Masked_keys_keep_their_position_among_the_others()
    {
        var payload = new Dictionary<string, object?>
        {
            ["Headers"] = new Dictionary<string, string>
            {
                ["Accept"] = "a", ["Authorization"] = "x", ["X-Note"] = "n", ["Cookie: s=1"] = "", ["X-Last"] = "l",
            },
        };

        var root = JsonNode.Parse(PayloadSanitizer.SerializeAndSanitize(payload, 256)!)!;

        root["Headers"]!.AsObject().Select(entry => entry.Key).Should()
            .Equal("Accept", "Authorization", "X-Note", "Cookie:***", "X-Last");
        root["Headers"]!["Authorization"]!.GetValue<string>().Should().Be("***");
        root["Headers"]!["X-Last"]!.GetValue<string>().Should().Be("l");
    }

    [Fact]
    public void Nested_secrets_in_json_values_are_masked_and_json_text_remains_text()
    {
        var value = JsonNode.Parse("{\"nested\":[{\"api_key\":\"hidden\",\"ok\":1}]}")!;
        var payload = new Dictionary<string, object?>
        {
            ["value"] = value,
            ["text"] = "{\"secret\":\"keep-as-text\"}"
        };

        var root = JsonNode.Parse(PayloadSanitizer.SerializeAndSanitize(payload, 256)!)!;

        root["value"]!["nested"]![0]!["api_key"]!.GetValue<string>().Should().Be("***");
        root["value"]!["nested"]![0]!["ok"]!.GetValue<int>().Should().Be(1);
        root["text"]!.GetValue<string>().Should().Be("{\"secret\":\"keep-as-text\"}");
    }

    [Fact]
    public void Secrets_beyond_the_walk_limit_are_not_returned_for_clr_or_json_nodes()
    {
        object? clr = "hidden";
        for (var i = 0; i < 80; i++)
            clr = new Dictionary<string, object?> { ["layer"] = new object?[] { clr } };
        JsonNode json = JsonValue.Create("hidden")!;
        for (var i = 0; i < 80; i++)
            json = new JsonObject { ["layer"] = new JsonArray(json) };

        var clrJson = PayloadSanitizer.SerializeAndSanitize(new Dictionary<string, object?> { ["value"] = clr }, 1_000_000);
        var nodeJson = PayloadSanitizer.SerializeAndSanitize(new Dictionary<string, object?> { ["value"] = json }, 1_000_000);

        clrJson.Should().NotContain("hidden");
        nodeJson.Should().NotContain("hidden");
        clrJson.Should().Contain("\"[unserializable]\"");
        nodeJson.Should().Contain("\"[unserializable]\"");
    }

    [Fact]
    public void Sanitize_http_never_returns_a_too_deep_json_body_as_raw_text()
    {
        var body = "{\"layer\":" + new string('[', 70) + "{\"token\":\"hidden\"}" + new string(']', 70) + "}";

        var json = PayloadSanitizer.SanitizeHttp(null, null, body, 1_000_000);

        json.Should().NotContain("hidden");
        json.Should().Contain("\"[unserializable]\"");
    }

    [Fact]
    public void Sanitize_http_keeps_the_text_fallback_for_invalid_json_bodies()
    {
        const string body = "{this is not valid JSON";

        var json = PayloadSanitizer.SanitizeHttp(null, null, body, 1_000_000);

        JsonNode.Parse(json!)!["body"]!.GetValue<string>().Should().Be(body);
    }

    [Fact]
    public void Sanitize_http_fails_closed_when_json_exceeds_the_finite_parse_limit()
    {
        var body = new string('[', 140) + "{\"token\":\"hidden\"}" + new string(']', 140);

        var json = PayloadSanitizer.SanitizeHttp(null, null, body, 1_000_000);

        JsonNode.Parse(json!)!["body"]!.GetValue<string>().Should().Be("[unserializable]");
        json.Should().NotContain("hidden");
    }

    [Fact]
    public void Truncation_runs_after_nested_secret_masking()
    {
        var payload = new Dictionary<string, object?>
        {
            ["details"] = new Dictionary<string, object?>
            {
                ["secret"] = new string('x', 500)
            },
            ["note"] = new string('n', 100)
        };

        var json = PayloadSanitizer.SerializeAndSanitize(payload, 8);

        json.Should().Contain("\"secret\":\"***\"");
        json.Should().Contain("\"note\":\"nnnnnnnn...[truncated]\"");
    }

    [Fact]
    public async Task A_step_of_a_run_records_its_nested_input_values_masked()
    {
        var blocks = new OneBlock();
        var definition = new WorkflowDefinition
        {
            Nodes =
            [
                new()
                {
                    Id = "n",
                    BlockTypeId = OneBlock.Id,
                    Config = new Dictionary<string, JsonElement>
                    {
                        ["data"] = JsonSerializer.SerializeToElement(new[] { new { token = "input-secret", ok = "in" } }),
                    },
                },
            ],
            Edges = [],
        };

        var result = await MachineRuns.RunAsync(MachineRuns.Pinned(TestPrograms.Program(definition, blocks)), blocks);

        var data = result.Step("n").Inputs!["data"];
        data[0].GetProperty("token").GetString().Should().Be("***");
        data[0].GetProperty("ok").GetString().Should().Be("in");
    }

    private sealed class OneBlock : IWorkflowBlocks, IWorkflowBlockFactory, IWorkflowBlockPlugin
    {
        public const string Id = "echo";

        public string BlockTypeId => Id;
        public string DisplayName => Id;
        public string Description => "";
        public string Category => "test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [new("data", "data", PortValueType.Json, false)];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
        public IWorkflowBlockPlugin Create() => this;

        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());

        public IWorkflowBlockFactory? Find(string blockTypeId) => blockTypeId == Id ? this : null;
        public bool ContainsPrivilegedBlock(string? definitionJson) => false;
        public IReadOnlyCollection<IWorkflowBlockFactory> GetAll() => [this];
    }
}
