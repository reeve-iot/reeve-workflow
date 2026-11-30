using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;

namespace ReeveWorkflow.Blocks.Tests;

/// <summary>The looping blocks observe the run's cancellation between passes even when their body does not.</summary>
public sealed class LoopCancellationTests
{
    private static WorkflowBlockContext Context(ISubCanvasExecutor? executor = null, IWorkflowBlockExpressions? expressions = null) => new()
    {
        ExecutionId = Guid.NewGuid(),
        UserId = Guid.NewGuid(),
        Logger = Substitute.For<ILogger>(),
        Services = Substitute.For<IServiceProvider>(),
        SubCanvasExecutor = executor,
        Expressions = expressions ?? Substitute.For<IWorkflowBlockExpressions>(),
        Types = new Dictionary<string, ClosedPortType>
        {
            ["Collection"] = WorkflowTypeVocabulary.Builtin.ClosedTypeOf(PortTerm.Parse("Collection<Int>", PortTermGrammar.Document))!
        }
    };

    private static (ISubCanvasExecutor Executor, Func<int> Calls) BodyThatCancels(CancellationTokenSource cts, object? output)
    {
        var calls = 0;
        var executor = Substitute.For<ISubCanvasExecutor>();
        executor.ExecuteAsync("Body", Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                calls++;
                cts.Cancel();
                return Task.FromResult<IReadOnlyDictionary<string, object?>>(
                    new Dictionary<string, object?> { ["Continue"] = output, ["Result"] = output });
            });
        return (executor, () => calls);
    }

    [Fact]
    public async Task WhileLoop_stops_at_the_next_pass_once_the_run_is_cancelled()
    {
        using var cts = new CancellationTokenSource();
        var (executor, calls) = BodyThatCancels(cts, true);

        var act = () => new WhileLoopBlock().ExecuteAsync(
            new Dictionary<string, object?> { ["MaxIterations"] = 1_000_000L }, Context(executor), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        calls().Should().Be(1);
    }

    [Fact]
    public async Task ForLoop_stops_at_the_next_pass_once_the_run_is_cancelled()
    {
        using var cts = new CancellationTokenSource();
        var (executor, calls) = BodyThatCancels(cts, true);

        var act = () => new ForLoopBlock().ExecuteAsync(
            new Dictionary<string, object?> { ["To"] = 1_000_000d }, Context(executor), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        calls().Should().Be(1);
    }

    [Fact]
    public async Task IterateOver_stops_at_the_next_item_once_the_run_is_cancelled()
    {
        using var cts = new CancellationTokenSource();
        var (executor, calls) = BodyThatCancels(cts, 1L);

        var act = () => new IterateOverBlock().ExecuteAsync(
            new Dictionary<string, object?> { ["Collection"] = Enumerable.Range(0, 1_000).Select(i => (long)i).ToList() },
            Context(executor), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        calls().Should().Be(1);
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
            Context(expressions: expressions), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        evaluated.Should().Be(1);
    }
}
