using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace ReeveWorkflow.Core.Tests.Execution;

public sealed class WorkflowRunEndingsTests
{
    private static readonly Guid Workflow = Guid.NewGuid();
    private static readonly Guid Row = Guid.NewGuid();
    private static readonly Guid Entry = Guid.NewGuid();
    private const string Replica = "replica-a";

    private static WorkflowRunExit Exit(Exception? thrown = null) => new()
    {
        WorkflowId = Workflow, RunRow = Row, Thrown = thrown, Mode = WorkflowMode.Single, MaxAttempts = 3
    };

    private static WorkflowRunEnding CancelledElsewhere() =>
        WorkflowRunEnding.Decide(Exit() with { RowLostByBeat = WorkflowRunOwnershipLoss.Cancelled });

    private static WorkflowRunStateRow CancelledRow(Guid? namesEntry) => new()
    {
        ExecutionId = Row,
        WorkflowId = Workflow,
        Status = WorkflowRunStateStatus.Cancelled,
        OwnedByReplicaId = null,
        VariablesJson = namesEntry is { } entry ? NamingEntry(entry) : "{}"
    };

    private static string NamingEntry(Guid entry) => System.Text.Json.JsonSerializer.Serialize(
        new WorkflowSuspensionStatePayload
        {
            VariablesJson = "{}", PreviousOutputsJson = "{}", TriggerEnvelopeJson = "{}",
            ExecutionStateId = Row, JournalExecutionId = entry, NodeInFlight = "hold", CheckpointFormat = WorkflowRunCheckpoint.Format
        },
        CoreJson.Info<WorkflowSuspensionStatePayload>());

    [Fact]
    public async Task An_entry_the_cancelled_row_names_is_left_to_whoever_cancelled_it()
    {
        var store = new ReadOnlyStore(() => CancelledRow(namesEntry: Entry));

        var goesOn = await WorkflowRunEndings.EntryGoesOnAsync(
            CancelledElsewhere(), store, Row, Entry, NullLogger.Instance);

        goesOn.Should().BeTrue();
    }

    [Fact]
    public async Task An_entry_the_cancelled_row_does_not_name_is_closed_here()
    {
        var store = new ReadOnlyStore(() => CancelledRow(namesEntry: null));

        var goesOn = await WorkflowRunEndings.EntryGoesOnAsync(
            CancelledElsewhere(), store, Row, Entry, NullLogger.Instance);

        goesOn.Should().BeFalse();
    }

    [Fact]
    public async Task An_entry_is_closed_here_when_the_cancelled_row_cannot_be_read()
    {
        var store = new ReadOnlyStore(() => throw new InvalidOperationException("database is away"));

        var goesOn = await WorkflowRunEndings.EntryGoesOnAsync(
            CancelledElsewhere(), store, Row, Entry, NullLogger.Instance);

        goesOn.Should().BeFalse();
    }

    [Fact]
    public async Task An_ending_that_finds_its_row_cancelled_while_writing_it_ends_cancelled_like_a_cancel_elsewhere()
    {
        var failed = WorkflowRunEnding.Decide(Exit(new InvalidOperationException("boom")));
        failed.Row.Should().Be(WorkflowRunRowEnding.EndIfOwned);
        var store = new ReadOnlyStore(() => CancelledRow(namesEntry: null) with { OwnedByReplicaId = Replica });

        var ended = await WorkflowRunEndings.EndRowAsync(failed, store, Row, Workflow, Replica, NullLogger.Instance);

        ended.Phase.Should().Be(WorkflowRunPhase.Cancelled);
        ended.JournalStatus.Should().Be(WorkflowExecutionStatus.Cancelled);
        ended.Row.Should().Be(WorkflowRunRowEnding.Leave);
        ended.ClosesWaits.Should().BeTrue();
        ended.Error.Should().BeOfType<WorkflowRunCancelledException>()
            .Which.StateExecutionId.Should().Be(Row);
        (await WorkflowRunEndings.EntryGoesOnAsync(ended, store, Row, Entry, NullLogger.Instance)).Should().BeFalse();
    }

    private sealed class ReadOnlyStore(Func<WorkflowRunStateRow?> read) : IWorkflowRunStateStore
    {
        public Task<Guid> BeginAsync(WorkflowRunStateBegin request, CancellationToken cancellationToken) =>
            Task.FromResult(Guid.NewGuid());

        public Task<WorkflowRunStateRow?> GetAsync(Guid executionId, CancellationToken cancellationToken) =>
            Task.FromResult(read());

        public Task<bool> TransitionAsync(WorkflowRunStateTransition request, CancellationToken cancellationToken) =>
            Task.FromResult(false);

        public Task<bool> CompleteAsync(Guid executionId, WorkflowRunStateStatus terminalStatus, string? failureReason,
            CancellationToken cancellationToken) => Task.FromResult(false);
    }
}
