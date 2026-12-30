using AwesomeAssertions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Kernel;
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
        actions.Audit.Should().Equal(new MachineWorkflowAudit.Granted(row, MachineRunState.Admitted));
        actions.Cancel.Should().BeEmpty();
        actions.Failures.Should().BeEmpty();
        actions.Backstop.Should().BeTrue();
        rig.Store.PinsOf(rig.ExecutionId).Should().BeEquivalentTo(rig.Started.Image.PinnedVersions);
        rig.Store.Calls.Should().Equal($"decide:{rig.ExecutionId}");
    }

    [Fact]
    public async Task A_refused_start_answers_the_refusal_and_no_run()
    {
        using var rig = KernelRig.Began(Chain());
        rig.Store.DecideScript = id => new MachineRunDecision.Refused(rig.Store.Row(id), MachineRunRefusal.Dropped, "queue_full");

        var actions = await rig.StartAsync();

        actions.Audit.Should().ContainSingle().Which.Should().BeOfType<MachineWorkflowAudit.Refused>().Which.Reason.Should().Be("queue_full");
        actions.Run.Should().BeEmpty();
        rig.Store.Calls.Should().Equal($"decide:{rig.ExecutionId}");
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
        rig.Store.Calls.Should().Equal($"decide:{rig.ExecutionId}", "promote", "list");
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
        rig.Store.AdmitFault = refusal;

        var start = () => rig.StartAsync();

        (await start.Should().ThrowAsync<MachineRunStoreException>()).Which.Should().BeSameAs(refusal);
        (await rig.Store.ListUnfinishedAsync(null)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_store_that_loses_the_answer_of_an_admission_says_the_run_may_be_stored()
    {
        using var rig = KernelRig.Began(Chain());
        var fault = new IOException("the connection was lost");
        rig.Store.AdmitFault = fault;

        var start = () => rig.StartAsync();

        var unconfirmed = (await start.Should().ThrowAsync<MachineRunStoreException>()).Which;
        unconfirmed.Code.Should().Be(MachineRunStoreRules.StartUnconfirmed);
        unconfirmed.InnerException.Should().BeSameAs(fault);
    }

    [Fact]
    public async Task A_store_that_admits_a_start_and_fails_to_decide_it_says_the_run_may_be_stored_and_a_reconcile_decides_it()
    {
        using var rig = KernelRig.Began(Chain());
        var fault = new InvalidOperationException("no connection");
        rig.Store.DecideScript = _ => throw fault;

        var start = () => rig.StartAsync();

        var unconfirmed = (await start.Should().ThrowAsync<MachineRunStoreException>()).Which;
        unconfirmed.Code.Should().Be(MachineRunStoreRules.StartUnconfirmed);
        unconfirmed.InnerException.Should().BeSameAs(fault);
        rig.Store.DecideScript = null;
        (await rig.Workflow.ReconcileAsync(CancellationToken.None)).Run.Select(row => row.ExecutionId).Should().Equal(rig.ExecutionId);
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

        var admission = () => MachineRunAdmissions.Of(new MachineStep(rig.Started.Image, []), rig.Columns);

        admission.Should().Throw<MachineKernelException>().Which.Code.Should().Be(MachineKernelRules.RunEndsAtStart);
    }

    private static void QueueTheStart(KernelRig rig) => rig.Store.DecideScript = id =>
    {
        rig.Store.Replace(id, row => row with { State = MachineRunState.Queued });
        return new MachineRunDecision.Queued(rig.Store.Row(id));
    };
}
