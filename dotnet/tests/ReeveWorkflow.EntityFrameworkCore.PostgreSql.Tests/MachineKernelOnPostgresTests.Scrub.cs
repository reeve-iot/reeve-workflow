using System.Text;
using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.History;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Kernel;

namespace ReeveWorkflow.EntityFrameworkCore.PostgreSql.Tests;

public sealed partial class MachineKernelOnPostgresTests
{
    private const string NameSentinel = "sentinel-parameter";

    [Fact]
    public async Task A_completed_run_past_the_value_retention_keeps_its_identity_and_ending_and_no_value()
    {
        var world = await WorldAsync("scrub_completed", WorkflowMode.Parallel, waits: false);
        var id = await CompletedRunAsync(world);
        var before = await StoredAsync(world, id);
        var original = RunImageSerializer.Deserialize(before.Image);
        original.Trigger.Should().NotBeNull();
        original.LiveValues.Should().NotBeEmpty();
        Encoding.UTF8.GetString(before.Image).Should().Contain(NameSentinel).And.Contain($"c(b(a({NameSentinel})))");

        world.Clock.Advance(TimeSpan.FromDays(2));
        await SweepAsync(world);

        var after = await StoredAsync(world, id);
        after.Scrubbed.Should().BeTrue();
        after.Revision.Should().Be(before.Revision);
        after.UpdatedAt.Should().Be(before.UpdatedAt);
        Encoding.UTF8.GetString(after.Image).Should().NotContain(NameSentinel);
        var scrubbed = RunImageSerializer.Deserialize(after.Image);
        scrubbed.Parameters.Should().BeEmpty();
        scrubbed.Trigger.Should().BeNull();
        scrubbed.LiveValues.Should().BeEmpty();
        scrubbed.Pending.Should().Be(new RunImageNotPending());
        scrubbed.ExecutionId.Should().Be(id);
        scrubbed.UserId.Should().Be(original.UserId);
        scrubbed.WorkflowId.Should().Be(original.WorkflowId);
        scrubbed.RootVersionId.Should().Be(original.RootVersionId);
        scrubbed.PinnedVersions.Should().Equal(original.PinnedVersions);
        scrubbed.ProgramFingerprint.Should().Be(original.ProgramFingerprint);
        scrubbed.Clock.Should().Be(original.Clock);
        scrubbed.Ip.Should().Be(original.Ip);
        scrubbed.Ending.Should().Be(new RunImageEnding(RunImageEndingKind.Completed));
    }

    [Fact]
    public async Task A_failed_run_past_the_value_retention_keeps_its_failure_with_the_message_cut()
    {
        var world = await WorldAsync("scrub_failed", WorkflowMode.Parallel, waits: true);
        world.RunName = NameSentinel;
        var id = await world.AdmitAsync();
        await world.Workflow.ReconcileAsync(CancellationToken.None);
        var refusal = new string('x', 3000);
        world.DeliveryFault = new MachineStepException("machine_wait_block_changed", refusal);
        using var kernel = world.NewKernel(id);
        await kernel.ActivateAsync(CancellationToken.None);
        await SettleAsync(kernel);
        kernel.Deliver(new MachineRunDelivery("k", (await world.Store.FindAsync(id))!.Row.WaitSequence));
        await SettleAsync(kernel);
        var original = RunImageSerializer.Deserialize((await StoredAsync(world, id)).Image);
        original.Ending!.Failure!.Message.Should().HaveLength(3000);

        world.Clock.Advance(TimeSpan.FromDays(2));
        await SweepAsync(world);

        var scrubbed = RunImageSerializer.Deserialize((await StoredAsync(world, id)).Image);
        scrubbed.Parameters.Should().BeEmpty();
        scrubbed.Ending.Should().Be(original.Ending with { Failure = original.Ending.Failure with { Message = refusal[..2000] } });
    }

    [Fact]
    public async Task A_run_cancelled_before_it_was_granted_is_scrubbed_and_stays_without_an_ending()
    {
        var world = await WorldAsync("scrub_cancelled", WorkflowMode.Queued, waits: false);
        world.RunName = NameSentinel;
        await world.StartAsync();
        var queued = (await world.StartAsync()).Audit.OfType<MachineWorkflowAudit.Queued>().Single().Row.ExecutionId;
        (await world.Store.CancelPendingAsync(queued, world.Clock.GetUtcNow())).Should().BeOfType<MachineRunCancellation.Cancelled>();

        world.Clock.Advance(TimeSpan.FromDays(2));
        await SweepAsync(world);

        var after = await StoredAsync(world, queued);
        after.Scrubbed.Should().BeTrue();
        var scrubbed = RunImageSerializer.Deserialize(after.Image);
        scrubbed.Parameters.Should().BeEmpty();
        scrubbed.Ending.Should().BeNull();
    }

    [Fact]
    public async Task A_run_that_ended_inside_the_value_retention_is_not_touched()
    {
        var world = await WorldAsync("scrub_recent", WorkflowMode.Parallel, waits: false);
        var id = await CompletedRunAsync(world);
        var before = await StoredAsync(world, id);

        world.Clock.Advance(TimeSpan.FromHours(23));
        await SweepAsync(world);

        var after = await StoredAsync(world, id);
        after.Scrubbed.Should().BeFalse();
        after.Version.Should().Be(before.Version);
    }

    [Fact]
    public async Task A_parked_run_keeps_its_values_however_old_and_the_value_retention_counts_from_when_it_finished()
    {
        var world = await WorldAsync("scrub_unfinished", WorkflowMode.Queued, waits: true);
        world.RunName = NameSentinel;
        var parked = await world.AdmitAsync();
        await world.Workflow.ReconcileAsync(CancellationToken.None);
        using var kernel = world.NewKernel(parked);
        await kernel.ActivateAsync(CancellationToken.None);
        (await SettleAsync(kernel)).Should().BeOfType<MachineRunStep.Idle>();
        var parkedBefore = await StoredAsync(world, parked);

        world.Clock.Advance(TimeSpan.FromDays(400));
        await SweepAsync(world);

        var parkedAfter = await StoredAsync(world, parked);
        parkedAfter.Scrubbed.Should().BeFalse();
        parkedAfter.Version.Should().Be(parkedBefore.Version);
        kernel.Deliver(new MachineRunDelivery("k", (await world.Store.FindAsync(parked))!.Row.WaitSequence));
        (await SettleAsync(kernel)).Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Completed);

        world.Clock.Advance(TimeSpan.FromHours(23));
        await SweepAsync(world);
        var insideTheWindow = await StoredAsync(world, parked);
        world.Clock.Advance(TimeSpan.FromHours(2));
        await SweepAsync(world);

        insideTheWindow.Scrubbed.Should().BeFalse();
        Encoding.UTF8.GetString(insideTheWindow.Image).Should().Contain(NameSentinel);
        RunImageSerializer.Deserialize(insideTheWindow.Image).LiveValues.Should().NotBeEmpty();
        var past = await StoredAsync(world, parked);
        past.Scrubbed.Should().BeTrue();
        Encoding.UTF8.GetString(past.Image).Should().NotContain(NameSentinel);
    }

    [Fact]
    public async Task A_queued_run_keeps_its_values_however_old()
    {
        var world = await WorldAsync("scrub_queued", WorkflowMode.Queued, waits: false);
        await world.StartAsync();
        var queued = (await world.StartAsync()).Audit.OfType<MachineWorkflowAudit.Queued>().Single().Row.ExecutionId;
        var before = await StoredAsync(world, queued);

        world.Clock.Advance(TimeSpan.FromDays(400));
        await SweepAsync(world);

        var after = await StoredAsync(world, queued);
        after.Scrubbed.Should().BeFalse();
        after.Version.Should().Be(before.Version);
    }

    [Fact]
    public async Task A_second_sweep_does_not_write_a_scrubbed_run_again()
    {
        var world = await WorldAsync("scrub_twice", WorkflowMode.Parallel, waits: false);
        var id = await CompletedRunAsync(world);
        world.Clock.Advance(TimeSpan.FromDays(2));
        await SweepAsync(world);
        var first = await StoredAsync(world, id);

        await SweepAsync(world);

        first.Scrubbed.Should().BeTrue();
        (await StoredAsync(world, id)).Version.Should().Be(first.Version);
    }

    [Fact]
    public async Task A_sweep_scrubs_no_more_than_its_ceiling_and_the_next_one_takes_the_rest()
    {
        var world = await WorldAsync("scrub_ceiling", WorkflowMode.Parallel, waits: false);
        await CopiesAsync(world, await CompletedRunAsync(world), 59);
        world.Clock.Advance(TimeSpan.FromDays(2));
        var limited = new WorkflowExecutionHistoryRetentionOptions { DeleteBatchSize = 50, MaxDeletesPerSweep = 50 };

        await SweepAsync(world, limited);
        var afterOne = await ScrubbedCountAsync(world);
        await SweepAsync(world, limited);

        afterOne.Should().Be(50);
        (await ScrubbedCountAsync(world)).Should().Be(60);
    }

    [Fact]
    public async Task A_sweep_stops_scrubbing_once_its_time_is_spent()
    {
        var world = await WorldAsync("scrub_budget", WorkflowMode.Parallel, waits: false);
        await CopiesAsync(world, await CompletedRunAsync(world), 59);
        world.Clock.Advance(TimeSpan.FromDays(2));

        await HistoryRetentionTests
            .Sweeper(world.Services, new WorkflowExecutionHistoryRetentionOptions { MaxSweepSeconds = 1 }, new SteppingClock(world.Clock, TimeSpan.FromMilliseconds(400)))
            .SweepUnderLeaderAsync(CancellationToken.None);

        (await ScrubbedCountAsync(world)).Should().Be(2, "each look at the stopwatch reads 400 ms on, and the budget is one second");
    }

    [Fact]
    public async Task A_value_retention_below_a_day_is_taken_as_a_day()
    {
        var world = await WorldAsync("scrub_floor", WorkflowMode.Parallel, waits: false);
        var id = await CompletedRunAsync(world);
        var none = new WorkflowExecutionHistoryRetentionOptions { ValueRetentionDays = 0 };

        world.Clock.Advance(TimeSpan.FromHours(23));
        await SweepAsync(world, none);
        var withinADay = (await StoredAsync(world, id)).Scrubbed;
        world.Clock.Advance(TimeSpan.FromHours(2));
        await SweepAsync(world, none);

        withinADay.Should().BeFalse();
        (await StoredAsync(world, id)).Scrubbed.Should().BeTrue();
    }

    [Fact]
    public async Task A_value_retention_above_the_history_retention_is_taken_as_the_history_retention()
    {
        var world = await WorldAsync("scrub_above", WorkflowMode.Parallel, waits: false);
        await CopiesAsync(world, await CompletedRunAsync(world), 59);
        world.Clock.Advance(TimeSpan.FromDays(4));

        await SweepAsync(world, new WorkflowExecutionHistoryRetentionOptions
        {
            RetentionDays = 3,
            ValueRetentionDays = 30,
            DeleteBatchSize = 50,
            MaxDeletesPerSweep = 50,
        });

        (await ScrubbedCountAsync(world)).Should().Be(10, "the ten runs the delete left behind are past the three days");
    }

    [Fact]
    public async Task A_finished_image_that_does_not_read_is_kept_flagged_and_named_once_while_the_others_are_scrubbed()
    {
        var world = await WorldAsync("scrub_unreadable", WorkflowMode.Parallel, waits: false);
        var broken = await CompletedRunAsync(world);
        await ExecuteAsync(world.ConnectionString, $"UPDATE automation.machine_runs SET image = '\\x7b'::bytea WHERE execution_id = '{broken}'");
        world.Clock.Advance(TimeSpan.FromMinutes(1));
        var sound = await CompletedRunAsync(world);
        world.Clock.Advance(TimeSpan.FromDays(2));
        var log = new RecordingLogger();

        await SweepAsync(world, logger: log);
        await SweepAsync(world, logger: log);

        var kept = await StoredAsync(world, broken);
        kept.Image.Should().Equal((byte)'{');
        kept.Scrubbed.Should().BeTrue();
        (await StoredAsync(world, sound)).Scrubbed.Should().BeTrue();
        log.Warnings.Should().ContainSingle().Which.Should().Contain(broken.ToString());
    }

    [Fact]
    public async Task A_batch_of_images_that_do_not_read_does_not_stop_the_sweep()
    {
        var world = await WorldAsync("scrub_all_unreadable", WorkflowMode.Parallel, waits: false);
        var broken = await CompletedRunAsync(world);
        await ExecuteAsync(world.ConnectionString, $"UPDATE automation.machine_runs SET image = '\\x7b'::bytea WHERE execution_id = '{broken}'");
        await CopiesAsync(world, broken, 49);
        world.Clock.Advance(TimeSpan.FromMinutes(1));
        var sound = await CompletedRunAsync(world);
        world.Clock.Advance(TimeSpan.FromDays(2));

        await SweepAsync(world, new WorkflowExecutionHistoryRetentionOptions { DeleteBatchSize = 50 });

        (await StoredAsync(world, sound)).Scrubbed.Should().BeTrue();
        (await ScrubbedCountAsync(world)).Should().Be(51);
    }

    [Fact]
    public async Task A_scrub_backlog_brings_the_service_back_after_the_sweep_budget_instead_of_the_interval()
    {
        var world = await WorldAsync("scrub_pause", WorkflowMode.Parallel, waits: false);
        await CopiesAsync(world, await CompletedRunAsync(world), 59);
        var clock = new PauseRecordingClock(world.Clock.GetUtcNow().AddDays(2));
        var sweeper = HistoryRetentionTests.Sweeper(world.Services, new WorkflowExecutionHistoryRetentionOptions
        {
            MaxSweepSeconds = 1,
            DeleteBatchSize = 50,
            MaxDeletesPerSweep = 50,
            SweepIntervalHours = 168,
        }, clock);

        await sweeper.StartAsync(CancellationToken.None);
        try
        {
            var afterBacklog = await clock.NextPauseAsync();
            clock.Advance(afterBacklog);
            var afterTheRest = await clock.NextPauseAsync();

            afterBacklog.Should().Be(TimeSpan.FromSeconds(1));
            afterTheRest.Should().Be(TimeSpan.FromHours(168));
            (await ScrubbedCountAsync(world)).Should().Be(60);
        }
        finally
        {
            await sweeper.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_scrub_that_fails_still_reports_the_deletes_of_its_sweep_and_their_backlog()
    {
        var world = await WorldAsync("scrub_throws", WorkflowMode.Parallel, waits: false);
        await CopiesAsync(world, await CompletedRunAsync(world), 59);
        await ExecuteAsync(world.ConnectionString, """
            CREATE FUNCTION automation.refuse_update() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'refused'; END $$;
            CREATE TRIGGER refuse_update BEFORE UPDATE ON automation.machine_runs FOR EACH ROW EXECUTE FUNCTION automation.refuse_update();
            """);
        var clock = new PauseRecordingClock(world.Clock.GetUtcNow().AddDays(4));
        var log = new RecordingLogger();
        var sweeper = new WorkflowExecutionHistoryRetentionService(
            world.Services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new WorkflowRetentionOptions
            {
                ExecutionHistory = new WorkflowExecutionHistoryRetentionOptions
                {
                    RetentionDays = 3,
                    MaxSweepSeconds = 1,
                    DeleteBatchSize = 50,
                    MaxDeletesPerSweep = 50,
                    SweepIntervalHours = 168,
                },
            }),
            clock, new SingleReplicaLeaderGate(), log);

        await sweeper.StartAsync(CancellationToken.None);
        try
        {
            (await clock.NextPauseAsync()).Should().Be(TimeSpan.FromSeconds(1));
        }
        finally
        {
            await sweeper.StopAsync(CancellationToken.None);
        }

        log.Errors.Should().ContainSingle();
        log.Information.Should().Contain(message => message.Contains("50 finished machine run(s)"));
    }

    [Fact]
    public async Task A_scrub_leaves_the_pins_the_running_run_and_the_book_as_they_were()
    {
        var sql = new SentSql();
        var world = await WorldAsync("scrub_book", WorkflowMode.Parallel, waits: false, sql);
        await ExecuteAsync(world.ConnectionString, $"UPDATE automation.workflows SET max_concurrent_runs = 2 WHERE id = '{world.WorkflowId}'");
        var finished = (await world.StartAsync()).Snapshots.Should().ContainSingle().Subject;
        using var kernel = world.NewKernel(finished.Row.ExecutionId);
        await kernel.ActivateAsync(finished, CancellationToken.None);
        var ended = await SettleAsync(kernel);
        await world.Workflow.ReleasedAsync(finished.Row.ExecutionId, ended.ReleasedRevision!.Value, CancellationToken.None);
        var running = (await world.StartAsync()).Snapshots.Should().ContainSingle().Subject;
        var pins = await PinsAsync(world, finished.Row.ExecutionId);
        var walking = await StoredAsync(world, running.Row.ExecutionId);
        pins.Should().ContainSingle();

        world.Clock.Advance(TimeSpan.FromDays(2));
        await SweepAsync(world);

        (await StoredAsync(world, finished.Row.ExecutionId)).Scrubbed.Should().BeTrue();
        (await PinsAsync(world, finished.Row.ExecutionId)).Should().Equal(pins);
        (await StoredAsync(world, running.Row.ExecutionId)).Should().BeEquivalentTo(walking);
        sql.Take();
        (await world.StartAsync()).Snapshots.Should().ContainSingle();
        sql.Take().Should().Be(new Sent(2, 0, 1));
        using var second = world.NewKernel(running.Row.ExecutionId);
        await second.ActivateAsync(running, CancellationToken.None);
        (await SettleAsync(second)).Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Completed);
    }

    private static async Task<Guid[]> PinsAsync(KernelWorld world, Guid id)
    {
        await using var connection = new NpgsqlConnection(world.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"SELECT pinned_version_ids FROM automation.machine_runs WHERE execution_id = '{id}'", connection);
        return (Guid[])(await command.ExecuteScalarAsync())!;
    }

    private static async Task<Guid> CompletedRunAsync(KernelWorld world)
    {
        world.RunName = NameSentinel;
        world.Envelope = new TriggerEnvelope(world.Clock.GetUtcNow(), new Dictionary<string, object?>());
        var id = await world.AdmitAsync();
        await world.Workflow.ReconcileAsync(CancellationToken.None);
        using var kernel = world.NewKernel(id);
        await kernel.ActivateAsync(CancellationToken.None);
        (await SettleAsync(kernel)).Should().BeOfType<MachineRunStep.Ended>();
        return id;
    }

    private static Task SweepAsync(
        KernelWorld world, WorkflowExecutionHistoryRetentionOptions? history = null, ILogger<WorkflowExecutionHistoryRetentionService>? logger = null)
    {
        var sweeper = logger is null
            ? HistoryRetentionTests.Sweeper(world.Services, history ?? new WorkflowExecutionHistoryRetentionOptions(), world.Clock)
            : new WorkflowExecutionHistoryRetentionService(
                world.Services.GetRequiredService<IServiceScopeFactory>(),
                Options.Create(new WorkflowRetentionOptions { ExecutionHistory = history ?? new WorkflowExecutionHistoryRetentionOptions() }),
                world.Clock, new SingleReplicaLeaderGate(), logger);
        return sweeper.SweepUnderLeaderAsync(CancellationToken.None);
    }

    private static Task CopiesAsync(KernelWorld world, Guid id, int count) => ExecuteAsync(world.ConnectionString, $"""
        INSERT INTO automation.machine_runs
            (execution_id, workflow_id, state, outcome, revision, wait_sequence, image, history_cursor,
             owner_user_id, start_kind, trace_mode, record_log_entries, admitted_at, finished_at, updated_at)
        SELECT gen_random_uuid(), workflow_id, state, outcome, revision, wait_sequence, image, history_cursor,
               owner_user_id, start_kind, trace_mode, record_log_entries, admitted_at, finished_at, updated_at
        FROM automation.machine_runs CROSS JOIN generate_series(1, {count})
        WHERE execution_id = '{id}'
        """);

    private static async Task<long> ScrubbedCountAsync(KernelWorld world)
    {
        await using var connection = new NpgsqlConnection(world.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM automation.machine_runs WHERE image_scrubbed", connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<StoredRun> StoredAsync(KernelWorld world, Guid id)
    {
        await using var connection = new NpgsqlConnection(world.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            $"SELECT image, image_scrubbed, xmin::text, revision, updated_at FROM automation.machine_runs WHERE execution_id = '{id}'", connection);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        return new StoredRun(
            reader.GetFieldValue<byte[]>(0), reader.GetBoolean(1), reader.GetString(2), reader.GetInt64(3), reader.GetFieldValue<DateTimeOffset>(4));
    }

    private sealed record StoredRun(byte[] Image, bool Scrubbed, string Version, long Revision, DateTimeOffset UpdatedAt);

    private sealed class SteppingClock(TimeProvider now, TimeSpan step) : TimeProvider
    {
        private long reads;

        public override DateTimeOffset GetUtcNow() => now.GetUtcNow();

        public override long GetTimestamp() => Interlocked.Increment(ref reads) * (long)(step.TotalSeconds * TimestampFrequency);
    }

    private sealed class PauseRecordingClock(DateTimeOffset start) : FakeTimeProvider(start)
    {
        private readonly Channel<TimeSpan> pauses = Channel.CreateUnbounded<TimeSpan>();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            pauses.Writer.TryWrite(dueTime);
            return timer;
        }

        public async Task<TimeSpan> NextPauseAsync()
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            return await pauses.Reader.ReadAsync(deadline.Token);
        }
    }

    private sealed class RecordingLogger : ILogger<WorkflowExecutionHistoryRetentionService>
    {
        public List<string> Warnings { get; } = [];

        public List<string> Errors { get; } = [];

        public List<string> Information { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var messages = logLevel switch
            {
                LogLevel.Warning => Warnings,
                LogLevel.Error => Errors,
                LogLevel.Information => Information,
                _ => null,
            };
            messages?.Add(formatter(state, exception));
        }
    }
}
