using System.Text.Json;
using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Tests.TestSupport;
using ReeveWorkflow.Machine;
using Xunit;

namespace ReeveWorkflow.Core.Tests.Execution;

public sealed class RunIsolationTests
{
    private const string Echo = "test.echo";

    [Fact]
    public async Task A_literal_on_an_edge_is_the_input_whatever_the_node_is_configured_with()
    {
        var definition = Chain();
        Literal(definition, """{"say":{"type":"literal","literalValue":"from the edge"}}""");
        var blocks = new Registry();

        await GraphRuns.RunAsync(GraphRuns.Unchecked(definition, blocks), blocks);

        blocks.Said.Should().Equal("from the edge", "from the edge");
    }

    [Theory]
    [InlineData("items", """["x","y"]""")]
    [InlineData("payload", """[{"value":"original"}]""")]
    public async Task A_literal_a_block_changed_is_fresh_on_the_next_run_of_the_same_compiled_workflow(string input, string literal)
    {
        var definition = Chain();
        Literal(definition, $$$"""{"{{{input}}}":{"type":"literal","literalValue":{{{literal}}}}}""");
        var blocks = new Registry();
        var compiled = GraphRuns.Unchecked(definition, blocks);

        await GraphRuns.RunAsync(compiled, blocks);
        var first = blocks.Received[input];
        if (first is System.Collections.IList { IsReadOnly: false, IsFixedSize: false } list)
            list.Add("added by a block");
        blocks.Received.Clear();
        await GraphRuns.RunAsync(compiled, blocks);

        JsonSerializer.Serialize(blocks.Received[input]).Should().Be(literal);
    }

    [Fact]
    public async Task A_wire_from_an_output_its_source_never_produced_leaves_the_configured_value()
    {
        var definition = Chain();
        definition.Nodes = [.. definition.Nodes.Select(node => node.Id == "b" ? Saying("b", "kept") : node)];
        definition.Edges = [.. definition.Edges!.Select(edge => edge.Id == "a-b"
            ? new WorkflowConnectionDefinition
            {
                Id = "a-b", SourceNodeId = "a", TargetNodeId = "b",
                Mappings = JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["say"] = new { type = "direct", sourceOutputName = "nothing" } })
            }
            : edge)];
        var blocks = new Registry();

        await GraphRuns.RunAsync(GraphRuns.Unchecked(definition, blocks), blocks);

        blocks.Said.Should().Equal("hello", "kept");
    }

    private static void Literal(WorkflowDefinition definition, string mappings) =>
        definition.Edges = [.. definition.Edges!.Select(edge => edge.Id == "start-a"
            ? new WorkflowConnectionDefinition
            {
                Id = "start-a", SourceNodeId = "start", TargetNodeId = "a", Mappings = JsonElement.Parse(mappings)
            }
            : edge)];

    private static WorkflowNodeDefinition Saying(string id, string word) => new()
    {
        Id = id, BlockTypeId = Echo,
        Config = new Dictionary<string, JsonElement> { ["say"] = JsonSerializer.SerializeToElement(word) }
    };

    private static WorkflowDefinition Chain() => new()
    {
        Nodes =
        [
            new WorkflowNodeDefinition { Id = "start", BlockTypeId = WorkflowGraphHelpers.WorkflowInputBlockTypeId },
            Saying("a", "hello"),
            new WorkflowNodeDefinition { Id = "b", BlockTypeId = Echo }
        ],
        Edges =
        [
            new WorkflowConnectionDefinition { Id = "start-a", SourceNodeId = "start", TargetNodeId = "a" },
            new WorkflowConnectionDefinition
            {
                Id = "a-b", SourceNodeId = "a", TargetNodeId = "b",
                Mappings = JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["say"] = new { type = "direct", sourceOutputName = "said" } })
            }
        ]
    };

    private sealed class Registry : IWorkflowBlocks, IWorkflowBlockFactory, IWorkflowBlockPlugin
    {
        public List<object?> Said { get; } = [];
        public Dictionary<string, object?> Received { get; } = [];
        public string BlockTypeId => Echo;
        public string DisplayName => Echo;
        public string Description => string.Empty;
        public string Category => "test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs =>
            [new("say", "say", PortValueType.String, false),
             new("items", "items", PortValueType.Of("Collection<String>?"), false),
             new("payload", "payload", PortValueType.Of("Json?"), false)];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [new("said", "said", PortValueType.String, false)];
        public bool IsIdempotent => true;
        public IWorkflowBlockPlugin Create() => this;
        public IWorkflowBlockFactory? Find(string blockTypeId) => blockTypeId == Echo ? this : null;
        public bool ContainsPrivilegedBlock(string? definitionJson) => false;
        public IReadOnlyCollection<IWorkflowBlockFactory> GetAll() => [this];

        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
        {
            Said.Add(inputs.GetValueOrDefault("say"));
            foreach (var (name, value) in inputs.Where(input => input.Value is not null))
                Received[name] = value;
            return Task.FromResult<IReadOnlyDictionary<string, object?>>(
                new Dictionary<string, object?> { ["said"] = inputs.GetValueOrDefault("say") });
        }
    }
}
