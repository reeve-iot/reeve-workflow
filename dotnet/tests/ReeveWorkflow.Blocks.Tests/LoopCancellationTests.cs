using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;

namespace ReeveWorkflow.Blocks.Tests;

/// <summary>The looping blocks observe the run's cancellation between passes even when their body does not.</summary>
public sealed class LoopCancellationTests
{
    private static WorkflowBlockContext Context(IWorkflowBlockExpressions? expressions = null) => new()
    {
        ExecutionId = Guid.NewGuid(),
        UserId = Guid.NewGuid(),
        Logger = Substitute.For<ILogger>(),
        Services = Substitute.For<IServiceProvider>(),
        Expressions = expressions ?? Substitute.For<IWorkflowBlockExpressions>(),
        Types = new Dictionary<string, ClosedPortType>
        {
            ["Collection"] = WorkflowTypeVocabulary.Builtin.ClosedTypeOf(PortTerm.Parse("Collection<Int>", PortTermGrammar.Document))!
        }
    };

    [Theory]
    [InlineData("WhileLoop")]
    [InlineData("ForLoop")]
    [InlineData("IterateOver")]
    public async Task A_loop_stops_at_the_next_pass_once_the_run_is_cancelled(string loop)
    {
        using var cancel = new CancellationTokenSource();
        var body = new CancellingFactory(cancel);
        var node = new WorkflowNodeDefinition
        {
            Id = "loop", BlockTypeId = loop,
            Config = loop switch
            {
                "WhileLoop" => new() { ["MaxIterations"] = JsonSerializer.SerializeToElement(1000) },
                "ForLoop" => new() { ["To"] = JsonSerializer.SerializeToElement(1000) },
                _ => new() { ["Collection"] = JsonSerializer.SerializeToElement(Enumerable.Range(0, 1000).ToArray()) },
            },
            SubCanvases = new()
            {
                ["Body"] = new WorkflowDefinition
                {
                    Nodes =
                    [
                        new() { Id = "bin", BlockTypeId = WorkflowGraphHelpers.WorkflowInputBlockTypeId },
                        new() { Id = "c", BlockTypeId = body.BlockTypeId },
                        new() { Id = "bout", BlockTypeId = WorkflowGraphHelpers.WorkflowOutputBlockTypeId },
                    ],
                    Edges =
                    [
                        new() { Id = "e0", SourceNodeId = "bin", TargetNodeId = "c", Mappings = JsonSerializer.SerializeToElement(new { }) },
                        new()
                        {
                            Id = "e1", SourceNodeId = "c", TargetNodeId = "bout",
                            Mappings = JsonSerializer.SerializeToElement(loop == "WhileLoop"
                                ? new Dictionary<string, object> { ["Continue"] = new { type = "direct", sourceOutputName = "Continue" } }
                                : []),
                        },
                    ],
                },
            },
        };
        var definition = new WorkflowDefinition
        {
            Nodes = [new() { Id = "start", BlockTypeId = WorkflowGraphHelpers.WorkflowInputBlockTypeId }, node],
            Edges = [new() { Id = "e", SourceNodeId = "start", TargetNodeId = "loop", Mappings = JsonSerializer.SerializeToElement(new { }) }],
        };

        var run = await MachineGraph.RunAsync(definition, CompiledGraph.Blocks(body), cancellation: cancel.Token);

        run.Outcome.Should().BeOfType<MachineOutcome.Cancelled>();
        body.Calls.Should().Be(1);
    }

    [Fact]
    public async Task Filter_stops_at_the_next_item_once_the_run_is_cancelled()
    {
        using var cts = new CancellationTokenSource();
        var evaluated = 0;
        var expressions = Substitute.For<IWorkflowBlockExpressions>();
        expressions.Evaluate("Predicate", Arg.Any<IReadOnlyDictionary<string, object?>>()).Returns(_ =>
        {
            evaluated++;
            cts.Cancel();
            return true;
        });

        var act = () => new FilterBlock().ExecuteAsync(
            new Dictionary<string, object?> { ["Collection"] = Enumerable.Range(0, 1_000).Select(i => (long)i).ToList() },
            Context(expressions), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        evaluated.Should().Be(1);
    }

    private sealed class CancellingFactory(CancellationTokenSource cancel) : IWorkflowBlockFactory, IWorkflowBlockPlugin
    {
        public int Calls { get; private set; }
        public string BlockTypeId => "test.cancels";
        public string DisplayName => BlockTypeId;
        public string Description => "";
        public string Category => "test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [new("Continue", "Continue", PortValueType.Boolean, false)];
        public IWorkflowBlockPlugin Create() => this;

        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
        {
            Calls++;
            cancel.Cancel();
            return Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?> { ["Continue"] = true });
        }
    }
}
