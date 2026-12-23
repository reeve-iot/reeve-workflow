using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Tests.TestSupport;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;
using Xunit;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;

namespace ReeveWorkflow.Core.Tests.Execution;

public sealed class WaitConditionScopeTests
{
    [Theory]
    [InlineData("alice", "satisfied")]
    [InlineData("bob", "timed_out")]
    public async Task A_wait_condition_reads_the_parameters_the_run_was_started_with(string compareTo, string outcome)
    {
        var result = await RunAsync($"expr:${{parameter.who}} == \"{compareTo}\"", "alice", TimeZoneInfo.Utc);

        WakeOutcome(result).Should().Be(outcome);
    }

    [Theory]
    [InlineData(12, "satisfied")]
    [InlineData(10, "timed_out")]
    public async Task A_wait_condition_reads_local_time_in_the_zone_the_host_answers(int hour, string outcome)
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("test/plus-two", TimeSpan.FromHours(2), "test/plus-two", "test/plus-two");

        var result = await RunAsync($"expr:${{now.localhour}} == {hour}", "alice", zone);

        WakeOutcome(result).Should().Be(outcome);
    }

    [Theory]
    [InlineData(12, "satisfied")]
    [InlineData(10, "timed_out")]
    public async Task A_wait_condition_reads_local_time_in_the_zone_the_host_resolves_for_the_run(int hour, string outcome)
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("test/plus-two", TimeSpan.FromHours(2), "test/plus-two", "test/plus-two");
        var clock = new FakeTimeProvider(MachineRuns.Start);
        var plan = new WaitPlan().Recheck("wait", TimeSpan.FromSeconds(10), timeout: TimeSpan.FromMinutes(1));
        var blocks = new UncheckedWorkflowBlocks([new WaitBlock(new RecordingLedger(), plan)]);

        var result = await RunAsync(
            blocks, clock, $"expr:${{now.localhour}} == {hour}", "alice", TimeZoneInfo.Utc, resolveZone: (_, _) => Task.FromResult(zone));

        WakeOutcome(result).Should().Be(outcome);
    }

    [Theory]
    [MemberData(nameof(UnusableHostData))]
    public async Task A_wait_whose_host_data_is_not_a_JSON_document_of_unique_names_never_parks_and_fails_the_node(string kind, string hostJson)
    {
        var clock = new FakeTimeProvider(MachineRuns.Start);
        var plan = kind switch
        {
            "trigger" => new WaitPlan().Trigger("wait", ["k"], TimeSpan.FromMinutes(1), hostJson: hostJson),
            "until" => new WaitPlan().Until("wait", clock, TimeSpan.FromMinutes(1), hostJson),
            _ => new WaitPlan().Recheck("wait", TimeSpan.FromSeconds(10), timeout: TimeSpan.FromMinutes(1), hostJson: hostJson),
        };
        var blocks = new UncheckedWorkflowBlocks([new WaitBlock(new RecordingLedger(), plan)]);

        var result = await RunAsync(blocks, clock, "expr:true", "alice", TimeZoneInfo.Utc);

        result.Events.OfType<NodeWaiting>().Should().BeEmpty();
        result.Failure().NodeId.Should().Be("wait");
        result.Failure().Code.Should().Be(WorkflowErrorCodes.SuspendConfigInvalid);
    }

    public static TheoryData<string, string> UnusableHostData()
    {
        var rows = new TheoryData<string, string>();
        foreach (var kind in new[] { "trigger", "until", "recheck" })
        {
            rows.Add(kind, """ {"a":1,"a":2} """);
            rows.Add(kind, """ {"a":{"k":1,"k":2}} """);
            rows.Add(kind, "not json");
        }

        return rows;
    }

    [Fact]
    public async Task A_wait_condition_that_reads_no_helper_asks_the_helper_resolver_nothing()
    {
        var clock = new FakeTimeProvider(MachineRuns.Start);
        var plan = new WaitPlan().Recheck("wait", TimeSpan.FromSeconds(10), timeout: TimeSpan.FromMinutes(1));
        var blocks = new UncheckedWorkflowBlocks([new WaitBlock(new RecordingLedger(), plan)]);

        var result = await RunAsync(blocks, clock, "expr:1 == 1", "alice", TimeZoneInfo.Utc, new NoHelpers());

        WakeOutcome(result).Should().Be("satisfied");
    }

    private static string WakeOutcome(MachineDriveResult result) =>
        result.Step("wait").Outputs!["Outcome"].GetString()!;

    private static Task<MachineDriveResult> RunAsync(string condition, string who, TimeZoneInfo zone)
    {
        var clock = new FakeTimeProvider(MachineRuns.Start);
        var plan = new WaitPlan().Recheck("wait", TimeSpan.FromSeconds(10), timeout: TimeSpan.FromMinutes(1));
        var blocks = new UncheckedWorkflowBlocks([new WaitBlock(new RecordingLedger(), plan)]);
        return RunAsync(blocks, clock, condition, who, zone);
    }

    private static Task<MachineDriveResult> RunAsync(
        IWorkflowBlocks blocks, FakeTimeProvider clock, string condition, string who, TimeZoneInfo zone, IHelperResolver? helpers = null,
        Func<IServiceProvider, CancellationToken, Task<TimeZoneInfo>>? resolveZone = null)
    {
        var graph = Graph(
            [StartNode(), Node("wait", WaitBlock.DefaultTypeId, new { Condition = condition })],
            [Edge("e0", "start", "wait")]);
        var compiled = MachineCompiledWorkflow.Compile(
            graph, new CatalogueBlockShapeSource(blocks), Signature(inputs: [("who", PortValueType.String, true)]));
        var world = new MachineWorld(
            compiled, () => blocks, clock,
            new MachineRunStart(MachineRuns.ExecutionId, Guid.NewGuid(), new Dictionary<string, object?> { ["who"] = who }, null, null, [], null, null),
            time => new WorkflowGraphExecutorOptions { TimeProvider = time, TimeZone = zone, ResolveTimeZone = resolveZone },
            helpers is null ? null : () => helpers);
        return new MachineReferenceDriver(world).RunAsync();
    }

    private sealed class NoHelpers : IHelperResolver
    {
        public ValueTask<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>> CheckAsync(
            IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("nothing to check");

        public ValueTask<IReadOnlyDictionary<HelperPath, object?>> ReadAsync(
            IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("nothing to read");
    }
}
