using ReeveWorkflow.Machine;
using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Tests.TestSupport;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace ReeveWorkflow.Machine.Tests.Helpers;

public sealed class NodeOutputLimitTests
{
    private const string Big = "test.big";
    private const string After = "test.after-big";

    [Fact]
    public async Task A_node_whose_outputs_pass_the_limit_fails_with_block_output_too_large_and_nothing_after_it_runs()
    {
        var ran = new List<string>();

        var result = await Run(textLength: 2_000, limit: 1_000, ran);

        result.Failure().Code.Should().Be(WorkflowErrorCodes.BlockOutputTooLarge);
        ran.Should().Equal(["big"], "the node after the oversized one never sees its value");
    }

    [Fact]
    public async Task A_node_under_the_limit_runs_as_before()
    {
        var ran = new List<string>();

        await Run(textLength: 500, limit: 1_000, ran);

        ran.Should().Equal(["big", "after"]);
    }

    [Fact]
    public void The_measure_counts_nested_collections_and_stops_at_the_limit()
    {
        var nested = new Dictionary<string, object?>
        {
            ["items"] = Enumerable.Range(0, 1_000).Select(i => new string('y', 100)).ToList()
        };

        FluentActions.Invoking(() => WorkflowOutputSize.EnsureWithin("n", nested, 50_000))
            .Should().Throw<WorkflowNodeOutputTooLargeException>().Which.Code.Should().Be(WorkflowErrorCodes.BlockOutputTooLarge);
        FluentActions.Invoking(() => WorkflowOutputSize.EnsureWithin("n", nested, 200_000)).Should().NotThrow();
        WorkflowOutputSize.Approximate(
                System.Text.Json.Nodes.JsonNode.Parse($"{{\"a\":[\"{new string('z', 10_000)}\"]}}"), 1_000_000)
            .Should().BeGreaterThan(10_000, "a JSON node is walked and its strings counted");
        WorkflowOutputSize.Approximate(new { Text = new string('z', 10_000) }, 1_000_000)
            .Should().BeLessThan(100, "a host type of no known shape is not serialised to be measured");
    }

    [Fact]
    public void A_non_positive_limit_is_refused()
    {
        FluentActions.Invoking(() => new WorkflowGraphExecutorOptions { MaxNodeOutputBytes = 0 })
            .Should().Throw<ArgumentOutOfRangeException>();
    }

    private static Task<MachineDriveResult> Run(int textLength, long limit, List<string> ran)
    {
        var registry = new Registry(ran, textLength);
        var definition = new WorkflowDefinition
        {
            Nodes =
            [
                new() { Id = "start", BlockTypeId = WorkflowGraphHelpers.WorkflowInputBlockTypeId },
                new() { Id = "big", BlockTypeId = Big },
                new() { Id = "after", BlockTypeId = After }
            ],
            Edges =
            [
                new WorkflowConnectionDefinition { Id = "e1", SourceNodeId = "start", TargetNodeId = "big" },
                new WorkflowConnectionDefinition { Id = "e2", SourceNodeId = "big", TargetNodeId = "after" }
            ]
        };

        return GraphRuns.RunAsync(
            GraphRuns.Unchecked(definition, registry), registry,
            time => new WorkflowGraphExecutorOptions { TimeProvider = time, MaxNodeOutputBytes = limit });
    }

    private sealed class Registry(List<string> ran, int textLength) : IWorkflowBlocks
    {
        public IWorkflowBlockFactory? Find(string blockTypeId) => blockTypeId switch
        {
            Big => new Writes(Big, () =>
            {
                ran.Add("big");
                return new Dictionary<string, object?> { ["Text"] = new string('x', textLength) };
            }, [new("Text", "Text", PortValueType.String, false)]),
            After => new Writes(After, () =>
            {
                ran.Add("after");
                return new Dictionary<string, object?>();
            }, []),
            _ => null
        };

        public bool ContainsPrivilegedBlock(string? definitionJson) => false;
        public IReadOnlyCollection<IWorkflowBlockFactory> GetAll() => [];
    }

    private sealed class Writes(
        string id, Func<IReadOnlyDictionary<string, object?>> write, IReadOnlyCollection<BlockPortDefinition> outputs)
        : IWorkflowBlockFactory, IWorkflowBlockPlugin
    {
        public string BlockTypeId => id;
        public string DisplayName => id;
        public string Description => string.Empty;
        public string Category => "test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => outputs;
        public bool IsIdempotent => true;
        public IWorkflowBlockPlugin Create() => this;

        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
            Task.FromResult(write());
    }
}
