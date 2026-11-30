using AwesomeAssertions;
using ReeveWorkflow.Core.Model;
using static ReeveWorkflow.Debug.Tests.DebugWorld;

namespace ReeveWorkflow.Debug.Tests;

/// <summary>A debug session is reached only by its owner through <see cref="IWorkflowDebugSessionService.ForOwner"/>, and is
/// bound only to a run of the workflow it was created for.</summary>
public sealed class DebugSessionOwnershipTests
{
    [Fact]
    public async Task A_session_is_not_bound_to_a_run_of_another_workflow()
    {
        await using var world = await DebugWorld.CreateAsync();
        var replica = world.AddReplica("one");
        var session = await world.SessionAsync(replica, WorkflowDebugSessionStatus.Idle);
        var foreignRun = await world.ForeignRunAsync();

        var bind = () => replica.Service.BindToExecutionAsync(session.Id, foreignRun);

        await bind.Should().ThrowAsync<InvalidOperationException>().WithMessage("*another workflow*");
        (await session.StatusAsync()).Should().Be(WorkflowDebugSessionStatus.Idle, "the session was left as it was");
        replica.Service.GetHookForExecution(foreignRun).Should().BeNull("nothing watches the other workflow's run");
    }

    [Fact]
    public async Task A_session_is_bound_to_a_run_of_its_own_workflow()
    {
        await using var world = await DebugWorld.CreateAsync();
        var replica = world.AddReplica("one");

        var session = await world.SessionAsync(replica, WorkflowDebugSessionStatus.Bound);

        (await session.StatusAsync()).Should().Be(WorkflowDebugSessionStatus.Bound);
    }

    [Fact]
    public async Task Another_user_reaches_a_session_as_if_it_did_not_exist()
    {
        await using var world = await DebugWorld.CreateAsync();
        var replica = world.AddReplica("one");
        var session = await world.SessionAsync(replica, WorkflowDebugSessionStatus.Running);
        var owner = (await replica.Service.GetAsync(session.Id))!.OwnerUserId;
        var stranger = replica.Service.ForOwner(Guid.NewGuid());

        (await stranger.GetAsync(session.Id)).Should().BeNull();
        (await stranger.GetSnapshotsAsync(session.Id)).Should().BeEmpty();
        (await stranger.SetBreakpointsAsync(session.Id, ["n1"])).Should().BeFalse();
        (await stranger.StepAsync(session.Id)).Outcome.Should().Be(WorkflowDebugCommandOutcome.NotFound);
        (await stranger.ResumeAsync(session.Id)).Outcome.Should().Be(WorkflowDebugCommandOutcome.NotFound);
        (await stranger.KillAsync(session.Id)).Outcome.Should().Be(WorkflowDebugCommandOutcome.NotFound);
        (await stranger.DeleteAsync(session.Id, force: true)).Outcome.Should().Be(WorkflowDebugCommandOutcome.NotFound);

        (await session.StatusAsync()).Should().Be(WorkflowDebugSessionStatus.Running, "nothing a stranger sent reached the session");
        replica.Audit.Kinds.Should().BeEmpty();

        var mine = replica.Service.ForOwner(owner);
        (await mine.GetAsync(session.Id)).Should().NotBeNull();
        (await mine.KillAsync(session.Id)).Outcome.Should().Be(WorkflowDebugCommandOutcome.Applied);
        await session.Run!.Walk.WaitAsync(Patience);
    }
}
