using AwesomeAssertions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests;

public class MachineOneXJournalTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static WorkflowExecutionLog NewRun() =>
        new(Guid.NewGuid(), null, Guid.NewGuid(), Guid.NewGuid(), null, WorkflowExecutionStatus.Running, Start);

    [Fact]
    public async Task A_reader_in_another_scope_sees_a_run_as_it_was_last_saved()
    {
        var journal = new MachineOneXJournal();
        var owner = journal.CreateScope();
        var run = NewRun();
        await owner.OpenRunAsync(run, default);

        run.Complete(WorkflowExecutionStatus.Succeeded, Start.AddSeconds(1), null, "{}");

        var beforeSave = await journal.CreateScope().LoadRunAsync(run.Id, default);
        beforeSave!.Status.Should().Be(WorkflowExecutionStatus.Running);

        run.RecordResultForParent("{\"answer\":1}");
        await owner.SaveRunAsync(default);

        var afterSave = await journal.CreateScope().LoadRunAsync(run.Id, default);
        afterSave!.Status.Should().Be(WorkflowExecutionStatus.Succeeded);
        afterSave.ResultOutputsJson.Should().Be("{\"answer\":1}");
        journal.Opened.Single().Status.Should().Be(WorkflowExecutionStatus.Succeeded);
    }

    [Fact]
    public async Task A_run_loaded_and_ended_in_a_scope_becomes_visible_at_its_save()
    {
        var journal = new MachineOneXJournal();
        var run = NewRun();
        await journal.CreateScope().OpenRunAsync(run, default);

        var resuming = journal.CreateScope();
        var loaded = (await resuming.LoadRunAsync(run.Id, default))!;
        (await resuming.LoadRunAsync(run.Id, default)).Should().BeSameAs(loaded);
        loaded.Complete(WorkflowExecutionStatus.Failed, Start.AddSeconds(1), "stopped");

        (await journal.CreateScope().LoadRunAsync(run.Id, default))!.Status.Should().Be(WorkflowExecutionStatus.Running);

        await resuming.SaveRunDetailsAsync(run.Id, true, [], [], default);

        var seen = (await journal.CreateScope().LoadRunAsync(run.Id, default))!;
        seen.Status.Should().Be(WorkflowExecutionStatus.Failed);
        seen.ErrorMessage.Should().Be("stopped");
    }

    [Fact]
    public async Task A_scope_that_only_read_a_run_does_not_write_its_stale_copy_back()
    {
        var journal = new MachineOneXJournal();
        var run = NewRun();
        var owner = journal.CreateScope();
        await owner.OpenRunAsync(run, default);

        var reader = journal.CreateScope();
        await reader.LoadRunAsync(run.Id, default);
        run.Complete(WorkflowExecutionStatus.Succeeded, Start.AddSeconds(1));
        await owner.SaveRunAsync(default);

        await reader.SaveRunAsync(default);

        journal.Opened.Single().Status.Should().Be(WorkflowExecutionStatus.Succeeded);
    }
}
