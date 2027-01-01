using AwesomeAssertions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Kernel;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.EntityFrameworkCore.PostgreSql.Tests;

public sealed partial class MachineKernelOnPostgresTests
{
    [Theory]
    [InlineData(10)]
    [InlineData(100)]
    public async Task Unsatisfied_rechecks_write_nothing_to_the_run_and_the_satisfied_one_ends_it(int checks)
    {
        var interval = TimeSpan.FromSeconds(5);
        var holdsFrom = Start.Add(interval * checks).ToUnixTimeSeconds();
        var shape = new Shape((blocks, workflowId, versionId) =>
        {
            var wait = Node("w", WaitBlock.DefaultTypeId);
            wait.Config![WaitBlock.ConditionPort.Name] = System.Text.Json.JsonSerializer.SerializeToElement($"expr:${{now.epoch}} >= {holdsFrom}");
            var graph = Graph(
                [StartNode(), wait, Node("out", WorkflowGraphHelpers.WorkflowOutputBlockTypeId)],
                [Edge("e0", "start", "w", ("Name", "In")), Edge("eo", "w", "out", ("Out", "Result"))]);
            return MachineCompiledWorkflow.Compile(graph, blocks, Signature(), null, null, workflowId, versionId);
        });
        var sql = new SentSql();
        var world = await WorldAsync($"kernel_recheck_{checks}", WorkflowMode.Parallel, waits: true, sql, shape);
        world.Plan.Recheck("w", interval);
        var id = await world.AdmitAsync();
        await world.Workflow.ReconcileAsync(CancellationToken.None);
        using var kernel = world.NewKernel(id);
        await kernel.ActivateAsync(CancellationToken.None);
        (await SettleAsync(kernel)).Should().BeOfType<MachineRunStep.Idle>();
        var parked = (await world.Store.FindAsync(id))!;
        sql.Take();

        for (var check = 1; check < checks; check++)
        {
            world.Clock.Advance(interval);
            kernel.Wake().Should().Be(MachineRunSignal.StartStepping);
            (await SettleAsync(kernel)).Should().BeOfType<MachineRunStep.Idle>();
        }

        var waited = sql.Take();
        var waiting = (await world.Store.FindAsync(id))!;
        sql.Take();
        world.Clock.Advance(interval);
        kernel.Wake().Should().Be(MachineRunSignal.StartStepping);
        var last = await SettleAsync(kernel);
        var woken = sql.Take();

        parked.Row.ParkedKind.Should().Be(MachineRunParkedKind.Recheck);
        waited.Should().Be(new Sent(0, 0, 0));
        waiting.Row.Revision.Should().Be(parked.Row.Revision);
        waiting.Image.Should().Equal(parked.Image);
        last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Completed);
        woken.WriteTransactions.Should().Be(1);
    }
}
