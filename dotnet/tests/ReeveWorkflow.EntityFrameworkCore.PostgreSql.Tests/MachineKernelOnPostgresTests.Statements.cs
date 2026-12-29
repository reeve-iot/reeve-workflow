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
            Admit: new(2, 1), Grant: new(7, 1), Activate: new(1, 0), Run: new(8, 2), Release: new(1, 0)));

    [Fact]
    public async Task Each_further_block_adds_the_statements_and_the_one_write_transaction_of_one_commit() =>
        await AssertSentAsync("statements_three", Shape.Chain(["a", "b", "c"]), new Stages(
            Admit: new(2, 1), Grant: new(7, 1), Activate: new(1, 0), Run: new(16, 4), Release: new(1, 0)));

    [Fact]
    public async Task A_call_of_a_sub_workflow_adds_the_commit_that_enters_it_and_returns_with_the_last_result() =>
        await AssertSentAsync("statements_call", Shape.Call(), new Stages(
            Admit: new(3, 1), Grant: new(7, 1), Activate: new(1, 0), Run: new(11, 3), Release: new(1, 0)));

    private async Task AssertSentAsync(string database, Shape shape, Stages expected)
    {
        var sql = new SentSql();
        var world = await WorldAsync(database, WorkflowMode.Parallel, waits: false, sql, shape);
        sql.Take();

        var id = await world.AdmitAsync();
        var admit = sql.Take();
        await world.Workflow.ReconcileAsync(CancellationToken.None);
        var grant = sql.Take();
        using var kernel = world.NewKernel(id);
        await kernel.ActivateAsync(CancellationToken.None);
        var activate = sql.Take();
        var last = await SettleAsync(kernel);
        var run = sql.Take();
        await world.Workflow.ReconcileAsync(CancellationToken.None);
        var release = sql.Take();

        var ended = last.Should().BeOfType<MachineRunStep.Ended>().Which;
        ended.Row.Outcome.Should().Be(MachineRunOutcome.Completed);
        ended.PromoteWorkflow.Should().BeTrue();
        new Stages(admit, grant, activate, run, release).Should().Be(expected);
        sql.Savepoints.Should().Be(0);
        world.Scheduler.Calls.Should().BeEmpty();
    }

    private sealed record Sent(int Statements, int WriteTransactions);

    private sealed record Stages(Sent Admit, Sent Grant, Sent Activate, Sent Run, Sent Release);

    private sealed class SentSql : DbCommandInterceptor, IDbTransactionInterceptor
    {
        private bool writing;
        private int statements;
        private int writeTransactions;

        public int Savepoints { get; private set; }

        public Sent Take()
        {
            var taken = new Sent(statements, writeTransactions);
            statements = 0;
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
