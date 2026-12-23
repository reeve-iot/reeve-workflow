using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Tests.TestSupport;
using Xunit;

namespace ReeveWorkflow.Core.Tests.Execution;

public sealed class ExpressionClockTests
{
    private static readonly DateTimeOffset HostInstant = new(2026, 5, 14, 7, 30, 15, TimeSpan.Zero);

    private static readonly TimeZoneInfo PlusFiveThirty =
        TimeZoneInfo.CreateCustomTimeZone("Walk+05:30", TimeSpan.FromMinutes(330), "Walk+05:30", "Walk+05:30");

    [Fact]
    public async Task A_runs_now_is_the_instant_of_the_drivers_clock()
    {
        var seen = await ReadingsAsync("expr:${now.epoch}", null);

        seen.Should().Equal(HostInstant.ToUnixTimeSeconds());
    }

    [Fact]
    public async Task A_runs_local_time_is_the_clock_in_the_home_zone()
    {
        var seen = await ReadingsAsync("expr:${now.localhour}", PlusFiveThirty);

        seen.Should().Equal(13L);
    }

    [Fact]
    public async Task Each_node_reads_the_clock_as_it_stands_when_the_run_reaches_it()
    {
        var seen = await ReadingsAsync("expr:${now.epoch}", null, nodes: 2, advanceAfterEach: TimeSpan.FromHours(1));

        seen.Should().Equal(HostInstant.ToUnixTimeSeconds(), HostInstant.AddHours(1).ToUnixTimeSeconds());
    }

    [Fact]
    public async Task A_resumed_waits_outputs_read_now_from_the_clock_as_it_stands_at_the_wake()
    {
        var clock = new FakeTimeProvider(HostInstant);
        var blocks = new ReadingBlocks(clock, null);
        var definition = new WorkflowDefinition
        {
            Nodes =
            [
                new WorkflowNodeDefinition
                {
                    Id = "w", BlockTypeId = ReadingBlocks.ResumingTypeId,
                    Config = new Dictionary<string, JsonElement> { ["When"] = JsonSerializer.SerializeToElement("expr:${now.epoch}") }
                }
            ],
            Edges = []
        };

        var result = await GraphRuns.RunAsync(GraphRuns.Unchecked(definition, blocks), blocks, clock: clock);

        result.Step("w").Outputs!["At"].GetInt64().Should().Be(HostInstant.AddHours(1).ToUnixTimeSeconds());
    }

    private static async Task<IReadOnlyList<object?>> ReadingsAsync(
        string expression, TimeZoneInfo? zone, int nodes = 1, TimeSpan advanceAfterEach = default)
    {
        var clock = new FakeTimeProvider(HostInstant);
        var blocks = new ReadingBlocks(clock, advanceAfterEach);
        var definition = new WorkflowDefinition
        {
            Nodes = [.. Enumerable.Range(1, nodes).Select(i => new WorkflowNodeDefinition
            {
                Id = $"n{i}",
                BlockTypeId = ReadingBlocks.TypeId,
                Config = new Dictionary<string, JsonElement> { ["reading"] = JsonSerializer.SerializeToElement(expression) }
            })],
            Edges = [.. Enumerable.Range(1, nodes - 1).Select(i => new WorkflowConnectionDefinition
            {
                Id = $"e{i}", SourceNodeId = $"n{i}", TargetNodeId = $"n{i + 1}"
            })]
        };

        await GraphRuns.RunAsync(
            GraphRuns.Unchecked(definition, blocks), blocks,
            time => new WorkflowGraphExecutorOptions { TimeProvider = time, TimeZone = zone ?? TimeZoneInfo.Utc }, clock: clock);

        return blocks.Seen;
    }

    private sealed class ReadingBlocks(FakeTimeProvider clock, TimeSpan? advance) : IWorkflowBlocks
    {
        public const string TypeId = "test.reading";
        public const string ResumingTypeId = "test.resuming";

        public List<object?> Seen { get; } = [];

        public IWorkflowBlockFactory? Find(string blockTypeId) => blockTypeId switch
        {
            TypeId => new ReadingBlock(this),
            ResumingTypeId => new ResumingBlock(clock),
            _ => null
        };

        public bool ContainsPrivilegedBlock(string? definitionJson) => false;

        public IReadOnlyCollection<IWorkflowBlockFactory> GetAll() => [new ReadingBlock(this), new ResumingBlock(clock)];

        public void Record(object? reading)
        {
            Seen.Add(reading);
            if (advance is { } step)
                clock.Advance(step);
        }
    }

    private sealed class ReadingBlock(ReadingBlocks blocks) : IWorkflowBlockFactory, IWorkflowBlockPlugin
    {
        public string BlockTypeId => ReadingBlocks.TypeId;
        public string DisplayName => "Reading";
        public string Description => "";
        public string Category => "test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
        public IWorkflowBlockPlugin Create() => this;

        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
        {
            blocks.Record(inputs.GetValueOrDefault("reading"));
            return Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());
        }
    }

    private sealed class ResumingBlock(FakeTimeProvider clock)
        : IWorkflowBlockFactory, IWorkflowBlockPlugin, IWorkflowLeafWaits, IWorkflowResumedOutputs
    {
        public string BlockTypeId => ReadingBlocks.ResumingTypeId;
        public string DisplayName => "Resuming";
        public string Description => "";
        public string Category => "test";
        public bool IsIdempotent => true;
        public bool CanSuspend => true;
        public IReadOnlyCollection<BlockPortDefinition> Inputs =>
            [new("When", "When", PortValueType.OfDeclaration("Expression<Int>"), true)];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [new("At", "At", PortValueType.Int, false)];
        public IWorkflowBlockPlugin Create() => this;

        public Task<WorkflowLeafAnswer> ExecuteOrWaitAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
            Task.FromResult(WorkflowLeafAnswer.Wait(new WorkflowWaitUntil(clock.GetUtcNow().AddHours(1), 3_600_000)));

        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
            throw new WorkflowBlockNotExecutableException(BlockTypeId);

        public IReadOnlyDictionary<string, object?> ResumedOutputs(JsonElement outcome, WorkflowBlockContext context) =>
            new Dictionary<string, object?> { ["At"] = context.Expressions.Evaluate("When", new Dictionary<string, object?>()) };
    }
}
