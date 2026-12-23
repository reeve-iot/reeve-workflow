using System.Text.Json;
using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Tests.TestSupport;
using Xunit;

namespace ReeveWorkflow.Core.Tests.Execution;

public sealed class TriggerDataProjectionTests
{
    [Fact]
    public async Task Json_data_reaches_a_string_port_as_json_text_only_through_a_jsonText_projection()
    {
        object? received = null;
        var blocks = new TestBlocks(new StringBodyFactory(value => received = value), new TriggerDataFactory());
        var direct = Definition(new Dictionary<string, object> { ["Body"] = new { type = "direct", sourceOutputName = "TriggerData" } });
        var projected = Definition(new Dictionary<string, object>
        {
            ["Body"] = new { type = "direct", sourceOutputName = "TriggerData", projection = new { path = "$", mode = "jsonText" } },
        });

        WorkflowCompiler.Compile(direct, new CatalogueBlockShapeSource(blocks), CanvasSignature.Empty).Diagnostics
            .Select(d => $"{d.RuleId}@{d.NodeId}.{d.PortName}").Should().Equal("json-projection-invalid@request.Body");
        var program = WorkflowCompiler.Compile(projected, new CatalogueBlockShapeSource(blocks), CanvasSignature.Empty).Program!;

        await MachineRuns.RunAsync(MachineRuns.Pinned(program), blocks);

        received.Should().Be("{\"body\":{\"ok\":true}}");
    }

    private static WorkflowDefinition Definition(object mappings)
    {
        var json = $$$"""
            {"nodes":[{"id":"start","blockTypeId":"WorkflowInput","position":{"x":0,"y":0},"configuration":{}},
            {"id":"wait","blockTypeId":"test.wait","position":{"x":120,"y":0},"configuration":{}},
            {"id":"request","blockTypeId":"test.request","position":{"x":240,"y":0},"configuration":{}}],
            "edges":[{"id":"start-wait","sourceNodeId":"start","targetNodeId":"wait","mappings":{}},
            {"id":"wait-request","sourceNodeId":"wait","targetNodeId":"request","mappings":{{{JsonSerializer.Serialize(mappings)}}}}]}
            """;
        return StoredWorkflowDocument.Read(json, out var fault)?.Definition ?? throw new InvalidOperationException(fault!.Describe());
    }

    private sealed class TestBlocks(params IWorkflowBlockFactory[] factories) : IWorkflowBlocks
    {
        public IWorkflowBlockFactory? Find(string blockTypeId) => factories.FirstOrDefault(f => f.BlockTypeId == blockTypeId);
        public bool ContainsPrivilegedBlock(string? definitionJson) => false;
        public IReadOnlyCollection<IWorkflowBlockFactory> GetAll() => factories;
    }

    private sealed class TriggerDataFactory : IWorkflowBlockFactory, IWorkflowBlockPlugin
    {
        public string BlockTypeId => "test.wait";
        public string DisplayName => "test.wait";
        public string Description => string.Empty;
        public string Category => "test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [new("TriggerData", "TriggerData", PortValueType.Of("Json?"), false)];
        public IWorkflowBlockPlugin Create() => this;

        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<string, object?>>(
                new Dictionary<string, object?> { ["TriggerData"] = JsonElement.Parse("""{"body": {"ok": true}}""") });
    }

    private sealed class StringBodyFactory(Action<object?> received) : IWorkflowBlockFactory
    {
        public string BlockTypeId => "test.request";
        public string DisplayName => "test.request";
        public string Description => string.Empty;
        public string Category => "test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [new("Body", "Body", PortValueType.String, false)];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
        public bool IsIdempotent => true;
        public IWorkflowBlockPlugin Create() => new BodyBlock(received);
    }

    private sealed class BodyBlock(Action<object?> received) : IWorkflowBlockPlugin
    {
        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
        {
            received(inputs["Body"]);
            return Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());
        }
    }
}
