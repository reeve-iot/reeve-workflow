using System.Data.Common;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore.Diagnostics;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Kernel;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.EntityFrameworkCore.PostgreSql.Tests;

public sealed partial class MachineKernelOnPostgresTests
{
    [Fact]
    public async Task A_run_of_one_block_sends_these_statements_and_write_transactions_at_each_stage_and_never_a_savepoint() =>
        await AssertSentAsync("statements_one", Shape.Chain(["a"]), new Stages(
            Start: new(2, 0, 1), Activate: new(0, 0, 0), Run: new(3, 0, 1), Release: new(0, 0, 0)));

    [Fact]
    public async Task Each_further_block_adds_the_statements_and_the_one_write_transaction_of_one_commit() =>
        await AssertSentAsync("statements_three", Shape.Chain(["a", "b", "c"]), new Stages(
            Start: new(2, 0, 1), Activate: new(0, 0, 0), Run: new(7, 0, 3), Release: new(0, 0, 0)));

    [Fact]
    public async Task A_call_of_a_sub_workflow_adds_the_commit_that_enters_it_and_returns_with_the_last_result() =>
        await AssertSentAsync("statements_call", Shape.Call(), new Stages(
            Start: new(3, 0, 1), Activate: new(0, 0, 0), Run: new(5, 0, 2), Release: new(0, 0, 0)));

    [Fact]
    public async Task A_start_without_a_book_a_start_that_does_not_fit_and_a_wake_each_claim_the_places_once()
    {
        var sql = new SentSql();
        var world = await WorldAsync("statements_claims", WorkflowMode.Single, waits: true, sql);
        sql.Take();

        var granted = (await world.StartAsync()).Snapshots.Should().ContainSingle().Subject;
        var first = sql.Take();
        (await world.StartAsync()).Audit.Should().ContainSingle().Which.Should().BeOfType<MachineWorkflowAudit.Refused>();
        var refused = sql.Take();
        using var kernel = world.NewKernel(granted.Row.ExecutionId);
        await kernel.ActivateAsync(granted, CancellationToken.None);
        await SettleAsync(kernel);
        sql.Take();
        kernel.Deliver(new MachineRunDelivery("k", 1));
        await kernel.StepAsync(CancellationToken.None);
        var wake = sql.Take();

        first.Should().Be(new Sent(4, 1, 1));
        refused.Should().Be(new Sent(3, 2, 1));
        wake.Should().Be(new Sent(5, 1, 1));
    }

    [Fact]
    public async Task The_late_release_of_an_earlier_park_does_not_give_away_the_place_the_woken_run_holds()
    {
        var world = await WorldAsync("kernel_late_release", WorkflowMode.Single, waits: true);
        var granted = (await world.StartAsync()).Snapshots.Should().ContainSingle().Subject;
        using var kernel = world.NewKernel(granted.Row.ExecutionId);
        await kernel.ActivateAsync(granted, CancellationToken.None);
        var parked = await SettleReleasingAsync(kernel);
        kernel.Deliver(new MachineRunDelivery("k", 1));
        await kernel.StepAsync(CancellationToken.None);
        (await world.StartAsync()).Audit.Should().ContainSingle().Which.Should().BeOfType<MachineWorkflowAudit.Refused>();

        await world.Workflow.ReleasedAsync(granted.Row.ExecutionId, parked, CancellationToken.None);

        (await world.StartAsync()).Audit.Should().ContainSingle().Which.Should().BeOfType<MachineWorkflowAudit.Refused>();
        (await world.Store.ListUnfinishedAsync(world.WorkflowId)).Should().ContainSingle().Which.State.Should().Be(MachineRunState.Running);
    }

    private static async Task<long> SettleReleasingAsync(MachineRunKernel kernel)
    {
        while (true)
        {
            var step = await kernel.StepAsync(CancellationToken.None);
            if (step.ReleasedRevision is { } released)
                return released;
            step.Should().BeOfType<MachineRunStep.Continue>();
        }
    }

    private async Task AssertSentAsync(string database, Shape shape, Stages expected)
    {
        var sql = new SentSql();
        var world = await WorldAsync(database, WorkflowMode.Parallel, waits: false, sql, shape);
        await world.Workflow.ReconcileAsync(CancellationToken.None);
        sql.Take();

        var granted = (await world.StartAsync()).Snapshots.Should().ContainSingle().Subject;
        var id = granted.Row.ExecutionId;
        var start = sql.Take();
        using var kernel = world.NewKernel(id);
        await kernel.ActivateAsync(granted, CancellationToken.None);
        var activate = sql.Take();
        var last = await SettleAsync(kernel);
        var run = sql.Take();
        await world.Workflow.ReleasedAsync(id, last.ReleasedRevision!.Value, CancellationToken.None);
        var release = sql.Take();

        var ended = last.Should().BeOfType<MachineRunStep.Ended>().Which;
        ended.Row.Outcome.Should().Be(MachineRunOutcome.Completed);
        ended.PromoteWorkflow.Should().BeTrue();
        new Stages(start, activate, run, release).Should().Be(expected);
        sql.Savepoints.Should().Be(0);
        world.Scheduler.Calls.Should().BeEmpty();
    }

    private sealed record Sent(int Statements, int Reads, int WriteTransactions);

    private sealed record Stages(Sent Start, Sent Activate, Sent Run, Sent Release);

    private sealed class SentSql : DbCommandInterceptor, IDbTransactionInterceptor
    {
        private bool writing;
        private int statements;
        private int reads;
        private int writeTransactions;

        public int Savepoints { get; private set; }

        public Sent Take()
        {
            var taken = new Sent(statements, reads, writeTransactions);
            statements = 0;
            reads = 0;
            writeTransactions = 0;
            return taken;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Count(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Count(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            Count(command);
            return ValueTask.FromResult(result);
        }

        public ValueTask<InterceptionResult> CreatingSavepointAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            Savepoints++;
            return ValueTask.FromResult(result);
        }

        public Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (writing)
                writeTransactions++;
            writing = false;
            return Task.CompletedTask;
        }

        private void Count(DbCommand command)
        {
            var sent = command.CommandText.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            statements += sent.Length;
            reads += sent.Count(statement => !Writes(statement));
            if (!sent.Any(Writes))
                return;
            if (command.Transaction is null)
                writeTransactions++;
            else
                writing = true;
        }

        private static bool Writes(string statement) =>
            statement.StartsWith("INSERT", StringComparison.Ordinal) || statement.StartsWith("UPDATE", StringComparison.Ordinal)
            || statement.StartsWith("DELETE", StringComparison.Ordinal);
    }

    private sealed record Shape(Func<IBlockShapeSource, Guid, Guid, MachineCompiledWorkflow> Compile)
    {
        public static Shape Chain(string[] nodes) => new((blocks, workflowId, versionId) =>
        {
            var definitions = nodes.Select(id => Node(id, id == "w" ? WaitBlock.DefaultTypeId : "script")).ToList();
            var graph = Graph(
                [StartNode(), .. definitions, Node("out", WorkflowGraphHelpers.WorkflowOutputBlockTypeId)],
                [
                    Edge("e0", "start", nodes[0], ("Name", "In")),
                    .. nodes.Skip(1).Select((id, index) => Edge($"e{index + 1}", nodes[index], id, ("Out", "In"))),
                    Edge("eo", nodes[^1], "out", ("Out", "Result")),
                ]);
            return MachineCompiledWorkflow.Compile(graph, blocks, Signature(), null, null, workflowId, versionId);
        });

        public static Shape Call() => new((blocks, workflowId, versionId) =>
        {
            var callee = Chain(["c"]).Compile(blocks, Guid.NewGuid(), Guid.NewGuid());
            var call = new WorkflowNodeDefinition
            {
                Id = "call",
                BlockTypeId = WorkflowGraphHelpers.SubWorkflowBlockTypeId,
                Config = new() { ["WorkflowId"] = System.Text.Json.JsonSerializer.SerializeToElement(callee.WorkflowId.ToString()) },
            };
            var graph = Graph(
                [StartNode(), call, Node("out", WorkflowGraphHelpers.WorkflowOutputBlockTypeId)],
                [Edge("e0", "start", "call", ("Name", "Name")), Edge("eo", "call", "out", ("Result", "Result"))]);
            return MachineCompiledWorkflow.CompileCalling(graph, blocks, Signature(), [callee], null, null, workflowId, versionId);
        });
    }
}
