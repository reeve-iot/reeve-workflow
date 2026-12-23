using System.Text.Json;
using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Tests.TestSupport;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;
using Xunit;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;

namespace ReeveWorkflow.Core.Tests.Execution;

public sealed class WorkflowRunResultTests
{
    [Fact]
    public async Task The_recorded_result_of_a_run_masks_secrets_at_any_depth_and_the_run_keeps_them()
    {
        const string nested = """{"deep":[{"layer":{"token":"hidden","label":"visible"}}]}""";

        var result = await RunAsync(nested);

        var outputs = result.Outcome.Should().BeOfType<MachineOutcome.Completed>().Subject.Outputs;
        outputs["name"].GetRawText().Should().Contain("hidden");
        var options = new MachineHistoryOptions(Guid.NewGuid(), null, WorkflowStartKind.Manual, WorkflowTraceMode.Full, true);
        var recorded = MachineHistoryProjection.Project(result.Events, MachineHistoryCursor.Initial, options).Batch.Ending!.OutputsJson!;
        var layer = JsonElement.Parse(recorded).GetProperty("name").GetProperty("deep")[0].GetProperty("layer");
        (layer.GetProperty("token").GetString(), layer.GetProperty("label").GetString()).Should().Be(("***", "visible"));
    }

    private static Task<MachineDriveResult> RunAsync(string document)
    {
        var blocks = new UncheckedWorkflowBlocks([new Produce(document)]);
        var graph = Graph(
            [StartNode(), Node("src", "test.produce"), Node("out", WorkflowGraphHelpers.WorkflowOutputBlockTypeId)],
            [Edge("e0", "start", "src"), ProjectionEdge("e1", "src", "out", "doc", "name", "$")]);
        var compiled = MachineCompiledWorkflow.Compile(
            graph, new CatalogueBlockShapeSource(blocks), Signature(outputs: [("name", PortValueType.Json, false)]));
        return MachineRuns.RunAsync(compiled, blocks);
    }

    private sealed class Produce(string document) : IWorkflowBlockFactory, IWorkflowBlockPlugin
    {
        public string BlockTypeId => "test.produce";
        public string DisplayName => BlockTypeId;
        public string Description => "";
        public string Category => "test";
        public bool IsIdempotent => true;
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [new("doc", "doc", PortValueType.Json, true)];
        public IWorkflowBlockPlugin Create() => this;

        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?> { ["doc"] = JsonElement.Parse(document) });
    }
}
