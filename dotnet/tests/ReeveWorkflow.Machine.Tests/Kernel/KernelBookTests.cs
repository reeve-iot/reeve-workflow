using AwesomeAssertions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Kernel;
using static ReeveWorkflow.Machine.Tests.Kernel.KernelWorlds;

namespace ReeveWorkflow.Machine.Tests.Kernel;

public sealed class KernelBookTests
{
    private static readonly MachineRunBudgetSettings Settings = new(WorkflowMode.Parallel, 5, 5, WorkflowOverflowBehavior.Drop);

    [Fact]
    public async Task A_start_hands_the_store_the_book_the_last_answer_carried()
    {
        using var rig = Rig();
        var kernel = rig.Workflow;

        await StartAsync(rig, kernel);
        await StartAsync(rig, kernel);

        rig.Store.Books.Should().HaveCount(2);
        rig.Store.Books[0].Should().BeNull();
        rig.Store.Books[1]!.Runs.Should().ContainSingle();
    }

    [Fact]
    public async Task The_release_of_a_known_run_that_nobody_waits_for_asks_the_store_nothing_and_leaves_the_book_without_it()
    {
        using var rig = Rig();
        var kernel = rig.Workflow;
        var ended = (await StartAsync(rig, kernel)).Run.Single();
        var walking = (await StartAsync(rig, kernel)).Run.Single();
        rig.Store.Calls.Clear();

        var actions = await kernel.ReleasedAsync(ended.ExecutionId, ended.Revision + 1, CancellationToken.None);

        rig.Store.Calls.Should().BeEmpty();
        actions.Run.Should().BeEmpty();
        actions.Backstop.Should().BeTrue();
        await StartAsync(rig, kernel);
        rig.Store.Books[^1]!.Runs.Should().Equal(walking);
    }

    [Fact]
    public async Task The_late_release_of_an_earlier_park_leaves_a_run_that_took_a_place_again_in_the_book()
    {
        using var rig = Rig();
        var kernel = rig.Workflow;
        var woken = (await StartAsync(rig, kernel)).Run.Single();

        await kernel.ReleasedAsync(woken.ExecutionId, woken.Revision - 1, CancellationToken.None);

        await StartAsync(rig, kernel);
        rig.Store.Books[^1]!.Runs.Should().Equal(woken);
    }

    [Theory]
    [InlineData(MachineRunState.Queued)]
    [InlineData(MachineRunState.RestartPending)]
    public async Task A_release_while_a_run_waits_promotes(MachineRunState waiting)
    {
        using var rig = Rig();
        var kernel = rig.Workflow;
        var ended = (await StartAsync(rig, kernel)).Run.Single();
        rig.Store.BookScript = (_, _) => Task.FromResult<MachineWorkflowBook?>(
            new MachineWorkflowBook(Guid.NewGuid(), Settings, [ended, ended with { ExecutionId = Guid.NewGuid(), State = waiting }]));
        await StartAsync(rig, kernel);
        rig.Store.Calls.Clear();

        await kernel.ReleasedAsync(ended.ExecutionId, ended.Revision + 1, CancellationToken.None);

        rig.Store.Calls.Should().StartWith("promote");
    }

    [Fact]
    public async Task The_release_of_a_run_the_book_does_not_know_promotes_and_keeps_the_book_of_that_answer()
    {
        using var rig = Rig();
        var kernel = rig.Workflow;
        var known = (await StartAsync(rig, kernel)).Run.Single();
        var fresh = new MachineWorkflowBook(Guid.NewGuid(), Settings, [known]);
        rig.Store.PromoteScript = () => new MachineRunPromotion([], []) { Book = fresh };
        rig.Store.Calls.Clear();

        await kernel.ReleasedAsync(Guid.NewGuid(), 1, CancellationToken.None);

        rig.Store.Calls.Should().Equal("promote");
        await StartAsync(rig, kernel);
        rig.Store.Books[^1].Should().BeSameAs(fresh);
    }

    [Fact]
    public async Task A_start_that_throws_leaves_the_next_one_without_a_book()
    {
        using var rig = Rig();
        var kernel = rig.Workflow;
        await StartAsync(rig, kernel);
        rig.Store.StartFault = new MachineRunStoreException(MachineRunStoreRules.StartUnconfirmed, "the answer was lost");
        await kernel.Invoking(starting => StartAsync(rig, starting)).Should().ThrowAsync<MachineRunStoreException>();
        rig.Store.StartFault = null;

        await StartAsync(rig, kernel);

        rig.Store.Books[^1].Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Of_two_starts_at_once_one_has_the_book_and_none_is_kept_whichever_answers_last(bool firstAnswersFirst)
    {
        using var rig = Rig();
        var kernel = rig.Workflow;
        var holder = (await StartAsync(rig, kernel)).Run.Single();
        var answered = rig.Store.BookScript!;
        var held = new List<TaskCompletionSource>();
        rig.Store.BookScript = async (book, decision) =>
        {
            var gate = new TaskCompletionSource();
            held.Add(gate);
            await gate.Task;
            return await answered(book, decision);
        };

        var starts = new[] { StartAsync(rig, kernel), StartAsync(rig, kernel) };
        foreach (var at in firstAnswersFirst ? new[] { 0, 1 } : [1, 0])
        {
            held[at].SetResult();
            await starts[at];
        }

        rig.Store.Calls.Clear();
        await kernel.ReleasedAsync(holder.ExecutionId, holder.Revision + 1, CancellationToken.None);

        rig.Store.Books[1].Should().NotBeNull();
        rig.Store.Books[2].Should().BeNull();
        rig.Store.Calls.Should().StartWith("promote", "either answer may miss what the other start stored");
    }

    [Fact]
    public async Task After_two_starts_at_once_the_next_one_has_no_book_and_the_one_after_it_has_one_again()
    {
        using var rig = Rig();
        var kernel = rig.Workflow;
        var answered = rig.Store.BookScript!;
        var gate = new TaskCompletionSource();
        rig.Store.BookScript = async (book, decision) =>
        {
            await gate.Task;
            return await answered(book, decision);
        };
        var starts = new[] { StartAsync(rig, kernel), StartAsync(rig, kernel) };
        gate.SetResult();
        await Task.WhenAll(starts);

        await StartAsync(rig, kernel);
        await StartAsync(rig, kernel);

        rig.Store.Books[2].Should().BeNull();
        rig.Store.Books[3].Should().NotBeNull();
    }

    [Fact]
    public async Task A_start_that_waits_is_answered_from_the_book_and_names_the_runs_to_run_and_to_cancel()
    {
        using var rig = Rig();
        var kernel = rig.Workflow;
        var holder = (await StartAsync(rig, kernel)).Run.Single();
        rig.Store.StartScript = id => new MachineRunDecision.RestartPending(rig.Store.Row(id) with { State = MachineRunState.RestartPending }, [holder.ExecutionId], []);
        rig.Store.Calls.Clear();

        var actions = await StartAsync(rig, kernel);

        rig.Store.Calls.Should().ContainSingle().Which.Should().StartWith("start:");
        actions.Run.Should().Equal(holder);
        actions.Cancel.Should().Equal(holder.ExecutionId);
    }

    [Fact]
    public async Task A_store_that_keeps_no_book_has_every_release_reconcile()
    {
        using var rig = KernelRig.Began(Chain());
        var kernel = rig.Workflow;
        var ended = (await StartAsync(rig, kernel)).Run.Single();
        rig.Store.Calls.Clear();

        await kernel.ReleasedAsync(ended.ExecutionId, ended.Revision + 1, CancellationToken.None);

        rig.Store.Calls.Should().Equal("promote", "list");
    }

    private static KernelRig Rig()
    {
        var rig = KernelRig.Began(Chain());
        rig.Store.BookScript = (book, decision) => Task.FromResult<MachineWorkflowBook?>(
            (book ?? new MachineWorkflowBook(Guid.NewGuid(), Settings, [])).With(decision switch
            {
                MachineRunDecision.Granted granted => granted.Row,
                MachineRunDecision.RestartPending pending => pending.Row,
                _ => throw new InvalidOperationException("The script answers a grant or a pending restart."),
            }));
        return rig;
    }

    private static Task<MachineWorkflowActions> StartAsync(KernelRig rig, MachineWorkflowKernel kernel) =>
        kernel.StartAsync(MachineRunAdmissions.Of(rig.Started, rig.Columns) with { ExecutionId = Guid.NewGuid() }, CancellationToken.None);
}
