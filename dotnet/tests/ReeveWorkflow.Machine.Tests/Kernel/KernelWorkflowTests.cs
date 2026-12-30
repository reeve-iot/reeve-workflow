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

    private static async Task<Guid> AdmitAnotherAsync(KernelRig rig)
    {
        var id = Guid.NewGuid();
        var world = rig.World.WithStart(rig.World.Start with { ExecutionId = id });
        var booted = world.BootForStart();
        var started = MachineCore.Start(booted.Linked!, booted.Policy, world.Start, world.Clock.GetUtcNow());
        await MachineRunAdmissions.AdmitAsync(
            rig.Store, started, new MachineRunColumns(world.Start.UserId, null, WorkflowStartKind.Manual, WorkflowTraceMode.Full, true), CancellationToken.None);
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
    public async Task Admitting_a_start_stores_its_image_an_initial_cursor_and_the_start_time_as_the_admission_time()
    {
        using var rig = await KernelRig.AdmittedAsync(Chain());

        var snapshot = (await rig.Store.FindAsync(rig.ExecutionId))!;

        snapshot.Row.State.Should().Be(MachineRunState.Admitted);
        snapshot.Row.AdmittedAt.Should().Be(T);
        snapshot.HistoryCursorJson.Should().Be(MachineHistoryCursor.Initial.ToJson());
        MachineCanonical.Image(RunImageSerializer.Deserialize(snapshot.Image)).Should().Be(MachineCanonical.Image(rig.Started.Image));
        rig.Store.Batches.Should().BeEmpty("the history opens when the run is granted");
    }

    [Fact]
    public async Task An_admitted_run_carries_the_versions_its_image_pins_as_data()
    {
        using var rig = await KernelRig.AdmittedAsync(Chain());

        var pins = rig.Store.PinsOf(rig.ExecutionId);

        pins.Should().NotBeEmpty();
        pins.Should().BeEquivalentTo(rig.Started.Image.PinnedVersions);
    }

    [Fact]
    public async Task A_start_whose_events_are_not_the_single_run_started_event_is_refused_by_name()
    {
        using var rig = await KernelRig.AdmittedAsync(Chain());
        var extra = new NodeStarted(T, 1, MachineNodePath.Of("a"), "script", "a", 0, false);
        var columns = new MachineRunColumns(Guid.NewGuid(), null, WorkflowStartKind.Manual, WorkflowTraceMode.Full, true);
        var store = new FakeRunStore();

        var more = () => MachineRunAdmissions.AdmitAsync(store, new MachineStep(rig.Started.Image, [.. rig.Started.Events, extra]), columns, CancellationToken.None);
        var fewer = () => MachineRunAdmissions.AdmitAsync(store, new MachineStep(rig.Started.Image, []), columns, CancellationToken.None);

        (await more.Should().ThrowAsync<MachineKernelException>()).Which.Code.Should().Be(MachineKernelRules.RunEndsAtStart);
        (await fewer.Should().ThrowAsync<MachineKernelException>()).Which.Code.Should().Be(MachineKernelRules.RunEndsAtStart);
        (await store.ListUnfinishedAsync(null)).Should().BeEmpty();
    }

    [Fact]
    public async Task Reconciling_promotes_and_then_decides_the_admitted_runs_in_admission_order_and_reads_once_when_nothing_waits()
    {
        using var rig = await KernelRig.AdmittedAsync(Chain());
        var second = await AdmitAnotherAsync(rig);
        var third = await AdmitAnotherAsync(rig);

        var actions = await rig.Workflow.ReconcileAsync(CancellationToken.None);

        rig.Store.Calls.Should().Equal(["promote", "list", $"decide:{rig.ExecutionId}", $"decide:{second}", $"decide:{third}"]);
        actions.Run.Select(row => row.ExecutionId).Should().Equal(rig.ExecutionId, second, third);
        actions.Cancel.Should().BeEmpty();
        actions.Audit.Select(Describe).Should().Equal(
            $"granted:{rig.ExecutionId}:Admitted", $"granted:{second}:Admitted", $"granted:{third}:Admitted");
        actions.Backstop.Should().BeTrue("the granted runs are running and nothing else brings them back if their activation is lost");
    }

    [Fact]
    public async Task A_run_granted_by_an_earlier_reconcile_is_listed_again_after_the_newly_granted_ones_and_the_backstop_stays_until_it_ends()
    {
        using var rig = await KernelRig.AdmittedAsync(Chain());
        var first = await rig.Workflow.ReconcileAsync(CancellationToken.None);
        var second = await AdmitAnotherAsync(rig);

        var again = await rig.Workflow.ReconcileAsync(CancellationToken.None);

        first.Run.Select(row => row.ExecutionId).Should().Equal(rig.ExecutionId);
        again.Run.Select(row => row.ExecutionId).Should().Equal(second, rig.ExecutionId);
        again.Audit.Select(Describe).Should().Equal($"granted:{second}:Admitted");
        again.Backstop.Should().BeTrue();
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
    public async Task Every_decision_of_the_store_maps_to_what_the_host_does_and_a_waiting_run_keeps_the_backstop()
    {
        using var rig = await KernelRig.AdmittedAsync(Chain());
        var queued = await AdmitAnotherAsync(rig);
        var restart = await AdmitAnotherAsync(rig);
        var refused = await AdmitAnotherAsync(rig);
        var decided = await AdmitAnotherAsync(rig);
        var missing = await AdmitAnotherAsync(rig);
        var aside = rig.Store.Row(rig.ExecutionId) with { ExecutionId = Guid.NewGuid() };
        var asideToo = aside with { ExecutionId = Guid.NewGuid() };
        var superseded = Guid.NewGuid();
        rig.Store.DecideScript = id => id switch
        {
            _ when id == rig.ExecutionId => new MachineRunDecision.Granted(rig.Store.Row(id), [aside]),
            _ when id == queued => new MachineRunDecision.Queued(rig.Store.Row(id)),
            _ when id == restart => new MachineRunDecision.RestartPending(rig.Store.Row(id), [superseded], [asideToo]),
            _ when id == refused => new MachineRunDecision.Refused(rig.Store.Row(id), MachineRunRefusal.Skipped, "busy"),
            _ when id == decided => new MachineRunDecision.AlreadyDecided(rig.Store.Row(id)),
            _ when id == missing => new MachineRunDecision.Missing(),
            _ => null,
        };

        var actions = await rig.Workflow.ReconcileAsync(CancellationToken.None);

        actions.Run.Select(row => row.ExecutionId).Should().Equal(rig.ExecutionId);
        actions.Cancel.Should().Equal([superseded]);
        actions.Audit.Select(Describe).Should().Equal(
            $"stood-aside:{aside.ExecutionId}:restart_mode_superseded_by_a_newer_trigger",
            $"granted:{rig.ExecutionId}:Admitted",
            $"queued:{queued}",
            $"restart-pending:{restart}:{superseded}",
            $"stood-aside:{asideToo.ExecutionId}:restart_mode_superseded_by_a_newer_trigger",
            $"refused:{refused}:Skipped:busy");
        actions.Backstop.Should().BeTrue("rows still wait for a place");
    }

    [Fact]
    public async Task A_run_queued_and_promoted_in_one_reconcile_is_audited_as_queued_and_then_granted_from_the_queue()
    {
        using var rig = await KernelRig.AdmittedAsync(Chain());
        var row = rig.Store.Row(rig.ExecutionId);
        rig.Store.DecideScript = _ => new MachineRunDecision.Queued(row with { State = MachineRunState.Queued });
        rig.Store.PromoteScript = () => rig.Store.Calls.Contains($"decide:{rig.ExecutionId}")
            ? new MachineRunPromotion([new MachineRunGranted(row with { State = MachineRunState.Running }, MachineRunState.Queued)], [])
            : new MachineRunPromotion([], []);

        var actions = await rig.Workflow.ReconcileAsync(CancellationToken.None);

        actions.Run.Select(run => run.ExecutionId).Should().Equal(rig.ExecutionId);
        actions.Audit.Select(Describe).Should().Equal($"queued:{rig.ExecutionId}", $"granted:{rig.ExecutionId}:Queued");
    }

    [Fact]
    public async Task The_runs_a_promotion_grants_are_run_and_the_ones_it_stands_aside_are_audit_only()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var granted = rig.Store.Row(rig.ExecutionId) with { ExecutionId = Guid.NewGuid() };
        var restarted = granted with { ExecutionId = Guid.NewGuid() };
        var aside = granted with { ExecutionId = Guid.NewGuid() };
        rig.Store.Replace(await AdmitAnotherAsync(rig), row => row with { State = MachineRunState.Queued });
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
        rig.Store.Replace(await AdmitAnotherAsync(rig), row => row with { State = waiting });
        rig.Store.Calls.Clear();

        await rig.Workflow.TickAsync(CancellationToken.None);

        rig.Store.Calls.Should().Equal(["list", "promote", "list"]);
    }

    [Theory]
    [InlineData("queued")]
    [InlineData("restart")]
    [InlineData("already")]
    [InlineData("missing")]
    public async Task A_decision_that_leaves_a_run_waiting_or_that_another_activation_made_has_the_reconcile_promote_and_list_again(string answer)
    {
        using var rig = await KernelRig.AdmittedAsync(Chain());
        var row = rig.Store.Row(rig.ExecutionId);
        rig.Store.DecideScript = _ => answer switch
        {
            "queued" => new MachineRunDecision.Queued(row with { State = MachineRunState.Queued }),
            "restart" => new MachineRunDecision.RestartPending(row with { State = MachineRunState.RestartPending }, [], []),
            "already" => new MachineRunDecision.AlreadyDecided(row),
            _ => new MachineRunDecision.Missing(),
        };
        rig.Store.Calls.Clear();

        await rig.Workflow.ReconcileAsync(CancellationToken.None);

        rig.Store.Calls.Should().Equal(["promote", "list", $"decide:{rig.ExecutionId}", "promote", "list"]);
    }

    [Fact]
    public async Task A_refused_run_is_taken_out_of_the_list_without_reading_it_again()
    {
        using var rig = await KernelRig.AdmittedAsync(Chain());
        rig.Store.DecideScript = id => new MachineRunDecision.Refused(rig.Store.Row(id), MachineRunRefusal.Skipped, "busy");
        rig.Store.Calls.Clear();

        var actions = await rig.Workflow.ReconcileAsync(CancellationToken.None);

        rig.Store.Calls.Should().Equal(["promote", "list", $"decide:{rig.ExecutionId}"]);
        actions.Backstop.Should().BeFalse();
    }

    [Fact]
    public async Task A_run_that_cannot_be_decided_does_not_keep_the_running_runs_from_being_run_and_is_named_in_the_failures()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        var broken = await AdmitAnotherAsync(rig);
        var fine = await AdmitAnotherAsync(rig);
        var fault = new InvalidOperationException("the version is gone");
        rig.Store.DecideScript = id => id == broken ? throw fault : null;

        var actions = await rig.Workflow.ReconcileAsync(CancellationToken.None);

        actions.Failures.Should().Equal([fault]);
        actions.Run.Select(row => row.ExecutionId).Should().Equal(fine, rig.ExecutionId);
        actions.Backstop.Should().BeTrue();
    }

    [Fact]
    public async Task A_promotion_that_fails_does_not_keep_the_running_runs_from_being_run()
    {
        using var rig = await KernelRig.GrantedAsync(Chain());
        rig.Store.Replace(await AdmitAnotherAsync(rig), row => row with { State = MachineRunState.Queued });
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
        using var waiting = await KernelRig.AdmittedAsync(Chain());
        using var running = await KernelRig.GrantedAsync(Chain());
        using var finished = await KernelRig.GrantedAsync(Chain());
        await finished.RunToEndAsync();

        var cancelled = await waiting.Workflow.CancelAsync(waiting.ExecutionId, CancellationToken.None);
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
        var restart = await AdmitAnotherAsync(rig);
        rig.Store.Replace(restart, row => row with { State = MachineRunState.RestartPending });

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
        var restart = await AdmitAnotherAsync(rig);
        var later = await AdmitAnotherAsync(rig);
        rig.Store.Replace(restart, row => row with { State = MachineRunState.RestartPending });
        rig.Store.Replace(later, row => row with { State = MachineRunState.Running });
        rig.Store.Replace(rig.ExecutionId, row => row with { State = MachineRunState.Parked, ParkedKind = MachineRunParkedKind.Trigger });

        var actions = await rig.Workflow.ReconcileAsync(CancellationToken.None);

        actions.Cancel.Should().BeEmpty();
    }
}
