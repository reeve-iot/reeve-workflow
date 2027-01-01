using AwesomeAssertions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Kernel;
using ReeveWorkflow.Machine.Testing;
using ReeveWorkflow.Machine.Tests.Core;
using static ReeveWorkflow.Machine.Tests.Kernel.KernelWorlds;

namespace ReeveWorkflow.Machine.Tests.Kernel;

public sealed class KernelWorkflowTests
{
    public static TheoryData<string> M4() => [.. M4Programs.Names];

    public static TheoryData<string> Calls() => [.. CallPrograms.Names];

    public static TheoryData<string> Waits() => WaitProgramTests.AllNames();

    private static string Describe(MachineWorkflowAudit audit) => audit switch
    {
        MachineWorkflowAudit.StoodAside stoodAside => $"stood-aside:{stoodAside.Row.ExecutionId}:{stoodAside.Reason}",
        MachineWorkflowAudit.Granted granted => $"granted:{granted.Row.ExecutionId}:{granted.From}",
        MachineWorkflowAudit.Queued queued => $"queued:{queued.Row.ExecutionId}",
        MachineWorkflowAudit.RestartPending pending => $"restart-pending:{pending.Row.ExecutionId}:{string.Join(",", pending.Superseding)}",
        MachineWorkflowAudit.Refused refused => $"refused:{refused.Row.ExecutionId}:{refused.Refusal}:{refused.Reason}",
        _ => throw new InvalidOperationException("Unknown audit."),
    };

    private static async Task<Guid> StartAnotherAsync(KernelRig rig)
    {
        var id = Guid.NewGuid();
        var world = rig.World.WithStart(rig.World.Start with { ExecutionId = id });
        var booted = world.BootForStart();
        var started = MachineCore.Start(booted.Linked!, booted.Policy, world.Start, world.Clock.GetUtcNow());
        await rig.Workflow.StartAsync(
            MachineRunAdmissions.Of(started, new MachineRunColumns(world.Start.UserId, null, WorkflowStartKind.Manual, WorkflowTraceMode.Full, true)),
            CancellationToken.None);
        return id;
    }

    private static async Task<Guid> AddAnotherAsync(KernelRig rig, MachineRunState state)
    {
        var id = await StartAnotherAsync(rig);
        rig.Store.Replace(id, row => row with { State = state });
        return id;
    }

    [Theory]
    [MemberData(nameof(M4))]
    public async Task The_opening_the_workflow_kernel_rebuilds_from_the_image_is_the_history_of_the_start_of_an_M4_program(string name) =>
        await AssertOpeningAsync(M4Programs.Of(name));

    [Theory]
    [MemberData(nameof(Calls))]
    public async Task The_opening_the_workflow_kernel_rebuilds_from_the_image_is_the_history_of_the_start_of_a_call_program(string name) =>
        await AssertOpeningAsync(CallPrograms.Of(name));

    [Theory]
    [MemberData(nameof(Waits))]
    public async Task The_opening_the_workflow_kernel_rebuilds_from_the_image_is_the_history_of_the_start_of_a_wait_program(string name) =>
        await AssertOpeningAsync(WaitProgramTests.ScenarioOf(name));

    private static async Task AssertOpeningAsync(MachineScenario scenario)
    {
        using var rig = await KernelRig.GrantedAsync(scenario.Create());
        var row = rig.Store.Row(rig.ExecutionId);
        var runner = rig.World.BootForResume().Runner;
        var options = new MachineHistoryOptions(row.OwnerUserId, row.AutomationId, row.StartKind, row.TraceMode, row.RecordLogEntries)
        {
            MaxRecordedSteps = runner.Options.MaxRecordedSteps,
            MaxPayloadValueBytes = runner.Options.MaxPayloadValueBytes,
        };

        var expected = MachineHistoryProjection.Project(rig.Started.Events, MachineHistoryCursor.Initial, options);

        rig.Store.Batches.Should().ContainSingle().Which.Should().BeEquivalentTo(expected.Batch);
        (await rig.Store.FindAsync(rig.ExecutionId))!.HistoryCursorJson.Should().Be(expected.Cursor.ToJson());
    }

    [Fact]
    public async Task Reconciling_promotes_and_reads_the_list_once_and_runs_what_is_running_in_admission_order()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var second = await StartAnotherAsync(rig);
        rig.Store.Calls.Clear();

        var actions = await rig.Workflow.ReconcileAsync(CancellationToken.None);

        rig.Store.Calls.Should().Equal("promote", "list");
        actions.Run.Select(row => row.ExecutionId).Should().Equal(rig.ExecutionId, second);
        actions.Cancel.Should().BeEmpty();
        actions.Audit.Should().BeEmpty();
        actions.Backstop.Should().BeTrue("the granted runs are running and nothing else brings them back if their activation is lost");
    }

    [Fact]
    public async Task A_run_granted_earlier_is_listed_again_after_the_newly_granted_ones_and_the_backstop_stays_until_it_ends()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var second = await AddAnotherAsync(rig, MachineRunState.Queued);
        rig.Store.PromoteScript = () =>
        {
            rig.Store.Replace(second, row => row with { State = MachineRunState.Running });
            return new MachineRunPromotion([new MachineRunGranted(rig.Store.Row(second), MachineRunState.Queued)], []);
        };

        var actions = await rig.Workflow.ReconcileAsync(CancellationToken.None);

        actions.Run.Select(row => row.ExecutionId).Should().Equal(second, rig.ExecutionId);
        actions.Audit.Select(Describe).Should().Equal($"granted:{second}:Queued");
        actions.Backstop.Should().BeTrue();
    }

    [Fact]
    public async Task The_backstop_lets_go_once_no_run_of_the_workflow_is_unfinished()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        await rig.RunToEndAsync();

        var actions = await rig.Workflow.TickAsync(CancellationToken.None);

        actions.Run.Should().BeEmpty();
        actions.Backstop.Should().BeFalse();
    }

    [Fact]
    public async Task The_runs_a_promotion_grants_are_run_and_the_ones_it_stands_aside_are_audit_only()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var granted = rig.Store.Row(rig.ExecutionId) with { ExecutionId = Guid.NewGuid() };
        var restarted = granted with { ExecutionId = Guid.NewGuid() };
        var aside = granted with { ExecutionId = Guid.NewGuid() };
        await AddAnotherAsync(rig, MachineRunState.Queued);
        rig.Store.PromoteScript = () => new MachineRunPromotion(
            [new MachineRunGranted(granted, MachineRunState.Queued), new MachineRunGranted(restarted, MachineRunState.RestartPending)], [aside]);

        var actions = await rig.Workflow.ReconcileAsync(CancellationToken.None);

        actions.Run.Take(2).Should().Equal(granted, restarted);
        actions.Cancel.Should().BeEmpty();
        actions.Audit.Select(Describe).Should().Equal(
            $"stood-aside:{aside.ExecutionId}:restart_mode_superseded_by_a_newer_trigger",
            $"granted:{granted.ExecutionId}:Queued",
            $"granted:{restarted.ExecutionId}:RestartPending");
    }

    [Fact]
    public async Task A_tick_of_a_workflow_with_no_waiting_run_lists_once_and_promotes_nothing()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        rig.Store.Calls.Clear();

        var actions = await rig.Workflow.TickAsync(CancellationToken.None);

        rig.Store.Calls.Should().Equal(["list"]);
        actions.Run.Select(row => row.ExecutionId).Should().Equal([rig.ExecutionId]);
        actions.Backstop.Should().BeTrue();
    }

    [Theory]
    [InlineData(MachineRunState.Queued)]
    [InlineData(MachineRunState.RestartPending)]
    public async Task A_run_that_waits_for_a_place_has_the_tick_promote(MachineRunState waiting)
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        await AddAnotherAsync(rig, waiting);
        rig.Store.Calls.Clear();

        await rig.Workflow.TickAsync(CancellationToken.None);

        rig.Store.Calls.Should().Equal(["list", "promote", "list"]);
    }

    [Fact]
    public async Task A_promotion_that_fails_does_not_keep_the_running_runs_from_being_run()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        await AddAnotherAsync(rig, MachineRunState.Queued);
        var fault = new InvalidOperationException("the version is gone");
        rig.Store.PromoteScript = () => throw fault;

        var actions = await rig.Workflow.ReconcileAsync(CancellationToken.None);

        actions.Failures.Should().Equal([fault]);
        actions.Run.Select(row => row.ExecutionId).Should().Equal([rig.ExecutionId]);
    }

    [Fact]
    public async Task A_run_whose_activation_was_lost_before_it_ever_parked_is_run_again_by_the_next_reconcile()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        rig.Observer.CrashAfterCommits = 2;
        (await rig.RunToEndAsync()).End.Should().Be(KernelEnd.Crashed);
        rig.Observer.CrashAfterCommits = null;

        var actions = await rig.Workflow.ReconcileAsync(CancellationToken.None);

        rig.Scheduler.Backstop.Should().BeFalse();
        actions.Run.Select(row => row.ExecutionId).Should().Equal([rig.ExecutionId]);
        actions.Backstop.Should().BeTrue();
    }

    [Fact]
    public async Task Cancelling_a_run_without_a_place_finishes_it_and_one_with_a_place_is_the_activations_to_cancel()
    {
        using var waiting = await KernelRig.GrantedAsync(Chain());
        var pending = await AddAnotherAsync(waiting, MachineRunState.Queued);
        using var running = await KernelRig.GrantedAsync(Chain());
        using var finished = await KernelRig.GrantedAsync(Chain());
        await finished.RunToEndAsync();

        var cancelled = await waiting.Workflow.CancelAsync(pending, CancellationToken.None);
        var forward = await running.Workflow.CancelAsync(running.ExecutionId, CancellationToken.None);
        var done = await finished.Workflow.CancelAsync(finished.ExecutionId, CancellationToken.None);
        var absent = await running.Workflow.CancelAsync(Guid.NewGuid(), CancellationToken.None);

        cancelled.Should().BeOfType<MachineWorkflowCancel.Cancelled>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Cancelled);
        forward.Should().BeOfType<MachineWorkflowCancel.ForwardToRun>().Which.Row.State.Should().Be(MachineRunState.Running);
        done.Should().BeOfType<MachineWorkflowCancel.Finished>();
        absent.Should().BeOfType<MachineWorkflowCancel.Missing>();
    }

    [Fact]
    public async Task While_a_restart_waits_every_reconcile_lists_the_runs_that_hold_a_place_before_it_so_a_lost_cancel_is_sent_again()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        await AddAnotherAsync(rig, MachineRunState.RestartPending);

        var first = await rig.Workflow.ReconcileAsync(CancellationToken.None);
        var second = await rig.Workflow.ReconcileAsync(CancellationToken.None);

        first.Cancel.Should().Equal([rig.ExecutionId]);
        second.Cancel.Should().Equal([rig.ExecutionId]);
        second.Run.Select(row => row.ExecutionId).Should().Equal([rig.ExecutionId]);
    }

    [Fact]
    public async Task Runs_admitted_after_the_waiting_restart_and_runs_that_hold_no_place_are_not_cancelled()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        await AddAnotherAsync(rig, MachineRunState.RestartPending);
        await StartAnotherAsync(rig);
        rig.Store.Replace(rig.ExecutionId, row => row with { State = MachineRunState.Parked, ParkedKind = MachineRunParkedKind.Trigger });

        var actions = await rig.Workflow.ReconcileAsync(CancellationToken.None);

        actions.Cancel.Should().BeEmpty();
    }
}
