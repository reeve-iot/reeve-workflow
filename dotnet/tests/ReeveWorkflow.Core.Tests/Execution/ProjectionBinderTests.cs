using System.Text.Json;
using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting.Defaults;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Tests.TestSupport;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace ReeveWorkflow.Core.Tests.Execution;

public sealed class ProjectionBinderTests
{
    private const string Payload = """{"a": 1, "items": [1, 2], "name": "n"}""";

    [Fact]
    public async Task A_projection_delivers_its_node_in_the_inputs_CLR_type()
    {
        var seen = await RunAsync(("A", "Int", true, "$.a", null));

        seen["sink"]["A"].Should().BeOfType<long>().Which.Should().Be(1L);
    }

    [Fact]
    public async Task A_collection_projection_is_converted_to_the_inputs_term()
    {
        var seen = await RunAsync(("Values", "Collection<Number>", true, "$.items[*]", null));

        seen["sink"]["Values"].Should().BeOfType<List<double>>().Which.Should().Equal(1.0, 2.0);
    }

    [Fact]
    public async Task Nothing_found_for_a_nullable_input_leaves_it_absent()
    {
        var seen = await RunAsync(("B", "Int?", false, "$.b", null));

        seen["sink"].Should().NotContainKey("B");
    }

    [Fact]
    public async Task An_absent_source_key_is_absent_at_the_wire()
    {
        var seen = await RunAsync(("B", "Int?", false, "$", "Missing"));

        seen["sink"].Should().NotContainKey("B");
    }

    [Theory]
    [InlineData("$.b", "Int", "value-absent")]
    [InlineData("$.name", "Int", "narrowing")]
    public async Task A_failed_projection_fails_the_receiver_under_its_policy(string path, string term, string category)
    {
        var error = await ErrorOfTheSinkAsync(("In", term, true, path, null));

        error.GetProperty("code").GetString().Should().Be(WorkflowErrorCodes.JsonProjectionFailed);
        error.GetProperty("category").GetString().Should().Be(category);
        error.GetProperty("message").GetString().Should().Contain($"the path '{path}'")
            .And.NotContain(WorkflowErrorCodes.JsonProjectionFailed, "_error.code carries the code");
    }

    [Fact]
    public async Task A_projection_whose_path_multiplies_its_nodes_past_the_budget_fails_the_receiver_as_too_large()
    {
        var path = "$" + string.Concat(Enumerable.Repeat("[" + string.Join(",", Enumerable.Repeat("*", 200)) + "]", 2));

        var error = await ErrorOfTheSinkAsync(("In", "Collection<Int>", true, path, null));

        error.GetProperty("code").GetString().Should().Be(WorkflowErrorCodes.JsonProjectionFailed);
        error.GetProperty("category").GetString().Should().Be("too-large");
        error.GetProperty("message").GetString().Should().Contain($"the path '{path}' takes more than");
    }

    [Fact]
    public async Task The_source_keeps_its_Json_value_and_nothing_else_is_written()
    {
        var run = await RunCoreAsync(null, [], [("A", "Int", true, "$.a", null)]);

        run.Step("src").Outputs!.Keys.Should().BeEquivalentTo(["Doc"]);
    }

    private static async Task<Dictionary<string, IReadOnlyDictionary<string, object?>>> RunAsync(
        params (string Input, string Term, bool Required, string Path, string? From)[] wires)
    {
        var seen = new Dictionary<string, IReadOnlyDictionary<string, object?>>();
        await RunCoreAsync(null, seen, wires);
        return seen;
    }

    private static async Task<JsonElement> ErrorOfTheSinkAsync(
        params (string Input, string Term, bool Required, string Path, string? From)[] wires)
    {
        var run = await RunCoreAsync(NodeErrorPolicy.EmitError, [], wires);
        return run.Step("sink").Outputs!["_error"];
    }

    private static Task<MachineDriveResult> RunCoreAsync(
        NodeErrorPolicy? policy, Dictionary<string, IReadOnlyDictionary<string, object?>> seen,
        (string Input, string Term, bool Required, string Path, string? From)[] wires)
    {
        var mappings = wires.ToDictionary(w => w.Input, w => (object)new
        {
            type = "direct", sourceOutputName = w.From ?? "Doc", projection = new { path = w.Path },
        });
        var definition = new WorkflowDefinition
        {
            Nodes =
            [
                new() { Id = "in", BlockTypeId = WorkflowGraphHelpers.WorkflowInputBlockTypeId },
                new() { Id = "src", BlockTypeId = "src" },
                new() { Id = "sink", BlockTypeId = "sink", ErrorPolicy = policy is { } p ? new NodeErrorConfig(p) : null },
            ],
            Edges =
            [
                new() { Id = "e0", SourceNodeId = "in", TargetNodeId = "src", Mappings = JsonSerializer.SerializeToElement(new { }) },
                new() { Id = "e1", SourceNodeId = "src", TargetNodeId = "sink", Mappings = JsonSerializer.SerializeToElement(mappings) },
            ],
        };
        var blocks = new RegisteredWorkflowBlocks(
        [
            new TestFactory("src", seen, [], [new BlockPortDefinition("Doc", "Doc", PortValueType.Of("Json?"), false),
                new BlockPortDefinition("Missing", "Missing", PortValueType.Of("Json?"), false)]),
            new TestFactory("sink", seen, [.. wires.Select(w => new BlockPortDefinition(w.Input, w.Input, PortValueType.Of(w.Term), w.Required))], []),
        ]);
        var result = WorkflowCompiler.Compile(definition, new CatalogueBlockShapeSource(blocks), CanvasSignature.Empty);
        result.Diagnostics.Should().BeEmpty(string.Join("; ", result.Diagnostics.Select(d => d.RuleId + ": " + d.Message)));
        return MachineRuns.RunAsync(MachineRuns.Pinned(result.Program!), blocks);
    }

    private sealed class TestFactory(
        string id, Dictionary<string, IReadOnlyDictionary<string, object?>> seen, BlockPortDefinition[] inputs, BlockPortDefinition[] outputs)
        : IWorkflowBlockFactory
    {
        public string BlockTypeId => id;
        public string DisplayName => id;
        public string Description => "";
        public string Category => "test";
        public bool IsIdempotent => true;
        public IReadOnlyCollection<BlockPortDefinition> Inputs => inputs;
        public IReadOnlyCollection<BlockPortDefinition> Outputs => outputs;
        public IWorkflowBlockPlugin Create() => new Recording(id, seen);
    }

    private sealed class Recording(string id, Dictionary<string, IReadOnlyDictionary<string, object?>> seen) : IWorkflowBlockPlugin
    {
        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
        {
            seen[context.NodeId!] = inputs;
            return Task.FromResult<IReadOnlyDictionary<string, object?>>(id == "src"
                ? new Dictionary<string, object?> { ["Doc"] = JsonElement.Parse(Payload) }
                : new Dictionary<string, object?>());
        }
    }
}
