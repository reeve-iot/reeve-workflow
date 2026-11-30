using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Hosting.Defaults;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Tests.TestSupport;
using Xunit;

namespace ReeveWorkflow.Core.Tests.Execution;

/// <summary>The hard cap on one node's outputs fails the node instead of keeping the value.</summary>
public sealed class NodeOutputLimitTests
{
    private const string Big = "test.big";
    private const string After = "test.after-big";

    [Fact]
    public async Task A_node_whose_outputs_pass_the_limit_fails_with_block_output_too_large_and_nothing_after_it_runs()
    {
        var ran = new List<string>();

        var act = () => Run(textLength: 2_000, limit: 1_000, ran);

        var failure = (await act.Should().ThrowAsync<WorkflowNodeExecutionException>()).Which;
        failure.ToString().Should().Contain(WorkflowErrorCodes.BlockOutputTooLarge);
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

    private static Task Run(int textLength, long limit, List<string> ran)
    {
        var registry = new Registry(ran, textLength);
        var executor = new WorkflowGraphExecutor(
            registry, NullLoggerFactory.Instance, NullWorkflowMetrics.Instance,
            NullWorkflowNodeObserver.Instance, NullHelperResolver.Instance,
            new WorkflowGraphExecutorOptions { MaxNodeOutputBytes = limit });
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

        return executor.ExecuteGraphAsync(
            [], Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), EmptyServices.Instance,
            [], [], WorkflowTraceMode.Errors, debugMode: false, iterationIndex: null, callStackJson: null,
            depth: 0, visitedNodeIds: [], isInsideTryCatch: false, inputParametersForRun: null,
            triggerIdForRun: null, triggerEnvelopeForRun: null, cancellationToken: CancellationToken.None,
            stateExecutionId: null, compiled: TestPrograms.Walk(definition, registry));
    }

    private sealed class Registry(List<string> ran, int textLength) : IWorkflowBlocks
    {
        public IWorkflowBlockFactory? Find(string blockTypeId) => blockTypeId switch
        {
            Big => new LambdaFactory(Big, _ =>
            {
                ran.Add("big");
                return new Dictionary<string, object?> { ["Text"] = new string('x', textLength) };
            }, outputs: [LambdaFactory.Port("Text", PortValueType.String)]),
            After => new LambdaFactory(After, _ =>
            {
                ran.Add("after");
                return new Dictionary<string, object?>();
            }),
            _ => null
        };

        public bool ContainsPrivilegedBlock(string? definitionJson) => false;
        public IReadOnlyCollection<IWorkflowBlockFactory> GetAll() => [];
    }

    private sealed class EmptyServices : IServiceProvider
    {
        public static readonly EmptyServices Instance = new();
        public object? GetService(Type serviceType) => null;
    }
}
