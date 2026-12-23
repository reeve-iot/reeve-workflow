using System.Text.Json;
using AwesomeAssertions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Machine.Testing;
using static ReeveWorkflow.Machine.Tests.Core.CoreWorld;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineHistoryProjectionTests
{
    private static readonly Guid Automation = Guid.Parse("55555555-5555-5555-5555-555555555555");

    private static MachineHistoryOptions Options(
        WorkflowTraceMode trace = WorkflowTraceMode.Full, bool entries = true, int max = 10_000, int payloadBytes = 8 * 1024) =>
        new(UserId, Automation, WorkflowStartKind.Trigger, trace, entries) { MaxRecordedSteps = max, MaxPayloadValueBytes = payloadBytes };

    private static async Task<MachineDriveResult> DriveAsync(CoreWorld world, MachineRunStart? start = null) =>
        await new MachineReferenceDriver(world.World).RunAsync(start ?? world.Begin());

    private static MachineHistoryResult Project(IEnumerable<MachineEvent> events, MachineHistoryOptions? options = null) =>
        MachineHistoryProjection.Project(events, MachineHistoryCursor.Initial, options ?? Options());

    private static MachineHistoryResult ProjectByCommit(IEnumerable<IReadOnlyList<MachineEvent>> commits, MachineHistoryOptions? options = null)
    {
        var cursor = MachineHistoryCursor.Initial;
        var steps = new List<WorkflowExecutionStep>();
        var entries = new List<WorkflowExecutionLogEntry>();
        WorkflowExecutionLog? opened = null;
        WorkflowHistoryEnding? ending = null;
        var attempts = new List<int>();
        foreach (var commit in commits)
        {
            var result = MachineHistoryProjection.Project(commit, MachineHistoryCursor.FromJson(cursor.ToJson()), options ?? Options());
            cursor = result.Cursor;
            opened ??= result.Batch.Opened;
            ending = result.Batch.Ending ?? ending;
            if (result.Batch.Attempt is { } attempt)
                attempts.Add(attempt);
            steps.AddRange(result.Batch.Steps);
            entries.AddRange(result.Batch.Entries);
        }

        var batch = new WorkflowHistoryBatch(cursor.ExecutionId, opened, attempts.Count == 0 ? null : attempts[^1], ending, steps, entries);
        return new MachineHistoryResult(batch, cursor);
    }

    private static MachineHistoryException Refused(Action action) => action.Should().Throw<MachineHistoryException>().Which;

    private static RunStarted Started(int attempt = 1, Guid? execution = null) =>
        new(Start, attempt, execution ?? ExecutionId, Guid.NewGuid(), Guid.NewGuid(), null, [], Start, null, null);

    private static NodeFinished Finished(int attempt = 1, MachineNodePath? node = null, WorkflowExecutionStepStatus status = WorkflowExecutionStepStatus.Succeeded,
        IReadOnlyDictionary<string, JsonElement>? inputs = null, IReadOnlyDictionary<string, JsonElement>? outputs = null, MachineNodeError? error = null) =>
        new(Start, attempt, node ?? MachineNodePath.Of("a"), "script", status, Start, Start.AddMilliseconds(5), 5, inputs, outputs, error);

    private static NodeLogged Logged(LogEntryLevel level, string message = "m", int attempt = 1, int? iteration = null, string? callStack = null) =>
        new(Start, attempt, MachineNodePath.Of("a"), "script", level, message, iteration, callStack);

    private static RunFinished Ended(int attempt = 1, bool retry = false, WorkflowExecutionStatus status = WorkflowExecutionStatus.Succeeded) =>
        new(Start.AddSeconds(1), attempt, status, status == WorkflowExecutionStatus.Succeeded ? null : "boom", null, null, retry, retry ? Start.AddSeconds(2) : null);

    private static IReadOnlyDictionary<string, JsonElement> Map(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;

    [Fact]
    public void A_step_output_under_a_secret_name_is_masked_and_the_others_are_kept()
    {
        var batch = Project([Started(), Finished(outputs: Map("""{"password":"hunter2","city":"Gdynia"}"""))]).Batch;

        var written = batch.Steps.Single().OutputsJson;
        written.Should().Contain("Gdynia").And.NotContain("hunter2");
    }

    [Fact]
    public async Task A_plain_run_opens_its_row_with_what_the_caller_and_the_events_say_and_ends_it_as_the_run_ended()
    {
        var world = Chain(["a", "b"]);
        var driven = await DriveAsync(world, world.Begin(startChain: [Guid.Parse("66666666-6666-6666-6666-666666666666")]));

        var batch = Project(driven.Events).Batch;

        var started = driven.Events.OfType<RunStarted>().Single();
        var finished = driven.Events.OfType<RunFinished>().Single();
        var row = batch.Opened.Should().NotBeNull().And.Subject.As<WorkflowExecutionLog>();
        (row.Id, row.WorkflowId, row.WorkflowVersionId, row.TriggerId, row.Status, row.StartedAtUtc, row.AttemptNumber).Should().Be(
            (ExecutionId, started.WorkflowId, started.VersionId, null, WorkflowExecutionStatus.Running, started.StartedAt, 1));
        (row.OwnerUserId, row.AutomationId, row.StartKind).Should().Be((UserId, Automation, WorkflowStartKind.Trigger));
        JsonSerializer.Deserialize<string[]>(row.StartChainJson!).Should().Equal("66666666-6666-6666-6666-666666666666");
        batch.RunId.Should().Be(ExecutionId);
        batch.Attempt.Should().BeNull();
        batch.Ending.Should().NotBeNull();
        (batch.Ending!.Status, batch.Ending.CompletedAtUtc, batch.Ending.ErrorMessage).Should().Be((WorkflowExecutionStatus.Succeeded, finished.At, null));
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(batch.Ending.OutputsJson!)!["Result"].GetString().Should().StartWith("b(a(n)");
        batch.Steps.Select(step => (step.NodeId, step.NodeType, step.SortOrder, step.AttemptNumber, step.Status, step.ExecutionLogId)).Should().Equal(
            [("a", "script", 0, 1, WorkflowExecutionStepStatus.Succeeded, ExecutionId), ("b", "script", 1, 1, WorkflowExecutionStepStatus.Succeeded, ExecutionId)]);
    }

    [Fact]
    public async Task A_failed_node_writes_a_failed_step_with_its_error_as_the_event_carries_it_and_the_run_ends_failed_with_its_message()
    {
        var world = Chain(["a", "b"]);
        world.State.Throw("b", _ => new InvalidOperationException("boom"));
        var driven = await DriveAsync(world);

        var batch = Project(driven.Events, Options(WorkflowTraceMode.None)).Batch;

        var error = driven.Events.OfType<NodeFinished>().Single(finished => finished.Status == WorkflowExecutionStepStatus.Failed).Error!;
        var step = batch.Steps.Should().ContainSingle("trace mode None records only a step that carries an error").Subject;
        (step.NodeId, step.Status, step.ErrorMessage, step.ErrorStackTrace, step.ErrorJson, step.InputsJson, step.OutputsJson).Should().Be(
            ("b", WorkflowExecutionStepStatus.Failed, error.Message, error.StackTrace, error.ErrorJson, null, null));
        step.ErrorMessage.Should().Be("boom");
        var ended = driven.Events.OfType<RunFinished>().Single();
        (batch.Ending!.Status, batch.Ending.ErrorMessage, batch.Ending.OutputsJson).Should().Be((WorkflowExecutionStatus.Failed, ended.Message, null));
    }

    [Fact]
    public async Task Trace_mode_decides_which_steps_are_recorded_and_whether_they_carry_inputs_and_outputs()
    {
        var world = Chain(["a", "b"]);
        var driven = await DriveAsync(world);

        var none = Project(driven.Events, Options(WorkflowTraceMode.None)).Batch.Steps;
        var errors = Project(driven.Events, Options(WorkflowTraceMode.Errors)).Batch.Steps;
        var full = Project(driven.Events, Options(WorkflowTraceMode.Full)).Batch.Steps;

        none.Should().BeEmpty();
        errors.Select(step => step.NodeId).Should().Equal("a", "b");
        errors.Should().OnlyContain(step => step.InputsJson == null && step.OutputsJson == null);
        full.Select(step => step.NodeId).Should().Equal("a", "b");
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(full[0].InputsJson!)!["In"].GetString().Should().Be("n");
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(full[1].OutputsJson!)!["Out"].GetString().Should().Be("b(a(n))");
    }

    [Fact]
    public void Inputs_are_written_as_the_event_carries_them_and_outputs_are_cut_per_value()
    {
        var longValue = new string('x', 50);
        var inputs = Map($$"""{"token":"{{longValue}}","text":"{{longValue}}"}""");
        var outputs = Map($$"""{"text":"{{longValue}}","short":"ok"}""");
        MachineEvent[] events = [Started(), Finished(inputs: inputs, outputs: outputs), Ended()];

        var step = Project(events, Options(payloadBytes: 10)).Batch.Steps.Single();

        JsonSerializer.Deserialize<Dictionary<string, string>>(step.InputsJson!).Should().Equal(new Dictionary<string, string> { ["token"] = longValue, ["text"] = longValue });
        JsonSerializer.Deserialize<Dictionary<string, string>>(step.OutputsJson!).Should().Equal(
            new Dictionary<string, string> { ["text"] = new string('x', 10) + "...[truncated]", ["short"] = "ok" });
    }

    [Fact]
    public void The_outputs_of_a_succeeded_run_are_cut_to_the_payload_cap()
    {
        var finished = new RunFinished(Start, 1, WorkflowExecutionStatus.Succeeded, null, null, Map($$"""{"text":"{{new string('y', 30)}}"}"""), false, null);

        var batch = Project([Started(), finished], Options(payloadBytes: 5)).Batch;

        JsonSerializer.Deserialize<Dictionary<string, string>>(batch.Ending!.OutputsJson!)!["text"].Should().Be("yyyyy...[truncated]");
    }

    [Fact]
    public void Log_entries_are_written_with_their_iteration_call_stack_and_attempt_and_are_not_recorded_when_the_options_say_so()
    {
        MachineEvent[] events =
        [
            Started(), Logged(LogEntryLevel.Debug, "d"), Logged(LogEntryLevel.Info, "i", iteration: 2, callStack: """[{"node":"c"}]"""), Logged(LogEntryLevel.Error, "e"), Ended(),
        ];

        var recorded = Project(events, Options(entries: true)).Batch.Entries;
        var dropped = Project(events, Options(entries: false)).Batch.Entries;

        recorded.Select(entry => (entry.NodeId, entry.BlockTypeId, entry.Level, entry.Message, entry.IterationIndex, entry.CallStackJson, entry.AttemptNumber, entry.Timestamp, entry.ExecutionLogId))
            .Should().Equal(
                [
                    ("a", "script", LogEntryLevel.Debug, "d", null, null, 1, Start, ExecutionId),
                    ("a", "script", LogEntryLevel.Info, "i", 2, """[{"node":"c"}]""", 1, Start, ExecutionId),
                    ("a", "script", LogEntryLevel.Error, "e", null, null, 1, Start, ExecutionId),
                ]);
        dropped.Should().BeEmpty();
    }

    [Fact]
    public void A_step_takes_the_call_stack_of_its_event_and_two_events_that_differ_only_in_it_are_not_equal()
    {
        const string Stack = """[{"node":"c"}]""";
        var root = Finished(node: MachineNodePath.Of("r"));
        var callee = root with { CallStackJson = Stack };

        var steps = Project([Started(), root, callee, Ended()]).Batch.Steps;

        steps.Select(step => step.CallStackJson).Should().Equal(null, Stack);
        callee.Should().NotBe(root);
    }

    [Fact]
    public void A_step_is_counted_against_the_limit_and_one_that_carries_an_error_is_admitted_up_to_twice_the_limit()
    {
        var failing = new MachineNodeError("bad", null, """{"message":"bad"}""");
        MachineEvent[] events =
        [
            Started(),
            Finished(node: MachineNodePath.Of("s1")), Finished(node: MachineNodePath.Of("s2")), Finished(node: MachineNodePath.Of("s3")),
            Finished(node: MachineNodePath.Of("f1"), status: WorkflowExecutionStepStatus.Failed, error: failing),
            Finished(node: MachineNodePath.Of("f2"), status: WorkflowExecutionStepStatus.Failed, error: failing),
            Finished(node: MachineNodePath.Of("f3"), status: WorkflowExecutionStepStatus.Failed, error: failing),
            Finished(node: MachineNodePath.Of("f4"), status: WorkflowExecutionStepStatus.Failed, error: failing),
            Ended(),
        ];

        var steps = Project(events, Options(max: 2)).Batch.Steps;

        steps.Select(step => (step.NodeId, step.SortOrder)).Should().Equal([("s1", 0), ("s2", 1), ("f1", 2), ("f2", 3)]);
    }

    [Fact]
    public void An_entry_is_counted_against_the_limit_and_one_at_error_level_is_admitted_up_to_twice_the_limit()
    {
        MachineEvent[] events =
        [
            Started(), Logged(LogEntryLevel.Info, "i1"), Logged(LogEntryLevel.Info, "i2"), Logged(LogEntryLevel.Warning, "w"),
            Logged(LogEntryLevel.Error, "e1"), Logged(LogEntryLevel.Error, "e2"), Logged(LogEntryLevel.Error, "e3"), Ended(),
        ];

        var entries = Project(events, Options(max: 2)).Batch.Entries;

        entries.Select(entry => entry.Message).Should().Equal("i1", "i2", "e1", "e2");
    }

    [Fact]
    public async Task A_container_body_node_is_named_by_its_own_id_as_the_graph_names_it()
    {
        var world = M4Programs.Of("container: WhileLoop that stops on the third body").Create();
        var driven = await new MachineReferenceDriver(world).RunAsync();

        var steps = Project(driven.Events).Batch.Steps;

        steps.Select(step => step.NodeId).Should().BeEquivalentTo(driven.Events.OfType<NodeFinished>().Select(finished => finished.Node.NodeId));
        steps.Count(step => step.NodeId == "c").Should().Be(3);
        driven.Events.OfType<NodeFinished>().Should().Contain(finished => finished.Node.Segments.Count > 1);
    }

    [Fact]
    public async Task The_steps_and_entries_of_a_callee_sit_under_the_root_run_and_name_a_callee_node_by_its_own_id()
    {
        var scenario = CallPrograms.ScenarioOf("call: nested calls three deep with the same node ids");
        var world = scenario.World();
        ContainerPrograms.Throwing(world, "c", _ => new InvalidOperationException("deep"));
        var driven = await new MachineReferenceDriver(world.World.WithStart(scenario.Begin(world))).RunAsync();

        var batch = Project(driven.Events).Batch;

        batch.Opened.Should().NotBeNull();
        batch.Steps.Select(step => step.NodeId).Should().Equal(
            "c", "c", "c", "c");
        batch.Steps.Select(step => step.ExecutionLogId).Distinct().Should().Equal(ExecutionId);
        batch.Steps.Select(step => step.SortOrder).Should().Equal(0, 1, 2, 3);
        batch.Entries.Should().OnlyContain(entry => entry.NodeId == "c");
        batch.Entries.Where(entry => entry.CallStackJson != null).Should().Contain(entry => entry.CallStackJson!.Contains(CallPrograms.B.ToString()));
        batch.Entries.Select(entry => entry.CallStackJson).Distinct().Should().HaveCountGreaterThan(1, "entries tell callees apart by their call stack");
    }

    [Fact]
    public async Task A_wait_writes_no_step_at_the_park_one_at_the_wake_and_begins_a_new_segment_that_records_no_log_entry()
    {
        var wait = WaitWorlds.Chain(["a", "w", "b"], id => id == "w", (plan, _) => plan.Trigger("w", ["k"]));
        wait.State.Throw("b", _ => new InvalidOperationException("after the wake"));
        var run = new Manual(wait.World);
        run.Begin(wait.World.Begin());
        await run.RunLeafAsync();
        await run.RunLeafAsync();
        var parked = run.Commits.Count;
        run.At = Start.AddMinutes(1);
        var w = MachineNodePath.Of("w");
        run.Apply(new Woken(RunImageValues.Canonicalize(wait.Program, w, new Dictionary<string, object?> { ["Out"] = "woke" }).Json, MachineWakeCause.Trigger, run.At));
        await run.RunLeafAsync();

        var beforePark = ProjectByCommit(run.Commits.Take(parked), Options(max: 1)).Batch;
        var whole = ProjectByCommit(run.Commits, Options(max: 1)).Batch;

        beforePark.Steps.Select(step => step.NodeId).Should().Equal("a");
        beforePark.Entries.Select(entry => entry.Message).Should().Equal("Block 'Wait' requested suspension.");
        whole.Steps.Select(step => (step.NodeId, step.SortOrder, step.Status)).Should().Equal(
            [("a", 0, WorkflowExecutionStepStatus.Succeeded), ("w", 1, WorkflowExecutionStepStatus.Succeeded), ("b", 2, WorkflowExecutionStepStatus.Failed)],
            "the segment after the wake counts afresh, so a limit of one admits the first step of each segment");
        whole.Entries.Select(entry => entry.Message).Should().Equal(["Block 'Wait' requested suspension."], "no entry is recorded once the run has waited, as in a resumed 1.x segment");
        whole.Ending!.Status.Should().Be(WorkflowExecutionStatus.Failed);
    }

    [Fact]
    public async Task A_wait_that_ends_in_a_failed_wake_begins_a_new_segment_too()
    {
        var wait = WaitWorlds.Chain(["a", "w"], id => id == "w", (plan, _) => plan.Trigger("w", ["k"]));
        var run = new Manual(wait.World);
        run.Begin(wait.World.Begin());
        await run.RunLeafAsync();
        await run.RunLeafAsync();
        run.At = Start.AddMinutes(1);
        var error = new MachineLeafError("block-failed", null, "the wake faults", "WorkflowResumedFaultException", null, false, false, true);
        run.Apply(new WakeFailed(error, run.At, null));

        var caught = new NodeFinished(Start, 1, MachineNodePath.Of("x"), "script", WorkflowExecutionStepStatus.Failed, Start, Start.AddMilliseconds(5), 5, null, null, new MachineNodeError("x failed", null, """{"message":"x failed"}"""));
        var afterA = run.Commits.FindIndex(commit => commit.OfType<NodeFinished>().Any()) + 1;
        var commits = run.Commits.Take(afterA).Append([caught]).Concat(run.Commits.Skip(afterA)).ToList();

        var batch = ProjectByCommit(commits, Options(max: 1)).Batch;

        batch.Steps.Select(step => (step.NodeId, step.Status, step.SortOrder)).Should().Equal(
            [("a", WorkflowExecutionStepStatus.Succeeded, 0), ("x", WorkflowExecutionStepStatus.Failed, 1), ("w", WorkflowExecutionStepStatus.Failed, 2)],
            "a step and a failed step brought the segment to twice the limit, which refuses a further failed step unless the failed wake restarted the count");
        batch.Entries.Select(entry => entry.Message).Should().Equal(["Block 'Wait' requested suspension."]);
    }

    [Fact]
    public async Task Projecting_commit_by_commit_through_a_stored_cursor_gives_the_rows_of_projecting_the_whole_run_at_once_across_a_durable_sleep()
    {
        var sleep = WaitPrograms.Sleep(1000);
        sleep.World.State.Throw("b", _ => new InvalidOperationException("after the sleep"));
        var driven = await DriveAsync(sleep.World);

        AssertResumable(driven, Options(max: 3));
    }

    [Fact]
    public async Task Projecting_commit_by_commit_through_a_stored_cursor_gives_the_rows_of_projecting_the_whole_run_at_once_across_a_wake_and_a_retry()
    {
        var retry = new WorkflowRetryPolicy { MaxAttempts = 3, InitialDelayMs = 0 };
        var wait = WaitPrograms.Root((plan, _) => plan.Trigger("w", ["k"]));
        wait.World.State.Throw("b", call => call < 2 ? new InvalidOperationException("again") : null);
        var start = wait.World.Begin(retry: retry) with { UserId = wait.World.Root.OwnerId };
        var driven = await new MachineReferenceDriver(
            wait.World.World.WithStart(start).WithDeliveries([new MachineDelivery(Start.AddMinutes(1), "k")])).RunAsync();

        driven.Events.OfType<RunStarted>().Should().HaveCountGreaterThan(1);
        driven.Events.OfType<NodeWoke>().Should().NotBeEmpty();
        AssertResumable(driven, Options(max: 3));
    }

    private static void AssertResumable(MachineDriveResult driven, MachineHistoryOptions options)
    {
        var whole = MachineHistoryProjection.Project(driven.Events, MachineHistoryCursor.Initial, options);
        var steps = new List<WorkflowExecutionStep>();
        var entries = new List<WorkflowExecutionLogEntry>();
        WorkflowExecutionLog? opened = null;
        WorkflowHistoryEnding? ending = null;
        var cursor = MachineHistoryCursor.Initial;
        foreach (var commit in driven.Steps)
        {
            var result = MachineHistoryProjection.Project(commit.Events, MachineHistoryCursor.FromJson(cursor.ToJson()), options);
            cursor = result.Cursor;
            opened ??= result.Batch.Opened;
            ending = result.Batch.Ending ?? ending;
            steps.AddRange(result.Batch.Steps);
            entries.AddRange(result.Batch.Entries);
        }

        opened.Should().BeEquivalentTo(whole.Batch.Opened, configuration => configuration.Excluding(member => member.Name == "Id"));
        ending.Should().Be(whole.Batch.Ending);
        steps.Should().BeEquivalentTo(whole.Batch.Steps, configuration => configuration.WithStrictOrdering().Excluding(member => member.Name == "Id"));
        entries.Should().BeEquivalentTo(whole.Batch.Entries, configuration => configuration.WithStrictOrdering().Excluding(member => member.Name == "Id"));
        cursor.Should().Be(whole.Cursor);
        whole.Batch.Steps.Should().NotBeEmpty();
    }

    [Fact]
    public async Task A_retried_run_keeps_one_row_running_between_attempts_and_numbers_its_steps_across_them()
    {
        var retry = new WorkflowRetryPolicy { MaxAttempts = 2, InitialDelayMs = 10 };
        var world = Chain(["a", "b"]);
        world.State.Throw("b", call => call < 2 ? new InvalidOperationException("boom") : null);
        var driven = await DriveAsync(world, world.Begin(retry: retry));
        var commits = driven.Steps.Select(step => step.Events).ToList();

        var perCommit = new List<MachineHistoryResult>();
        var cursor = MachineHistoryCursor.Initial;
        foreach (var commit in commits)
        {
            var result = MachineHistoryProjection.Project(commit, cursor, Options(max: 3));
            perCommit.Add(result);
            cursor = result.Cursor;
        }

        var batches = perCommit.Select(result => result.Batch).ToList();
        batches.Count(batch => batch.Opened is not null).Should().Be(1);
        batches.Where(batch => batch.Ending is not null).Should().ContainSingle().Which.Ending!.Status.Should().Be(WorkflowExecutionStatus.Succeeded);
        batches.Select(batch => batch.Attempt).Where(attempt => attempt is not null).Should().Equal(2);
        var steps = batches.SelectMany(batch => batch.Steps).ToList();
        steps.Select(step => (step.NodeId, step.AttemptNumber, step.SortOrder, step.Status)).Should().Equal(
        [
            ("a", 1, 0, WorkflowExecutionStepStatus.Succeeded), ("b", 1, 1, WorkflowExecutionStepStatus.Failed),
            ("a", 2, 2, WorkflowExecutionStepStatus.Succeeded), ("b", 2, 3, WorkflowExecutionStepStatus.Succeeded),
        ]);
        batches.SelectMany(batch => batch.Entries).Select(entry => entry.AttemptNumber).Distinct().Should().Equal(1);
        var retryCommit = driven.Steps.First(step => step.Events.OfType<RunFinished>().Any(finished => finished.WillRetry));
        perCommit[retryCommit.Index].Batch.Ending.Should().BeNull("the row stays running while the next attempt is pending");
        var retryFinished = driven.Steps[retryCommit.Index].Events.OfType<RunFinished>().Single();
        perCommit[retryCommit.Index].Cursor.RetryEnding.Should().Be(new MachineHistoryEnding(WorkflowExecutionStatus.Failed, "boom", retryFinished.At));
    }

    [Fact]
    public async Task The_count_of_a_segment_restarts_with_each_attempt()
    {
        var retry = new WorkflowRetryPolicy { MaxAttempts = 2, InitialDelayMs = 10 };
        var world = Chain(["a", "b"]);
        world.State.Throw("b", _ => new InvalidOperationException("boom"));
        var driven = await DriveAsync(world, world.Begin(retry: retry));

        var steps = ProjectByCommit(driven.Steps.Select(step => step.Events), Options(max: 1)).Batch.Steps;

        steps.Select(step => (step.NodeId, step.AttemptNumber)).Should().Equal([("a", 1), ("b", 1), ("a", 2), ("b", 2)]);
    }

    [Fact]
    public async Task A_cancel_before_the_next_attempt_of_a_run_that_never_parked_closes_the_row_as_the_last_attempt_ended()
    {
        var retry = new WorkflowRetryPolicy { MaxAttempts = 2, InitialDelayMs = 600_000 };
        var world = Chain(["a", "b"]);
        world.State.Throw("b", _ => new InvalidOperationException("boom"));
        var run = new Manual(world);
        run.Begin(world.Begin(retry: retry));
        await run.RunLeafAsync();
        await run.RunLeafAsync();
        run.At = Start.AddSeconds(30);
        run.Apply(new Cancel());
        MachineCore.Decide(world.Program, world.Policy, run.Image, run.At).Should().BeOfType<Finished>();
        var cursor = ProjectByCommit(run.Commits).Cursor;

        var closed = MachineHistoryProjection.CloseAfterCancel(cursor, Options());

        run.Commits[^1].Should().BeEmpty("the core emits nothing for this cancel");
        closed.Batch.RunId.Should().Be(ExecutionId);
        (closed.Batch.Ending!.Status, closed.Batch.Ending.ErrorMessage, closed.Batch.Ending.CompletedAtUtc, closed.Batch.Ending.OutputsJson)
            .Should().Be((WorkflowExecutionStatus.Failed, "boom", run.Commits.SelectMany(commit => commit).OfType<RunFinished>().Single().At, null));
        closed.Batch.Ending.CompletedAtUtc.Should().NotBe(run.At, "the row records when the attempt ended, not when the cancel came");
        (closed.Batch.Opened, closed.Batch.Attempt).Should().Be((null, null));
        (closed.Batch.Steps, closed.Batch.Entries).Should().BeEquivalentTo((Array.Empty<WorkflowExecutionStep>(), Array.Empty<WorkflowExecutionLogEntry>()));
        closed.Cursor.Ended.Should().BeTrue();
    }

    [Fact]
    public void A_cancel_with_no_attempt_pending_for_a_retry_is_refused_by_name()
    {
        var running = Project([Started()]).Cursor;
        var ended = Project([Started(), Ended()]).Cursor;

        Refused(() => MachineHistoryProjection.CloseAfterCancel(MachineHistoryCursor.Initial, Options())).Code.Should().Be(MachineHistoryRules.NoEndingToClose);
        Refused(() => MachineHistoryProjection.CloseAfterCancel(running, Options())).Code.Should().Be(MachineHistoryRules.NoEndingToClose);
        Refused(() => MachineHistoryProjection.CloseAfterCancel(ended, Options())).Code.Should().Be(MachineHistoryRules.RunEnded);
    }

    [Fact]
    public async Task A_cancel_after_the_run_parked_is_refused_by_name_because_the_core_ends_such_a_run_with_events_of_its_own()
    {
        var retry = new WorkflowRetryPolicy { MaxAttempts = 2, InitialDelayMs = 600_000 };
        var wait = WaitWorlds.Chain(["w", "b"], id => id == "w", (plan, _) => plan.Trigger("w", ["k"]));
        wait.State.Throw("b", _ => new InvalidOperationException("boom"));
        var run = new Manual(wait.World);
        run.Begin(wait.World.Begin(retry: retry));
        await run.RunLeafAsync();
        run.At = Start.AddMinutes(1);
        run.Apply(new Woken(RunImageValues.Canonicalize(wait.Program, MachineNodePath.Of("w"), new Dictionary<string, object?> { ["Out"] = "woke" }).Json, MachineWakeCause.Trigger, run.At));
        await run.RunLeafAsync();
        var cursor = ProjectByCommit(run.Commits).Cursor;

        cursor.RetryEnding.Should().NotBeNull();
        Refused(() => MachineHistoryProjection.CloseAfterCancel(cursor, Options())).Code.Should().Be(MachineHistoryRules.RunParked);
    }

    [Fact]
    public async Task A_durable_sleep_is_not_a_park_so_the_run_keeps_recording_entries_and_counting_its_steps()
    {
        var sleep = WaitPrograms.Sleep(1000);
        sleep.World.State.Throw("b", _ => new InvalidOperationException("after the sleep"));
        var driven = await DriveAsync(sleep.World);

        var batch = Project(driven.Events, Options(max: 1)).Batch;

        driven.Events.OfType<NodeWaiting>().Should().ContainSingle().Which.Spec.Should().BeOfType<RunImageWaitSleep>();
        driven.Events.OfType<NodeWoke>().Should().ContainSingle();
        batch.Entries.Should().Contain(entry => entry.Level == LogEntryLevel.Error && entry.NodeId == "b", "a run that sleeps in process records entries after the sleep");
        batch.Steps.Select(step => step.NodeId).Should().Equal(["a", "b"], "the step count goes on across the sleep, so the limit of one refuses the sleep node and admits only the failing one");
        batch.Steps.Select(step => step.SortOrder).Should().Equal(0, 1);
    }

    [Fact]
    public void A_cancel_that_ends_a_resumed_attempt_before_it_begins_opens_the_attempt_and_ends_the_row_in_one_batch()
    {
        var failed = Ended(retry: true, status: WorkflowExecutionStatus.Failed);
        var cursor = Project([Started(), failed]).Cursor;
        var cancelled = new RunFinished(Start.AddSeconds(9), 2, WorkflowExecutionStatus.Cancelled, "Workflow execution was cancelled.", null, null, false, null);

        var batch = MachineHistoryProjection.Project([Started(2), cancelled], cursor, Options()).Batch;

        (batch.Opened, batch.Attempt).Should().Be((null, 2));
        (batch.Ending!.Status, batch.Ending.ErrorMessage).Should().Be((WorkflowExecutionStatus.Cancelled, "Workflow execution was cancelled."));
    }

    private static MachineFailure Named(string code = "machine_block_not_registered") => new(code, null, "the run was ended by name", null, null, null);

    [Fact]
    public void A_run_that_is_ended_by_name_while_it_runs_ends_its_row_failed_with_the_failures_message_and_closes_the_cursor()
    {
        var running = Project([Started()]).Cursor;
        var at = Start.AddSeconds(30);

        var closed = MachineHistoryProjection.CloseWithFailure(running, Options(), Named(), at);

        closed.Batch.RunId.Should().Be(ExecutionId);
        (closed.Batch.Ending!.Status, closed.Batch.Ending.ErrorMessage, closed.Batch.Ending.CompletedAtUtc, closed.Batch.Ending.OutputsJson)
            .Should().Be((WorkflowExecutionStatus.Failed, "the run was ended by name", at, null));
        (closed.Batch.Opened, closed.Batch.Attempt).Should().Be((null, null));
        closed.Batch.Steps.Should().BeEmpty();
        closed.Batch.Entries.Should().BeEmpty();
        closed.Cursor.Ended.Should().BeTrue();
    }

    [Fact]
    public async Task A_run_that_is_ended_by_name_while_it_waits_closes_the_wait_and_the_cursor()
    {
        var wait = WaitWorlds.Chain(["a", "w"], id => id == "w", (plan, _) => plan.Trigger("w", ["k"]));
        var run = new Manual(wait.World);
        run.Begin(wait.World.Begin());
        await run.RunLeafAsync();
        await run.RunLeafAsync();
        var cursor = ProjectByCommit(run.Commits).Cursor;
        cursor.Waiting.Should().BeTrue();

        var closed = MachineHistoryProjection.CloseWithFailure(cursor, Options(), Named(), Start.AddMinutes(1));

        closed.Batch.Ending!.Status.Should().Be(WorkflowExecutionStatus.Failed);
        (closed.Cursor.Ended, closed.Cursor.Waiting, closed.Cursor.Resuming, closed.Cursor.RetryEnding).Should().Be((true, false, false, null));
    }

    [Fact]
    public void A_run_that_is_ended_by_name_while_a_retry_is_pending_replaces_the_last_attempts_ending()
    {
        var retrying = Project([Started(), Ended(retry: true, status: WorkflowExecutionStatus.Failed)]).Cursor;
        retrying.RetryEnding.Should().NotBeNull();

        var closed = MachineHistoryProjection.CloseWithFailure(retrying, Options(), Named(), Start.AddSeconds(30));

        (closed.Batch.Ending!.Status, closed.Batch.Ending.ErrorMessage, closed.Batch.Ending.CompletedAtUtc)
            .Should().Be((WorkflowExecutionStatus.Failed, "the run was ended by name", Start.AddSeconds(30)));
        (closed.Cursor.Ended, closed.Cursor.RetryEnding).Should().Be((true, null));
    }

    [Fact]
    public void A_run_whose_history_is_closed_already_cannot_be_ended_by_name()
    {
        var ended = Project([Started(), Ended()]).Cursor;

        Refused(() => MachineHistoryProjection.CloseWithFailure(ended, Options(), Named(), Start)).Code.Should().Be(MachineHistoryRules.RunEnded);
    }

    [Fact]
    public async Task The_cursor_survives_json_between_commits_and_reads_back_what_it_wrote()
    {
        var wait = WaitWorlds.Chain(["a", "w"], id => id == "w", (plan, _) => plan.Trigger("w", ["k"]));
        var run = new Manual(wait.World);
        run.Begin(wait.World.Begin());
        await run.RunLeafAsync();
        await run.RunLeafAsync();

        var cursor = ProjectByCommit(run.Commits).Cursor;

        cursor.Waiting.Should().BeTrue();
        MachineHistoryCursor.FromJson(cursor.ToJson()).Should().Be(cursor);
        MachineHistoryCursor.FromJson(MachineHistoryCursor.Initial.ToJson()).Should().Be(MachineHistoryCursor.Initial);
        var retrying = Project([Started(), Ended(retry: true, status: WorkflowExecutionStatus.Failed)]).Cursor;
        MachineHistoryCursor.FromJson(retrying.ToJson()).Should().Be(retrying);
        MachineHistoryCursor.FromJson(retrying.ToJson()).RetryEnding!.Status.Should().Be(WorkflowExecutionStatus.Failed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""{"executionId":"00000000-0000-0000-0000-000000000000","attempt":0}""")]
    [InlineData("""{"executionId":"00000000-0000-0000-0000-000000000000","attempt":0,"nextSortOrder":0,"segmentSteps":0,"segmentEntries":0,"waiting":false,"resuming":false,"parked":false,"retryEnding":null,"ended":false,"extra":1}""")]
    [InlineData("""{"executionId":"00000000-0000-0000-0000-000000000000","attempt":-1,"nextSortOrder":0,"segmentSteps":0,"segmentEntries":0,"waiting":false,"resuming":false,"parked":false,"retryEnding":null,"ended":false}""")]
    [InlineData("""{"executionId":"00000000-0000-0000-0000-000000000000","attempt":0,"nextSortOrder":3,"segmentSteps":0,"segmentEntries":0,"waiting":false,"resuming":false,"parked":false,"retryEnding":null,"ended":false}""")]
    [InlineData("""{"executionId":"00000000-0000-0000-0000-000000000000","attempt":1,"nextSortOrder":0,"segmentSteps":0,"segmentEntries":0,"waiting":false,"resuming":false,"parked":false,"retryEnding":null,"ended":false}""")]
    [InlineData("""{"executionId":"33333333-3333-3333-3333-333333333333","attempt":1,"nextSortOrder":0,"segmentSteps":0,"segmentEntries":0,"waiting":false,"resuming":false,"parked":false,"retryEnding":{"status":"Exploded","message":null,"at":"2026-01-01T00:00:00+00:00"},"ended":false}""")]
    public void A_malformed_cursor_is_refused_by_name(string json) =>
        Refused(() => MachineHistoryCursor.FromJson(json)).Code.Should().Be(MachineHistoryRules.CursorMalformed);

    [Theory]
    [InlineData("""{"executionId":"33333333-3333-3333-3333-333333333333","attempt":1,"nextSortOrder":0,"segmentSteps":0,"segmentEntries":0,"waiting":false,"resuming":false,"parked":false,"retryEnding":{"status":"Failed","message":null,"at":"2026-01-01T00:00:00+00:00"},"ended":true}""", "ended, retrying and waiting at once")]
    [InlineData("""{"executionId":"33333333-3333-3333-3333-333333333333","attempt":1,"nextSortOrder":0,"segmentSteps":0,"segmentEntries":0,"waiting":true,"resuming":false,"parked":false,"retryEnding":{"status":"Failed","message":null,"at":"2026-01-01T00:00:00+00:00"},"ended":false}""", "ended, retrying and waiting at once")]
    [InlineData("""{"executionId":"33333333-3333-3333-3333-333333333333","attempt":1,"nextSortOrder":0,"segmentSteps":0,"segmentEntries":0,"waiting":false,"resuming":false,"parked":false,"retryEnding":{"status":"Succeeded","message":null,"at":"2026-01-01T00:00:00+00:00"},"ended":false}""", "did not end failed")]
    [InlineData("""{"executionId":"33333333-3333-3333-3333-333333333333","attempt":1,"nextSortOrder":0,"segmentSteps":0,"segmentEntries":0,"waiting":false,"resuming":false,"parked":false,"retryEnding":{"status":99,"message":null,"at":"2026-01-01T00:00:00+00:00"},"ended":false}""", "did not end failed")]
    [InlineData("""{"executionId":"33333333-3333-3333-3333-333333333333","attempt":1,"nextSortOrder":0,"segmentSteps":0,"segmentEntries":0,"waiting":false,"resuming":true,"parked":false,"retryEnding":null,"ended":false}""", "resumes with no node waiting")]
    public void A_cursor_that_contradicts_itself_is_refused_for_the_contradiction_it_names(string json, string reason) =>
        Refused(() => MachineHistoryCursor.FromJson(json)).Should().Match<MachineHistoryException>(
            refused => refused.Code == MachineHistoryRules.CursorMalformed && refused.Message.Contains(reason, StringComparison.Ordinal));

    [Fact]
    public void A_cursor_that_misses_a_member_is_refused_by_name()
    {
        var withoutAttempt = MachineHistoryCursor.Initial.ToJson().Replace("\"attempt\":0,", "", StringComparison.Ordinal);

        Refused(() => MachineHistoryCursor.FromJson(withoutAttempt)).Code.Should().Be(MachineHistoryRules.CursorMalformed);
    }

    [Fact]
    public void A_driver_defect_is_refused_by_a_named_code_and_nothing_is_returned()
    {
        var running = Project([Started()]).Cursor;
        var retrying = Project([Started(), Ended(retry: true, status: WorkflowExecutionStatus.Failed)]).Cursor;
        var ended = Project([Started(), Ended()]).Cursor;
        var waiting = Project([Started(), new NodeWaiting(Start, 1, MachineNodePath.Of("w"), new RunImageWaitTrigger(["k"], null, null))]).Cursor;
        var options = Options();
        var woke = new NodeWoke(Start, 1, MachineNodePath.Of("w"), MachineWakeCause.Trigger);

        (string Code, Action Act)[] cases =
        [
            (MachineHistoryRules.AttemptMismatch, () => MachineHistoryProjection.Project([Finished()], MachineHistoryCursor.Initial, options)),
            (MachineHistoryRules.AttemptMismatch, () => MachineHistoryProjection.Project([Finished(attempt: 2)], running, options)),
            (MachineHistoryRules.AttemptOutOfOrder, () => MachineHistoryProjection.Project([Started(2)], MachineHistoryCursor.Initial, options)),
            (MachineHistoryRules.AttemptOutOfOrder, () => MachineHistoryProjection.Project([Started(1)], running, options)),
            (MachineHistoryRules.AttemptOutOfOrder, () => MachineHistoryProjection.Project([Started(2)], running, options)),
            (MachineHistoryRules.AttemptOutOfOrder, () => MachineHistoryProjection.Project([Started(3)], retrying, options)),
            (MachineHistoryRules.RunMismatch, () => MachineHistoryProjection.Project([Started(2, Guid.NewGuid())], retrying, options)),
            (MachineHistoryRules.RunEnded, () => MachineHistoryProjection.Project([Finished()], ended, options)),
            (MachineHistoryRules.RunEnded, () => MachineHistoryProjection.Project([Started(2)], ended, options)),
            (MachineHistoryRules.RetryPending, () => MachineHistoryProjection.Project([Finished()], retrying, options)),
            (MachineHistoryRules.WakeWithoutWait, () => MachineHistoryProjection.Project([woke], running, options)),
            (MachineHistoryRules.EventUnknown, () => MachineHistoryProjection.Project([new StrangeEvent(Start, 1)], running, options)),
        ];

        foreach (var (code, act) in cases)
            Refused(act).Code.Should().Be(code);
        MachineHistoryProjection.Project([woke], waiting, options).Batch.Steps.Should().BeEmpty("a wake of a run that waits is not a defect");
    }

    [Fact]
    public void Options_that_cannot_record_anything_are_refused()
    {
        var zeroSteps = () => MachineHistoryProjection.Project([], MachineHistoryCursor.Initial, Options(max: 0));
        var zeroBytes = () => MachineHistoryProjection.Project([], MachineHistoryCursor.Initial, Options(payloadBytes: 0));

        zeroSteps.Should().Throw<ArgumentOutOfRangeException>();
        zeroBytes.Should().Throw<ArgumentOutOfRangeException>();
    }

    private sealed record StrangeEvent(DateTimeOffset At, int Attempt) : MachineEvent(At, Attempt);

    private sealed class Manual(CoreWorld world)
    {
        public RunImage Image { get; private set; } = null!;

        public DateTimeOffset At { get; set; } = Start;

        public List<IReadOnlyList<MachineEvent>> Commits { get; } = [];

        public void Begin(MachineRunStart start)
        {
            var step = MachineCore.Start(world.Linked, world.Policy, start, At);
            Image = step.Image;
            Commits.Add(step.Events);
        }

        public void Apply(MachineInput input)
        {
            var step = MachineCore.Apply(world.Program, world.Policy, Image, input, At);
            Image = step.Image;
            Commits.Add(step.Events);
        }

        public async Task RunLeafAsync()
        {
            var invoke = (InvokeLeaf)MachineCore.Decide(world.Program, world.Policy, Image, At);
            Apply(new LeafStarted(invoke.Node));
            Apply(await MachineReferenceDriver.RunLeafAsync(world.World, world.Process, Image, invoke));
        }
    }
}
