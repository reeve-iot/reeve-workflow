using System.Text.Json;
using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Tests.TestSupport;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace ReeveWorkflow.Core.Tests.Execution;

public sealed class ErrorPolicyRunTests
{
    [Fact]
    public async Task The_error_output_of_a_failure_that_has_a_category_carries_it()
    {
        var blocks = new FailingBlocks(_ => new InvalidOperationException("not reached"));

        var result = await RunAsync(blocks, new NodeErrorConfig(NodeErrorPolicy.EmitError), divisor: "expr:1 / 0");

        result.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        var error = result.Step("a").Outputs!["_error"];
        error.GetProperty("code").GetString().Should().Be(WorkflowErrorCodes.ExpressionRuntimeError);
        error.GetProperty("category").GetString().Should().Be("division-by-zero");
    }

    [Theory]
    [InlineData(NodeErrorPolicy.ContinueWithDefault)]
    [InlineData(NodeErrorPolicy.EmitError)]
    [InlineData(NodeErrorPolicy.Skip)]
    public async Task A_failure_that_describes_the_definition_passes_every_error_policy(NodeErrorPolicy policy)
    {
        var blocks = new FailingBlocks(_ => new InvalidWorkflowDefinitionException("from the block"));

        var result = await RunAsync(blocks, new NodeErrorConfig(policy));

        result.Failure().Message.Should().Contain("from the block");
    }

    [Fact]
    public async Task Cancelling_the_run_inside_a_block_is_not_caught_by_the_nodes_error_policy()
    {
        using var cancelled = new CancellationTokenSource();
        var blocks = new FailingBlocks(_ =>
        {
            cancelled.Cancel();
            return new OperationCanceledException(cancelled.Token);
        });

        var run = () => RunAsync(blocks, new NodeErrorConfig(NodeErrorPolicy.EmitError), cancellationToken: cancelled.Token);

        (await run()).Outcome.Should().BeOfType<MachineOutcome.Cancelled>();
    }

    private static Task<MachineDriveResult> RunAsync(
        FailingBlocks blocks, NodeErrorConfig policy, string? divisor = null, CancellationToken cancellationToken = default)
    {
        var config = divisor is null ? [] : new Dictionary<string, JsonElement> { ["N"] = JsonSerializer.SerializeToElement(divisor) };
        var graph = new WorkflowDefinition
        {
            Nodes =
            [
                new WorkflowNodeDefinition { Id = "start", BlockTypeId = WorkflowGraphHelpers.WorkflowInputBlockTypeId },
                new WorkflowNodeDefinition { Id = "a", BlockTypeId = FailingBlocks.TypeId, ErrorPolicy = policy, Config = config }
            ],
            Edges = [new WorkflowConnectionDefinition { Id = "e", SourceNodeId = "start", TargetNodeId = "a", Mappings = JsonElement.Parse("{}") }]
        };
        var compiled = WorkflowCompiler.Compile(graph, new CatalogueBlockShapeSource(blocks), CanvasSignature.Empty);
        compiled.Diagnostics.Should().BeEmpty(string.Join("; ", compiled.Diagnostics.Select(d => d.RuleId + ": " + d.Message)));
        return GraphRuns.RunAsync(MachineRuns.Pinned(compiled.Program!), blocks, cancellationToken: cancellationToken);
    }

    private sealed class FailingBlocks(Func<WorkflowBlockContext, Exception> failure)
        : IWorkflowBlocks, IWorkflowBlockFactory, IWorkflowBlockPlugin
    {
        public const string TypeId = "test.fail";

        public string BlockTypeId => TypeId;
        public string DisplayName => TypeId;
        public string Description => string.Empty;
        public string Category => "test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [new("N", "N", PortValueType.Number, false)];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [new("Value", "Value", PortValueType.String, false)];
        public IWorkflowBlockPlugin Create() => this;
        public IWorkflowBlockFactory? Find(string blockTypeId) => blockTypeId == TypeId ? this : null;
        public bool ContainsPrivilegedBlock(string? definitionJson) => false;
        public IReadOnlyCollection<IWorkflowBlockFactory> GetAll() => [this];

        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
            throw failure(context);
    }
}
