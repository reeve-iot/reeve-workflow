using AwesomeAssertions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Kernel;
using ReeveWorkflow.Machine.Testing;
using ReeveWorkflow.Machine.Tests.Core;
using static ReeveWorkflow.Machine.Tests.Kernel.KernelWorlds;

namespace ReeveWorkflow.Machine.Tests.Kernel;

public sealed class KernelStartTests
{
    [Fact]
    public async Task A_start_that_gets_a_place_answers_its_run_and_reads_nothing_more()
    {
        using var rig = KernelRig.Began(Chain());

        var actions = await rig.StartAsync();

        var row = rig.Store.Row(rig.ExecutionId);
        row.State.Should().Be(MachineRunState.Running);
        actions.Run.Should().Equal(row);
        actions.Audit.Should().Equal(new MachineWorkflowAudit.Granted(row, null));
        actions.Cancel.Should().BeEmpty();
        actions.Failures.Should().BeEmpty();
        actions.Backstop.Should().BeTrue();
        rig.Store.PinsOf(rig.ExecutionId).Should().BeEquivalentTo(rig.Started.Image.PinnedVersions);
        rig.Store.Calls.Should().Equal($"start:{rig.ExecutionId}");
    }

    [Fact]
    public async Task A_refused_start_answers_the_refusal_and_no_run()
    {
        using var rig = KernelRig.Began(Chain());
        rig.Store.StartScript = id => new MachineRunDecision.Refused(rig.Store.Row(id), MachineRunRefusal.Dropped, "queue_full");

        var actions = await rig.StartAsync();

        actions.Audit.Should().ContainSingle().Which.Should().BeOfType<MachineWorkflowAudit.Refused>().Which.Reason.Should().Be("queue_full");
        actions.Run.Should().BeEmpty();
        rig.Store.Calls.Should().Equal($"start:{rig.ExecutionId}");
    }

    [Fact]
    public async Task A_start_that_has_to_wait_takes_a_place_given_back_meanwhile()
    {
        using var rig = KernelRig.Began(Chain());
        QueueTheStart(rig);
        rig.Store.PromoteScript = () =>
        {
            rig.Store.Replace(rig.ExecutionId, row => row with { State = MachineRunState.Running });
            return new MachineRunPromotion([new MachineRunGranted(rig.Store.Row(rig.ExecutionId), MachineRunState.Queued)], []);
        };

        var actions = await rig.StartAsync();

        actions.Audit.Select(audit => audit.GetType()).Should().Equal(typeof(MachineWorkflowAudit.Queued), typeof(MachineWorkflowAudit.Granted));
        actions.Run.Select(row => row.ExecutionId).Should().Equal(rig.ExecutionId);
        rig.Store.Calls.Should().Equal($"start:{rig.ExecutionId}", "promote", "list");
    }

    [Fact]
    public async Task A_start_that_was_stored_and_then_fails_to_promote_answers_the_run_and_the_failure()
    {
        using var rig = KernelRig.Began(Chain());
        QueueTheStart(rig);
        var fault = new InvalidOperationException("promotion failed");
        rig.Store.PromoteScript = () => throw fault;

        var actions = await rig.StartAsync();

        actions.Audit.Should().ContainSingle().Which.Should().BeOfType<MachineWorkflowAudit.Queued>();
        actions.Failures.Should().Equal(fault);
        actions.Backstop.Should().BeTrue();
    }

    [Fact]
    public async Task A_start_that_was_stored_and_is_cancelled_while_it_promotes_answers_the_run_and_the_cancellation()
    {
        using var rig = KernelRig.Began(Chain());
        QueueTheStart(rig);
        using var cancellation = new CancellationTokenSource();
        rig.Store.PromoteScript = () =>
        {
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        };

        var actions = await rig.Workflow.StartAsync(MachineRunAdmissions.Of(rig.Started, rig.Columns), cancellation.Token);

        actions.Audit.Should().ContainSingle().Which.Should().BeOfType<MachineWorkflowAudit.Queued>();
        actions.Failures.Should().ContainSingle().Which.Should().BeOfType<OperationCanceledException>();
    }

    [Fact]
    public async Task A_start_the_store_refuses_throws_its_refusal()
    {
        using var rig = KernelRig.Began(Chain());
        var refusal = new MachineRunStoreException(MachineRunStoreRules.WorkflowMissing, "no such workflow");
        rig.Store.StartFault = refusal;

        var start = () => rig.StartAsync();

        (await start.Should().ThrowAsync<MachineRunStoreException>()).Which.Should().BeSameAs(refusal);
        (await rig.Store.ListUnfinishedAsync(null)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_start_that_supersedes_the_holder_has_it_cancelled_and_names_the_start_that_stood_aside()
    {
        using var rig = KernelRig.Began(Chain());
        var superseded = Guid.NewGuid();
        MachineRunRow? aside = null;
        rig.Store.StartScript = id =>
        {
            aside = rig.Store.Row(id) with { ExecutionId = Guid.NewGuid() };
            rig.Store.Replace(id, row => row with { State = MachineRunState.RestartPending });
            return new MachineRunDecision.RestartPending(rig.Store.Row(id), [superseded], [aside]);
        };

        var actions = await rig.StartAsync();

        actions.Cancel.Should().Equal(superseded);
        actions.Audit.Should().HaveCount(2);
        actions.Audit[0].Should().BeOfType<MachineWorkflowAudit.RestartPending>().Which.Superseding.Should().Equal(superseded);
        actions.Audit[1].Should().Be(new MachineWorkflowAudit.StoodAside(aside!, WorkflowSupersessionReasons.NewerTrigger));
        rig.Store.Calls.Should().Equal($"start:{rig.ExecutionId}", "promote", "list");
    }

    [Fact]
    public async Task A_start_that_is_granted_over_a_waiting_start_names_it_as_stood_aside_before_the_grant()
    {
        using var rig = KernelRig.Began(Chain());
        var admission = MachineRunAdmissions.Of(rig.Started, rig.Columns);
        var granted = new MachineRunRow(
            admission.ExecutionId, admission.WorkflowId, MachineRunState.Running, null, null, 1, 0, 2, admission.OwnerUserId, null,
            admission.StartKind, admission.TraceMode, true, admission.AdmittedAt, admission.AdmittedAt, null);
        var aside = granted with { ExecutionId = Guid.NewGuid(), State = MachineRunState.RestartPending, AdmissionOrder = 1 };
        rig.Store.StartScript = _ => new MachineRunDecision.Granted(granted, [aside]);

        var actions = await rig.Workflow.StartAsync(admission, CancellationToken.None);

        actions.Run.Should().Equal(granted);
        actions.Audit.Should().Equal(
            new MachineWorkflowAudit.StoodAside(aside, WorkflowSupersessionReasons.NewerTrigger), new MachineWorkflowAudit.Granted(granted, null));
    }

    [Fact]
    public async Task A_start_of_another_workflows_run_is_refused_and_reaches_no_store()
    {
        using var rig = KernelRig.Began(Chain());
        var other = MachineRunAdmissions.Of(rig.Started, rig.Columns) with { WorkflowId = Guid.NewGuid() };

        var start = () => rig.Workflow.StartAsync(other, CancellationToken.None);

        await start.Should().ThrowAsync<ArgumentException>();
        (await rig.Store.ListUnfinishedAsync(null)).Should().BeEmpty();
    }

    [Fact]
    public void A_start_whose_events_are_not_the_single_run_started_event_is_refused_by_name()
    {
        using var rig = KernelRig.Began(Chain());

        var extra = new NodeStarted(T, 1, MachineNodePath.Of("a"), "script", "a", 0, false);

        var more = () => MachineRunAdmissions.Of(new MachineStep(rig.Started.Image, [.. rig.Started.Events, extra]), rig.Columns);
        var fewer = () => MachineRunAdmissions.Of(new MachineStep(rig.Started.Image, []), rig.Columns);

        more.Should().Throw<MachineKernelException>().Which.Code.Should().Be(MachineKernelRules.RunEndsAtStart);
        fewer.Should().Throw<MachineKernelException>().Which.Code.Should().Be(MachineKernelRules.RunEndsAtStart);
    }

    [Fact]
    public void An_admission_carries_the_image_an_initial_cursor_the_start_time_and_the_pinned_versions()
    {
        using var rig = KernelRig.Began(Chain());

        var admission = MachineRunAdmissions.Of(rig.Started, rig.Columns);

        admission.AdmittedAt.Should().Be(T);
        admission.HistoryCursorJson.Should().Be(MachineHistoryCursor.Initial.ToJson());
        MachineCanonical.Image(RunImageSerializer.Deserialize(admission.Image)).Should().Be(MachineCanonical.Image(rig.Started.Image));
        admission.PinnedVersions.Should().NotBeEmpty().And.BeEquivalentTo(rig.Started.Image.PinnedVersions);
    }

    private static void QueueTheStart(KernelRig rig) => rig.Store.StartScript = id =>
    {
        rig.Store.Replace(id, row => row with { State = MachineRunState.Queued });
        return new MachineRunDecision.Queued(rig.Store.Row(id));
    };
}
