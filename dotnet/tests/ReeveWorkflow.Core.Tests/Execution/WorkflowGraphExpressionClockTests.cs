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

public sealed class WorkflowGraphExpressionClockTests
{
    private static readonly DateTimeOffset HostInstant = new(2026, 5, 14, 7, 30, 15, TimeSpan.Zero);

    private static readonly TimeZoneInfo PlusFiveThirty =
        TimeZoneInfo.CreateCustomTimeZone("Walk+05:30", TimeSpan.FromMinutes(330), "Walk+05:30", "Walk+05:30");

    [Fact]
    public async Task A_walks_now_is_the_instant_of_the_executors_clock()
    {
        var clock = new FakeTimeProvider(HostInstant);

        var seen = await ReadingsAsync(new WorkflowGraphExecutorOptions { TimeProvider = clock }, "expr:${now.epoch}");

        seen.Should().Equal(HostInstant.ToUnixTimeSeconds());
    }

    [Fact]
    public async Task A_walks_local_time_is_the_executors_clock_in_the_home_zone()
    {
        var clock = new FakeTimeProvider(HostInstant);

        var seen = await ReadingsAsync(
            new WorkflowGraphExecutorOptions { TimeProvider = clock, TimeZone = PlusFiveThirty }, "expr:${now.localhour}");

        seen.Should().Equal(13L);
    }

    [Fact]
    public async Task Each_node_reads_the_clock_as_it_stands_when_the_walk_reaches_it()
    {
        var clock = new FakeTimeProvider(HostInstant);
        var options = new WorkflowGraphExecutorOptions { TimeProvider = clock };

        var seen = await ReadingsAsync(options, "expr:${now.epoch}", nodes: 2, afterEachNode: () => clock.Advance(TimeSpan.FromHours(1)));

        seen.Should().Equal(HostInstant.ToUnixTimeSeconds(), HostInstant.AddHours(1).ToUnixTimeSeconds());
    }

    private static async Task<IReadOnlyList<object?>> ReadingsAsync(
        WorkflowGraphExecutorOptions options, string expression, int nodes = 1, Action? afterEachNode = null)
    {
        var registry = new ReadingRegistry(afterEachNode);
        var executor = new WorkflowGraphExecutor(
            registry, NullLoggerFactory.Instance, NullWorkflowMetrics.Instance,
            NullWorkflowNodeObserver.Instance, NullHelperResolver.Instance, options);

        await executor.ExecuteCompiledAsync(TestPrograms.Walk(Chain(nodes, expression), registry),
            [], Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            new EmptyServices(), [], [], WorkflowTraceMode.None, false, null, null,
            depth: 1, visitedNodeIds: [], isInsideTryCatch: false,
            inputParametersForRun: null, triggerIdForRun: null, triggerEnvelopeForRun: null,
            cancellationToken: CancellationToken.None);

        return registry.Seen;
    }

    private static WorkflowDefinition Chain(int nodes, string expression) => new()
    {
        Nodes = [.. Enumerable.Range(1, nodes).Select(i => new WorkflowNodeDefinition
        {
            Id = $"n{i}",
            BlockTypeId = ReadingRegistry.BlockTypeId,
            Config = new Dictionary<string, JsonElement>
            {
                ["reading"] = JsonSerializer.SerializeToElement(expression)
            }
        })],
        Edges = [.. Enumerable.Range(1, nodes - 1).Select(i => new WorkflowConnectionDefinition
        {
            Id = $"e{i}", SourceNodeId = $"n{i}", TargetNodeId = $"n{i + 1}"
        })]
    };

    private sealed class ReadingRegistry(Action? afterEachNode) : IWorkflowBlocks
    {
        public const string BlockTypeId = "test.reading";

        public List<object?> Seen { get; } = [];

        public IWorkflowBlockFactory? Find(string blockTypeId) =>
            blockTypeId == BlockTypeId ? new ReadingFactory(this) : null;

        public bool ContainsPrivilegedBlock(string? definitionJson) => false;

        public IReadOnlyCollection<IWorkflowBlockFactory> GetAll() => [new ReadingFactory(this)];

        public void Record(object? reading)
        {
            Seen.Add(reading);
            afterEachNode?.Invoke();
        }
    }

    private sealed class ReadingFactory(ReadingRegistry registry) : IWorkflowBlockFactory
    {
        public string BlockTypeId => ReadingRegistry.BlockTypeId;
        public string DisplayName => "Reading";
        public string Description => "Records what the walk resolved for one expression.";
        public string Category => "test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
        public IWorkflowBlockPlugin Create() => new ReadingBlock(registry);
    }

    private sealed class ReadingBlock(ReadingRegistry registry) : IWorkflowBlockPlugin
    {
        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
        {
            registry.Record(inputs.TryGetValue("reading", out var reading) ? reading : "<absent>");
            return Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());
        }
    }

    private sealed class EmptyServices : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }
}
