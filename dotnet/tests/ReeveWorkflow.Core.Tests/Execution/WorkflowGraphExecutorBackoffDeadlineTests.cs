using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Hosting.Defaults;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Tests.TestSupport;
using Xunit;

namespace ReeveWorkflow.Core.Tests.Execution;

public sealed class WorkflowGraphExecutorBackoffDeadlineTests
{
    private const string Flaky = "test.flaky";
    private const int DeadlineSeconds = 10;

    [Fact]
    public async Task A_run_deadline_that_comes_during_a_retry_backoff_ends_the_run_at_the_deadline_as_timed_out()
    {
        var clock = new BackoffWatchingClock();
        var block = new FlakyBlock();
        var start = clock.GetUtcNow();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(DeadlineSeconds), clock);

        var run = Start(clock, block, deadline.Token);
        await clock.BackoffStarted;
        clock.Advance(TimeSpan.FromSeconds(DeadlineSeconds));
        var awaited = () => run;
        var thrown = await awaited.Should().ThrowAsync<Exception>();

        block.Calls.Should().Be(1, "the backoff was cut by the deadline, so the block never ran again");
        clock.GetUtcNow().Should().Be(start.AddSeconds(DeadlineSeconds));
        WorkflowRunEnding.Decide(new WorkflowRunExit
        {
            WorkflowId = Guid.NewGuid(),
            Thrown = thrown.Which,
            TimeoutFired = deadline.IsCancellationRequested,
            TimeoutSeconds = DeadlineSeconds,
        }).Outcome.Should().Be(WorkflowAttemptOutcome.TimedOut);
    }

    private static Task Start(FakeTimeProvider clock, FlakyBlock block, CancellationToken cancellationToken)
    {
        var options = new WorkflowGraphExecutorOptions { TimeProvider = clock }.WithRetryRandomizer(() => 0.5);
        var executor = new WorkflowGraphExecutor(
            new Registry(block), NullLoggerFactory.Instance, NullWorkflowMetrics.Instance, NullWorkflowNodeObserver.Instance, NullHelperResolver.Instance, options);

        return executor.ExecuteGraphAsync(
            [], Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), EmptyServices.Instance,
            [], [], WorkflowTraceMode.Full, debugMode: false, iterationIndex: null, callStackJson: null,
            depth: 0, visitedNodeIds: [], isInsideTryCatch: false, inputParametersForRun: null,
            triggerIdForRun: null, triggerEnvelopeForRun: null, cancellationToken: cancellationToken,
            stateExecutionId: null, compiled: TestPrograms.Walk(OneFlakyNode(), new Registry(block)));
    }

    private static WorkflowDefinition OneFlakyNode() => new()
    {
        Nodes =
        [
            new WorkflowNodeDefinition { Id = "start", BlockTypeId = WorkflowGraphHelpers.WorkflowInputBlockTypeId },
            new WorkflowNodeDefinition
            {
                Id = "a", BlockTypeId = Flaky,
                Config = new Dictionary<string, JsonElement>
                {
                    ["retryCount"] = JsonSerializer.SerializeToElement(1),
                    ["retryBackoffSeconds"] = JsonSerializer.SerializeToElement(3600),
                }
            }
        ],
        Edges = [new WorkflowConnectionDefinition { Id = "e1", SourceNodeId = "start", TargetNodeId = "a" }]
    };

    private sealed class BackoffWatchingClock : FakeTimeProvider
    {
        private readonly TaskCompletionSource backoffStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task BackoffStarted => backoffStarted.Task;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime > TimeSpan.FromMinutes(10))
                backoffStarted.TrySetResult();
            return timer;
        }
    }

    private sealed class Registry(FlakyBlock block) : IWorkflowBlocks
    {
        public IWorkflowBlockFactory? Find(string blockTypeId) => blockTypeId == Flaky ? new Factory(block) : null;
        public bool ContainsPrivilegedBlock(string? definitionJson) => false;
        public IReadOnlyCollection<IWorkflowBlockFactory> GetAll() => [];
    }

    private sealed class Factory(FlakyBlock block) : IWorkflowBlockFactory
    {
        public string BlockTypeId => Flaky;
        public string DisplayName => Flaky;
        public string Description => string.Empty;
        public string Category => "test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
        public bool IsIdempotent => true;
        public IWorkflowBlockPlugin Create() => block;
    }

    private sealed class FlakyBlock : IWorkflowBlockPlugin
    {
        private int calls;

        public int Calls => calls;

        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            throw new HttpRequestException("net");
        }
    }

    private sealed class EmptyServices : IServiceProvider
    {
        public static readonly EmptyServices Instance = new();
        public object? GetService(Type serviceType) => null;
    }
}
