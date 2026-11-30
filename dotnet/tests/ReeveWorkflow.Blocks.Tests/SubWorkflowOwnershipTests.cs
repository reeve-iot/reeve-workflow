using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Blocks.Tests;

/// <summary>The default <c>SubWorkflowBlock.AuthorizeAsync</c> refuses a callee the run's user may not reference.</summary>
public sealed class SubWorkflowOwnershipTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_callee_another_user_owns_is_refused_as_not_found_and_never_started()
    {
        var caller = Guid.NewGuid();
        var callee = new Workflow(Guid.NewGuid(), "theirs", null, Guid.NewGuid(), T0);
        var engine = Substitute.For<IWorkflowEngine>();

        var act = () => new SubWorkflowBlock().ExecuteAsync(
            new Dictionary<string, object?> { ["WorkflowId"] = callee.Id.ToString() },
            Context(caller, engine, callee), CancellationToken.None);

        (await act.Should().ThrowAsync<WorkflowNotFoundException>()).Which.Message.Should().Contain(callee.Id.ToString());
        await engine.DidNotReceiveWithAnyArgs().ExecuteAsync(default, default, default);
    }

    [Fact]
    public async Task A_callee_the_same_user_owns_is_started()
    {
        var caller = Guid.NewGuid();
        var callee = new Workflow(Guid.NewGuid(), "mine", null, caller, T0);
        var engine = Substitute.For<IWorkflowEngine>();
        engine.ExecuteAsync(default, default, default).ReturnsForAnyArgs(new Dictionary<string, object?>());

        await new SubWorkflowBlock().ExecuteAsync(
            new Dictionary<string, object?> { ["WorkflowId"] = callee.Id.ToString() },
            Context(caller, engine, callee), CancellationToken.None);

        await engine.ReceivedWithAnyArgs(1).ExecuteAsync(default, default, default);
    }

    [Fact]
    public async Task A_subclass_still_decides_for_itself()
    {
        var caller = Guid.NewGuid();
        var callee = new Workflow(Guid.NewGuid(), "theirs", null, Guid.NewGuid(), T0);
        var engine = Substitute.For<IWorkflowEngine>();
        engine.ExecuteAsync(default, default, default).ReturnsForAnyArgs(new Dictionary<string, object?>());

        await new PermitsEverything().ExecuteAsync(
            new Dictionary<string, object?> { ["WorkflowId"] = callee.Id.ToString() },
            Context(caller, engine, callee), CancellationToken.None);

        await engine.ReceivedWithAnyArgs(1).ExecuteAsync(default, default, default);
    }

    private sealed class PermitsEverything : SubWorkflowBlock
    {
        protected override Task AuthorizeAsync(Guid workflowId, WorkflowBlockContext context, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private static WorkflowBlockContext Context(Guid userId, IWorkflowEngine engine, Workflow callee)
    {
        var store = Substitute.For<IWorkflowStore>();
        store.LoadAsync(callee.Id, Arg.Any<CancellationToken>()).Returns(callee);
        var scope = Substitute.For<IWorkflowRunScope>();
        scope.Store.Returns(store);
        scope.Authorization.Returns(new OwnerOnly());
        var scopes = Substitute.For<IWorkflowRunScopeFactory>();
        scopes.CreateScope().Returns(scope);
        var services = new ServiceCollection().AddSingleton(engine).AddSingleton(scopes).BuildServiceProvider();
        return new WorkflowBlockContext
        {
            ExecutionId = Guid.NewGuid(),
            UserId = userId,
            Logger = NullLogger.Instance,
            Services = services,
            NodeId = "sub"
        };
    }

    private sealed class OwnerOnly : IWorkflowAuthorization
    {
        public Task<bool> HasCapabilityAsync(Guid principalId, string capability, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);
    }
}
