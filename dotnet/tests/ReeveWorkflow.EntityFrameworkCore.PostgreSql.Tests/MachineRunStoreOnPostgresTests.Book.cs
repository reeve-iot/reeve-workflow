using AwesomeAssertions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.EntityFrameworkCore.PostgreSql.Tests;

public sealed partial class MachineRunStoreOnPostgresTests
{
    [Theory]
    [InlineData(WorkflowMode.Single, 1)]
    [InlineData(WorkflowMode.Restart, 1)]
    [InlineData(WorkflowMode.Parallel, 2)]
    [InlineData(WorkflowMode.Queued, 2)]
    public async Task A_place_that_is_free_in_the_book_is_given_under_its_stamp_and_a_start_that_does_not_fit_replaces_the_stamp(WorkflowMode mode, int places)
    {
        var world = await WorldAsync($"book_mode_{mode}".ToLowerInvariant(), mode, concurrent: places, queued: 0);
        var book = await BookAsync(world);

        for (var place = 0; place < places; place++)
        {
            var granted = (await StartAsync(world, book)).Should().BeOfType<MachineRunDecision.Granted>().Subject;
            granted.Book!.Runs.Should().Equal([.. book.Runs, granted.Row]);
            granted.Row.Should().Be((await world.Store.FindAsync(granted.Row.ExecutionId))!.Row);
            book = granted.Book;
        }

        (await StampAsync(world)).Should().Be(book.Id);
        var last = await StartAsync(world, book);

        last.Should().Match(decision => decision is MachineRunDecision.Refused || decision is MachineRunDecision.RestartPending);
        last.Book!.Id.Should().NotBe(book.Id).And.Be(await StampAsync(world));
        last.Book.Runs.Should().Equal(await world.Store.ListUnfinishedAsync(world.WorkflowId));
        (await world.CountAsync("SELECT count(*) FROM automation.workflow_execution_logs")).Should().Be(places);
    }

    [Fact]
    public async Task A_book_that_still_lists_a_finished_run_does_not_keep_a_start_from_its_place()
    {
        var world = await WorldAsync("book_too_full", WorkflowMode.Single);
        var holder = (await StartAsync(world, await BookAsync(world))).Should().BeOfType<MachineRunDecision.Granted>().Subject;
        await CommitAsync(world, holder.Row.ExecutionId, holder.Row.Revision, Completed);

        var next = await StartAsync(world, holder.Book);

        var granted = next.Should().BeOfType<MachineRunDecision.Granted>().Subject;
        granted.Book!.Runs.Should().Equal(granted.Row);
    }

    [Fact]
    public async Task A_start_under_a_book_and_one_without_do_not_both_take_the_last_place()
    {
        var world = await WorldAsync("book_race_starts", WorkflowMode.Single);
        var book = await BookAsync(world);

        var decisions = await BlockedTogetherAsync(world, async () => await StartAsync(world, book), async () => await StartAsync(world, (MachineWorkflowBook?)null));

        decisions.OfType<MachineRunDecision.Granted>().Should().ContainSingle();
        decisions.OfType<MachineRunDecision.Refused>().Should().ContainSingle();
        (await world.Store.ListUnfinishedAsync(world.WorkflowId)).Should().ContainSingle();
    }

    [Fact]
    public async Task A_start_under_a_book_and_a_wake_do_not_both_take_the_last_place()
    {
        var world = await WorldAsync("book_race_wake", WorkflowMode.Single);
        var parked = await ParkedOnTriggerAsync(world, "k");
        var book = await BookAsync(world);
        MachineRunCommitResult? woken = null;

        var decisions = await BlockedTogetherAsync(
            world, async () => await StartAsync(world, book),
            async () =>
            {
                woken = await world.Store.CommitAsync(new MachineRunCommit(parked, [2], Walking, null, Now));
                return null;
            });

        (woken!, decisions[0]!).Should().Match<(MachineRunCommitResult, MachineRunDecision)>(outcome =>
            (outcome.Item1 is MachineRunCommitResult.Committed && outcome.Item2 is MachineRunDecision.Refused)
            || (outcome.Item1 is MachineRunCommitResult.PlaceTaken && outcome.Item2 is MachineRunDecision.Granted));
        (await world.Store.ListUnfinishedAsync(world.WorkflowId)).Count(row => row.State == MachineRunState.Running).Should().Be(1);
    }

    [Theory]
    [InlineData(WorkflowMode.Single)]
    [InlineData(WorkflowMode.Queued)]
    public async Task A_wake_makes_the_book_from_before_it_out_of_date(WorkflowMode mode)
    {
        var world = await WorldAsync($"book_wake_{mode}".ToLowerInvariant(), mode, queued: 0);
        var parked = await ParkedOnTriggerAsync(world, "k");
        var book = await BookAsync(world);
        (await world.Store.CommitAsync(new MachineRunCommit(parked, [2], Walking, null, Now))).Should().BeOfType<MachineRunCommitResult.Committed>();

        var next = await StartAsync(world, book);

        book.Runs.Should().BeEmpty();
        next.Should().BeOfType<MachineRunDecision.Refused>();
    }

    [Fact]
    public async Task Settings_changed_after_the_book_was_answered_decide_the_next_start()
    {
        var world = await WorldAsync("book_settings", WorkflowMode.Parallel, concurrent: 3, queued: 5);
        var first = await StartAsync(world, await BookAsync(world));

        await world.ExecuteAsync("UPDATE automation.workflows SET max_concurrent_runs = 1");
        var lowered = await StartAsync(world, first.Book);
        await world.ExecuteAsync($"UPDATE automation.workflows SET mode = {(int)WorkflowMode.Queued}");
        var queued = await StartAsync(world, lowered.Book! with { Settings = first.Book!.Settings });

        lowered.Should().BeOfType<MachineRunDecision.Refused>();
        lowered.Book!.Settings.MaxConcurrentRuns.Should().Be(1);
        queued.Should().BeOfType<MachineRunDecision.Queued>();
    }

    [Fact]
    public async Task A_run_that_is_stored_already_is_refused_by_name_under_a_book()
    {
        var world = await WorldAsync("book_twice", WorkflowMode.Parallel, concurrent: 3);
        var admission = Admission(world);
        var first = await world.Store.StartAsync(admission, Now, world.Opening, await BookAsync(world), CancellationToken.None);

        var again = () => world.Store.StartAsync(admission, Now, world.Opening, first.Book, CancellationToken.None);

        (await again.Should().ThrowAsync<MachineRunStoreException>()).Which.Code.Should().Be(MachineRunStoreRules.RunExists);
        (await world.Store.ListUnfinishedAsync(world.WorkflowId)).Should().ContainSingle();
    }

    [Fact]
    public async Task A_start_under_a_book_that_meets_the_deletion_of_its_workflow_waits_for_it_and_finds_the_workflow_missing()
    {
        var world = await WorldAsync("book_delete", WorkflowMode.Single);
        var book = await BookAsync(world);
        await using var deletion = await HeldLock.TakeAsync(world.ConnectionString, $"DELETE FROM automation.workflows WHERE id = '{world.WorkflowId}'");

        var start = Task.Run(() => StartAsync(world, book));
        await WaitUntilBlockedAsync(world.ConnectionString, 1);
        await deletion.ReleaseAsync();

        var refused = () => start;
        (await refused.Should().ThrowAsync<MachineRunStoreException>()).Which.Code.Should().Be(MachineRunStoreRules.WorkflowMissing);
    }

    [Fact]
    public async Task The_start_after_one_whose_commit_lost_its_answer_sees_the_run_it_stored()
    {
        var lost = new LostCommitAnswer();
        var world = await WorldAsync("book_unconfirmed", WorkflowMode.Single, interceptor: lost);
        var book = await BookAsync(world);
        lost.Armed = true;
        var start = () => StartAsync(world, book);
        (await start.Should().ThrowAsync<MachineRunStoreException>()).Which.Code.Should().Be(MachineRunStoreRules.StartUnconfirmed);

        var next = await StartAsync(world, (MachineWorkflowBook?)null);

        next.Should().BeOfType<MachineRunDecision.Refused>();
        next.Book!.Runs.Should().ContainSingle();
    }

    private static Task<MachineRunDecision> StartAsync(World world, MachineWorkflowBook? book) =>
        world.Store.StartAsync(Admission(world), Now, world.Opening, book, CancellationToken.None);

    private static async Task<MachineWorkflowBook> BookAsync(World world) =>
        (await world.Store.PromoteAsync(world.WorkflowId, Now, world.Opening)).Book!;

    private static async Task<Guid> StampAsync(World world) =>
        Guid.Parse((await ScalarAsync(world.ConnectionString, $"SELECT book FROM automation.machine_run_budgets WHERE workflow_id = '{world.WorkflowId}'"))!);

    private static async Task<IReadOnlyList<MachineRunDecision?>> BlockedTogetherAsync(World world, params Func<Task<MachineRunDecision?>>[] calls)
    {
        await using var held = await HeldLock.TakeAsync(world.ConnectionString, BudgetLockSql(world.WorkflowId));
        var running = calls.Select(call => Task.Run(call)).ToList();
        await WaitUntilBlockedAsync(world.ConnectionString, calls.Length);
        await held.ReleaseAsync();
        return await Task.WhenAll(running);
    }
}
