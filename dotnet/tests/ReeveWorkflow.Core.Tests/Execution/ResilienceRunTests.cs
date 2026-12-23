using System.Text.Json;
using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Tests.TestSupport;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace ReeveWorkflow.Core.Tests.Execution;

public sealed class ResilienceRunTests
{
    [Theory]
    [InlineData(null, null, true, 1)]
    [InlineData(null, null, false, 4)]
    [InlineData(true, null, true, 4)]
    [InlineData(null, 5, true, 1)]
    [InlineData(true, 5, true, 6)]
    [InlineData(false, 5, true, 1)]
    [InlineData(true, -5, true, 1)]
    public async Task A_block_that_cannot_be_repeated_is_attempted_again_after_a_timeout_only_when_the_node_or_the_host_says_so(
        bool? retryEnabled, int? retryCount, bool retryOnlyIdempotentBlocks, int attempts)
    {
        var blocks = new Blocks(hangs: true);
        var config = Config(("timeoutSeconds", 1), ("retryBackoffSeconds", 0));
        if (retryEnabled is { } enabled)
            config["retryEnabled"] = JsonSerializer.SerializeToElement(enabled);
        if (retryCount is { } count)
            config["retryCount"] = JsonSerializer.SerializeToElement(count);

        var result = await RunAsync(blocks, retryOnlyIdempotentBlocks, ("n", config));

        result.Failure().ExceptionType.Should().Be("TimeoutRejectedException");
        blocks.Calls.Should().Be(attempts);
    }

    [Fact]
    public async Task Each_node_that_stores_a_count_nobody_uses_is_told_so_in_the_run_log()
    {
        var config = Config(("retryCount", 5));

        var result = await RunAsync(new Blocks(), true, ("first", config), ("second", config));

        var warnings = result.Events.OfType<NodeLogged>().Where(entry => entry.Level == LogEntryLevel.Warning).ToList();
        warnings.Select(entry => entry.Node.ToString()).Should().Equal("first", "second");
        warnings.Should().OnlyContain(entry => entry.Message.Contains("Retry count 5") && entry.Message.Contains("retryEnabled"));
    }

    [Fact]
    public async Task A_node_whose_author_turned_retries_off_is_not_warned_about_its_stored_count()
    {
        var result = await RunAsync(new Blocks(), true, ("n", Config(("retryEnabled", false), ("retryCount", 5))));

        result.Events.OfType<NodeLogged>().Should().NotContain(entry => entry.Level == LogEntryLevel.Warning);
    }

    [Theory]
    [InlineData("""{"retryEnabled":null,"timeoutSeconds":null,"retryCount":null,"retryBackoffSeconds":null}""")]
    [InlineData("""{"retryEnabled":false,"retryBackoffSeconds":90000}""")]
    [InlineData("""{"retryEnabled":false,"timeoutSeconds":86400}""")]
    [InlineData("""{"retryEnabled":false,"timeoutSeconds":1}""")]
    public async Task A_node_runs_once_on_settings_that_ask_for_nothing_the_engine_cannot_apply(string config)
    {
        var blocks = new Blocks();

        var result = await RunAsync(blocks, true, ("n", JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(config)!));

        result.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        blocks.Calls.Should().Be(1);
    }

    [Fact]
    public async Task A_timeout_longer_than_a_day_is_refused_by_name_before_the_block_runs()
    {
        var blocks = new Blocks();

        var run = () => RunAsync(blocks, true, ("n", Config(("timeoutSeconds", 604800), ("retryEnabled", false))));

        var thrown = await run.Should().ThrowAsync<MachineStepException>();
        thrown.Which.Code.Should().Be(MachineRules.ResilienceNotApplicable);
        thrown.Which.Message.Should().Contain("timeoutSeconds").And.Contain("86400");
        blocks.Calls.Should().Be(0);
    }

    private static Dictionary<string, JsonElement> Config(params (string Name, object Value)[] settings) =>
        settings.ToDictionary(setting => setting.Name, setting => JsonSerializer.SerializeToElement(setting.Value));

    private static Task<MachineDriveResult> RunAsync(
        Blocks blocks, bool retryOnlyIdempotentBlocks, params (string Id, Dictionary<string, JsonElement> Config)[] nodes)
    {
        var graph = new WorkflowDefinition
        {
            Nodes =
            [
                new WorkflowNodeDefinition { Id = "start", BlockTypeId = WorkflowGraphHelpers.WorkflowInputBlockTypeId },
                .. nodes.Select(node => new WorkflowNodeDefinition { Id = node.Id, BlockTypeId = Blocks.TypeId, Config = node.Config })
            ],
            Edges = [.. nodes.Select((node, index) => new WorkflowConnectionDefinition
            {
                Id = $"e{index}", SourceNodeId = index == 0 ? "start" : nodes[index - 1].Id, TargetNodeId = node.Id
            })]
        };
        return MachineRuns.RunAsync(GraphRuns.Unchecked(graph, blocks), blocks, retryOnlyIdempotentBlocks: retryOnlyIdempotentBlocks);
    }

    private sealed class Blocks(bool hangs = false) : IWorkflowBlocks, IWorkflowBlockFactory, IWorkflowBlockPlugin
    {
        public const string TypeId = "test.block";

        public int Calls { get; private set; }
        public string BlockTypeId => TypeId;
        public string DisplayName => TypeId;
        public string Description => string.Empty;
        public string Category => "test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
        public bool IsIdempotent => false;
        public IWorkflowBlockPlugin Create() => this;
        public IWorkflowBlockFactory? Find(string blockTypeId) => blockTypeId == TypeId ? this : null;
        public bool ContainsPrivilegedBlock(string? definitionJson) => false;
        public IReadOnlyCollection<IWorkflowBlockFactory> GetAll() => [this];

        public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
        {
            Calls++;
            if (hangs)
            {
                var cancelled = new TaskCompletionSource();
                using var registration = cancellationToken.Register(() => cancelled.TrySetResult());
                await cancelled.Task;
                throw new TaskCanceledException(null, null, cancellationToken);
            }
            return new Dictionary<string, object?>();
        }
    }
}
