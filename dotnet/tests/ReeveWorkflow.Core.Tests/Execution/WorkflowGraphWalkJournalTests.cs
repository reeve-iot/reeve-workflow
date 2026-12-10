using System.Collections.Concurrent;
using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Tests.TestSupport;
using Xunit;

namespace ReeveWorkflow.Core.Tests.Execution;

public sealed class WorkflowGraphWalkJournalTests
{
    [Fact]
    public async Task A_clean_walk_numbers_its_steps_after_the_ones_already_recorded_and_tells_the_observer_around_each_block()
    {
        var walk = new Walk(Graph(("a", "test.ok", null), ("b", "test.ok", null)), debugMode: true);
        walk.Steps.Add(PriorStep());

        var outputs = await walk.RunAsync();

        outputs.Keys.Should().Equal("a", "b");
        walk.Transcript.Should().Equal(
            "started a logs=1 steps=1",
            "run a logs=1 steps=1",
            "completed a {Value=a} logs=2 steps=1",
            "started b logs=3 steps=2",
            "run b logs=3 steps=2",
            "completed b {Value=b} logs=4 steps=2",
            "log Debug a: Executing block 'test.ok'",
            "log Debug a: Block 'test.ok' completed with 1 outputs.",
            "log Debug b: Executing block 'test.ok'",
            "log Debug b: Block 'test.ok' completed with 1 outputs.",
            "step a Succeeded #1 out={\"Value\":\"a\"}",
            "step b Succeeded #2 out={\"Value\":\"b\"}");
    }

    [Fact]
    public async Task A_failure_under_FailWorkflow_logs_tells_the_observer_records_a_failed_step_and_stops_the_walk()
    {
        var walk = new Walk(Graph(("a", "test.fail", null), ("b", "test.ok", null)));

        var run = walk.RunAsync;

        var thrown = await run.Should().ThrowAsync<WorkflowNodeExecutionException>();
        thrown.Which.NodeId.Should().Be("a");
        thrown.Which.InnerException.Should().BeOfType<InvalidOperationException>();
        walk.Transcript.Should().Equal(
            "started a logs=0 steps=0",
            "run a logs=0 steps=0",
            "failed a boom logs=1 steps=0",
            "log Error a: Block 'test.fail' failed with error (FailWorkflow policy): boom",
            "step a Failed #0 err=boom stack=True json={caughtBy=,policy=FailWorkflow}");
        walk.Metrics.Should().Equal("test.fail FailWorkflow caught=False InvalidOperationException");
    }

    [Fact]
    public async Task ContinueWithDefault_keeps_the_stated_defaults_as_the_node_s_outputs_and_the_walk_goes_on()
    {
        var walk = new Walk(Graph(("a", "test.fail", new NodeErrorConfig(NodeErrorPolicy.ContinueWithDefault, "{\"Value\":\"fallback\"}")),
            ("b", "test.ok", null)));

        var outputs = await walk.RunAsync();

        outputs["a"].Should().Equal(new Dictionary<string, object?> { ["Value"] = "fallback" });
        walk.Transcript.Should().Equal(
            "started a logs=0 steps=0",
            "run a logs=0 steps=0",
            "completed a {Value=fallback} logs=1 steps=0",
            "started b logs=1 steps=1",
            "run b logs=1 steps=1",
            "completed b {Value=b} logs=1 steps=1",
            "log Warning a: Block 'test.fail' failed with error (ContinueWithDefault policy): boom. Using default output.",
            "step a Succeeded #0 out={\"Value\":\"fallback\"} json={caughtBy=errorPolicy,policy=ContinueWithDefault}",
            "step b Succeeded #1 out={\"Value\":\"b\"}");
        walk.Metrics.Should().Equal("test.fail ContinueWithDefault caught=True InvalidOperationException");
    }

    [Fact]
    public async Task ContinueWithDefault_with_defaults_that_do_not_read_says_so_after_the_failure_and_keeps_nothing()
    {
        var walk = new Walk(Graph(("a", "test.fail", new NodeErrorConfig(NodeErrorPolicy.ContinueWithDefault, "{not json"))));

        var outputs = await walk.RunAsync();

        outputs["a"].Should().BeEmpty();
        walk.Transcript.Select(line => line.Split(':')[0]).Should().Equal(
            "started a logs=0 steps=0",
            "run a logs=0 steps=0",
            "completed a {} logs=2 steps=0",
            "log Warning a",
            "log Warning a",
            "step a Succeeded #0 json={caughtBy=errorPolicy,policy=ContinueWithDefault}");
        walk.Logs[1].Message.Should().StartWith("Failed to parse DefaultOutputJson: ").And.EndWith(". Using empty outputs.");
    }

    [Fact]
    public async Task EmitError_puts_the_failure_on_the_error_output_and_the_walk_goes_on()
    {
        var walk = new Walk(Graph(("a", "test.fail", new NodeErrorConfig(NodeErrorPolicy.EmitError)), ("b", "test.ok", null)));

        var outputs = await walk.RunAsync();

        var error = (IReadOnlyDictionary<string, object?>)outputs["a"]["_error"]!;
        error.Keys.Should().Equal("message", "blockTypeId", "exceptionType", "nodeId", "timestampUtc", "code");
        error["message"].Should().Be("boom");
        error["blockTypeId"].Should().Be("test.fail");
        error["exceptionType"].Should().Be("InvalidOperationException");
        error["nodeId"].Should().Be("a");
        error["code"].Should().Be(WorkflowErrorCodes.BlockFailed);
        walk.Transcript.Select(line => line.Split(" out=")[0]).Should().Equal(
            "started a logs=0 steps=0",
            "run a logs=0 steps=0",
            "completed a {_error} logs=1 steps=0",
            "started b logs=1 steps=1",
            "run b logs=1 steps=1",
            "completed b {Value=b} logs=1 steps=1",
            "log Warning a: Block 'test.fail' failed with error (EmitError policy): boom. Emitting error output.",
            "step a Succeeded #0",
            "step b Succeeded #1");
    }

    [Fact]
    public async Task EmitError_carries_the_category_of_a_coded_failure()
    {
        var walk = new Walk(Graph(("a", "test.coded", new NodeErrorConfig(NodeErrorPolicy.EmitError))));

        var outputs = await walk.RunAsync();

        var error = (IReadOnlyDictionary<string, object?>)outputs["a"]["_error"]!;
        error.Keys.Should().Equal("message", "blockTypeId", "exceptionType", "nodeId", "timestampUtc", "code", "category");
        error["code"].Should().Be("test-code");
        error["category"].Should().Be("test-category");
    }

    [Fact]
    public async Task Skip_records_a_skipped_step_and_says_so_for_every_node_downstream_while_others_run()
    {
        var walk = new Walk(Graph(("a", "test.fail", new NodeErrorConfig(NodeErrorPolicy.Skip)), ("b", "test.ok", null),
            ("c", "test.ok", null)), edges: [("a", "b")]);

        var outputs = await walk.RunAsync();

        outputs.Keys.Should().Equal("c");
        walk.Transcript.Should().Equal(
            "started a logs=0 steps=0",
            "run a logs=0 steps=0",
            "completed a {} logs=1 steps=0",
            "started c logs=1 steps=1",
            "run c logs=1 steps=1",
            "completed c {Value=c} logs=1 steps=1",
            "log Warning a: Block 'test.fail' failed with error (Skip policy): boom. Skipping node and downstream nodes.",
            "log Warning b: Node skipped due to upstream error policy.",
            "step a Skipped #0 err=boom stack=True json={caughtBy=errorPolicy,policy=Skip}",
            "step c Succeeded #1 out={\"Value\":\"c\"}");
    }

    [Fact]
    public async Task A_failure_that_describes_the_run_passes_every_error_policy_and_only_the_observer_hears_of_it()
    {
        var walk = new Walk(Graph(("a", "test.invalid", new NodeErrorConfig(NodeErrorPolicy.ContinueWithDefault))));

        var run = walk.RunAsync;

        await run.Should().ThrowAsync<InvalidWorkflowDefinitionException>().WithMessage("*from the block*");
        walk.Transcript.Should().Equal(
            "started a logs=0 steps=0",
            "run a logs=0 steps=0",
            "failed a The workflow is invalid: from the block logs=0 steps=0");
        walk.Metrics.Should().BeEmpty();
    }

    [Fact]
    public async Task A_cancelled_block_is_neither_failed_nor_recorded()
    {
        var walk = new Walk(Graph(("a", "test.cancel", new NodeErrorConfig(NodeErrorPolicy.EmitError))));

        var run = walk.RunAsync;

        await run.Should().ThrowAsync<OperationCanceledException>();
        walk.Transcript.Should().Equal(
            "started a logs=0 steps=0",
            "run a logs=0 steps=0");
    }

    [Fact]
    public async Task A_refused_input_goes_through_the_error_policy_without_running_the_block()
    {
        var walk = new Walk(Graph(("a", "test.required", new NodeErrorConfig(NodeErrorPolicy.EmitError))));

        var outputs = await walk.RunAsync();

        var error = (IReadOnlyDictionary<string, object?>)outputs["a"]["_error"]!;
        error["exceptionType"].Should().Be(nameof(WorkflowRequiredInputAbsentException));
        walk.Transcript.Select(line => line.Split(" out=")[0].Split(':')[0]).Should().Equal(
            "started a logs=0 steps=0",
            "completed a {_error} logs=1 steps=0",
            "log Warning a",
            "step a Succeeded #0");
    }

    [Fact]
    public async Task A_block_type_the_walk_cannot_find_is_logged_and_refused_before_the_observer_hears_of_the_node()
    {
        var walk = new Walk(Graph(("a", "test.ok", null), ("b", "test.gone", null)), executeWith: new Registry(withGone: false));

        var run = walk.RunAsync;

        (await run.Should().ThrowAsync<InvalidBlockTypeException>()).Which.BlockTypeId.Should().Be("test.gone");
        walk.Transcript.Should().Equal(
            "started a logs=0 steps=0",
            "run a logs=0 steps=0",
            "completed a {Value=a} logs=0 steps=0",
            "log Error b: Block type 'test.gone' not found.",
            "step a Succeeded #0 out={\"Value\":\"a\"}");
    }

    [Fact]
    public async Task A_block_that_asks_to_wait_on_the_root_canvas_records_a_suspended_step_and_parks_the_run()
    {
        var walk = new Walk(Graph(("a", "test.ok", null), ("b", "test.park", null), ("c", "test.ok", null)));

        var run = walk.RunAsync;

        var parked = (await run.Should().ThrowAsync<SuspendedWorkflowException>()).Which;
        parked.BlockId.Should().Be("b");
        parked.ExecutionId.Should().Be(walk.ExecutionId);
        parked.WorkflowId.Should().Be(walk.WorkflowId);
        parked.SuspendResult.Kind.Should().Be(WorkflowSuspensionKind.WaitForTrigger);
        using (var payload = System.Text.Json.JsonDocument.Parse(parked.StatePayloadJson))
            payload.RootElement.GetProperty("PreviousOutputsJson").GetString().Should().Be("{\"a\":{\"Value\":\"a\"}}");
        parked.RecordedStep.Should().BeSameAs(walk.Steps[^1]);
        walk.Transcript.Should().Equal(
            "started a logs=0 steps=0",
            "run a logs=0 steps=0",
            "completed a {Value=a} logs=0 steps=0",
            "started b logs=0 steps=1",
            "run b logs=0 steps=1",
            "log Info b: Block 'test.park' requested suspension.",
            "step a Succeeded #0 out={\"Value\":\"a\"}",
            "step b Succeeded #1 out={\"outcome\":\"suspended\"}");
    }

    [Fact]
    public async Task The_block_span_carries_the_node_and_what_its_failure_policy_did()
    {
        var spans = new ConcurrentQueue<Activity>();
        using var source = new WorkflowActivitySource(new WorkflowTracingOptions { ActivitySourceName = $"walk-journal-{Guid.NewGuid():N}" });
        using var listener = new ActivityListener
        {
            ShouldListenTo = candidate => candidate.Name == source.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = spans.Enqueue
        };
        ActivitySource.AddActivityListener(listener);
        var walk = new Walk(Graph(("a", "test.ok", null), ("b", "test.fail", new NodeErrorConfig(NodeErrorPolicy.EmitError))),
            activitySource: source);

        await walk.RunAsync();

        var recorded = spans.ToArray();
        recorded.Select(span => span.OperationName).Should().Equal("workflow.block.execute", "workflow.block.execute");
        recorded[0].Tags.Should().Equal(
            new KeyValuePair<string, string?>("workflow.id", walk.WorkflowId.ToString()),
            new KeyValuePair<string, string?>("workflow.execution.id", walk.ExecutionId.ToString()),
            new KeyValuePair<string, string?>("workflow.node.id", "a"),
            new KeyValuePair<string, string?>("workflow.node.block_type_id", "test.ok"),
            new KeyValuePair<string, string?>("workflow.block.display_name", "test.ok"));
        recorded[0].GetTagItem("workflow.depth").Should().Be(1);
        recorded[0].GetTagItem("workflow.outputs.count").Should().Be(1);
        recorded[0].Status.Should().Be(ActivityStatusCode.Unset);
        recorded[1].GetTagItem("workflow.node.id").Should().Be("b");
        recorded[1].Status.Should().Be(ActivityStatusCode.Error);
        recorded[1].StatusDescription.Should().Be("boom");
        recorded[1].GetTagItem("workflow.node.error_policy").Should().Be("EmitError");
        recorded[1].GetTagItem("workflow.node.error_caught").Should().Be(true);
        recorded[1].GetTagItem("workflow.outputs.count").Should().BeNull();
        recorded[1].Events.Should().ContainSingle().Which.Name.Should().Be("exception");
    }

    [Fact]
    public async Task A_root_walk_no_runner_began_keeps_one_record_of_its_writes_from_node_to_node()
    {
        var runState = new MemoryRunState();
        var transitions = new List<string>();
        runState.OnTransition = request => transitions.Add(request.CurrentBlockPath);
        var stateExecutionId = await runState.BeginAsync(new WorkflowRunStateBegin
        {
            WorkflowId = Guid.NewGuid(), WorkflowVersion = 1, VariablesJson = "{}", OwnedByReplicaId = "replica-1"
        }, CancellationToken.None);
        var blocks = new Registry(withGone: true);
        var definition = Graph(("a", "test.ok", null), ("b", "test.ok", null), ("c", "test.ok", null));
        blocks.Walk = new Walk(definition);
        var executor = new WorkflowGraphExecutor(blocks, NullLoggerFactory.Instance, new RecordingMetrics([]),
            new RecordingObserver(blocks.Walk), NullHelperResolver.Instance,
            new WorkflowGraphExecutorOptions { RunStateWriteMode = RunStateWriteMode.BeforeNonIdempotentOnly },
            transitions: new WorkflowTransitionRecorder(runState, NullLogger.Instance,
                new WorkflowTransitionOptions { ReplicaId = "replica-1" }));

        await executor.ExecuteGraphAsync([], Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), EmptyServices.Instance,
            [], [], WorkflowTraceMode.None, false, null, null, depth: 0, visitedNodeIds: [], isInsideTryCatch: false,
            inputParametersForRun: null, triggerIdForRun: null, triggerEnvelopeForRun: null,
            cancellationToken: CancellationToken.None, compiled: TestPrograms.Walk(definition, blocks),
            stateExecutionId: stateExecutionId);

        transitions.Should().Equal(["a"],
            "the walk keeps the record its first node made, so later idempotent nodes see that a write already landed");
    }

    [Fact]
    public async Task The_debug_hook_is_asked_before_every_node_the_walk_enters_and_each_ask_is_counted()
    {
        var hook = new RecordingDebugHook();
        var counter = new DebugPausedCounter();
        var walk = new Walk(Graph(("a", "test.ok", null), ("b", "test.ok", null), ("c", "test.ok", null)))
        {
            DebugHook = hook,
            DebugCounter = counter,
            Executed = new() { ["b"] = new Dictionary<string, object?> { ["Value"] = "earlier" } }
        };
        hook.Walk = walk;

        await walk.RunAsync();

        counter.Value.Should().Be(2, "the node that already ran is not entered, so it is not asked about");
        walk.Transcript.Take(6).Should().Equal(
            "hook a logs=0 steps=0",
            "started a logs=0 steps=0",
            "run a logs=0 steps=0",
            "completed a {Value=a} logs=0 steps=0",
            "hook c logs=0 steps=1",
            "started c logs=0 steps=1");
    }

    [Fact]
    public async Task A_failure_carried_over_from_a_resumed_run_wins_over_a_refusal_of_the_node_s_own_inputs()
    {
        var walk = new Walk(Graph(("a", "test.required", new NodeErrorConfig(NodeErrorPolicy.EmitError))));
        WorkflowResumedFailure.Swap(new WorkflowResumedFailure.Armed(walk.ExecutionId, "a",
            new WorkflowResumedFaultException("resumed-code", null, "failed before the restart")));
        try
        {
            var outputs = await walk.RunAsync();

            var error = (IReadOnlyDictionary<string, object?>)outputs["a"]["_error"]!;
            error["exceptionType"].Should().Be(nameof(WorkflowResumedFaultException),
                "the node's required input is absent too, and the failure the run carried over is the one it reports");
            error["code"].Should().Be("resumed-code");
            walk.Transcript.Should().NotContain(line => line.StartsWith("run ", StringComparison.Ordinal));
        }
        finally
        {
            WorkflowResumedFailure.Swap(null);
        }
    }

    [Fact]
    public async Task A_checkpoint_written_inside_a_container_after_a_root_node_was_skipped_says_the_run_skipped_a_node()
    {
        var world = new DurableSleepWorld { ParkWhenAtLeast = null };
        var written = new List<(string Path, string Checkpoint)>();
        world.RunState.OnTransition = request =>
        {
            if (request is { FromStatus: WorkflowRunStateStatus.Running, ToStatus: WorkflowRunStateStatus.Running })
                written.Add((request.CurrentBlockPath, request.VariablesJson));
        };
        using var engine = world.Engine();

        await engine.ExecuteAsync(world.AddRaw(SkipThenContainer), null, null);

        written.Select(w => w.Path).Should().Equal("boom", "box", "inner");
        WorkflowRunCheckpoint.Read(written[2].Checkpoint)!.NotReenterableBecause.Should().Be(WorkflowRunCheckpoint.SkippedANode,
            "a recovery that re-entered the container would run the skipped node's descendants it never ran");
    }

    private static readonly string SkipThenContainer = System.Text.Json.JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "start", blockTypeId = WorkflowGraphHelpers.WorkflowInputBlockTypeId, position = new { x = 0, y = 0 }, configuration = new { } },
            new
            {
                id = "boom", blockTypeId = DurableSleepWorld.BoomType, position = new { x = 0, y = 0 }, configuration = new { },
                errorPolicy = new { policy = nameof(NodeErrorPolicy.Skip) }
            },
            new
            {
                id = "box", blockTypeId = DurableSleepWorld.CatchType,
                subCanvases = new Dictionary<string, object>
                {
                    ["Try"] = new
                    {
                        nodes = new object[]
                        {
                            new { id = "tin", blockTypeId = WorkflowGraphHelpers.WorkflowInputBlockTypeId, position = new { x = 0, y = 0 }, configuration = new { } },
                            new { id = "inner", blockTypeId = DurableSleepWorld.SideType, position = new { x = 0, y = 0 }, configuration = new { } }
                        },
                        edges = new object[] { new { id = "tin-inner", sourceNodeId = "tin", targetNodeId = "inner", mappings = new { } } }
                    },
                    ["Catch"] = new
                    {
                        nodes = new object[]
                        {
                            new { id = "cin", blockTypeId = WorkflowGraphHelpers.WorkflowInputBlockTypeId, position = new { x = 0, y = 0 }, configuration = new { } }
                        },
                        edges = Array.Empty<object>()
                    }
                }, position = new { x = 0, y = 0 }, configuration = new { }
            }
        },
        edges = new object[]
        {
            new { id = "start-boom", sourceNodeId = "start", targetNodeId = "boom", mappings = new { } },
            new { id = "start-box", sourceNodeId = "start", targetNodeId = "box", mappings = new { } }
        }
    });

    private static WorkflowExecutionStep PriorStep() => new(Guid.NewGuid(), Guid.NewGuid(), "earlier", "test.ok",
        DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 0, WorkflowExecutionStepStatus.Succeeded, 0, null, null, null, null);

    private static WorkflowDefinition Graph(params (string Id, string BlockTypeId, NodeErrorConfig? Policy)[] nodes) => new()
    {
        Nodes = [.. nodes.Select(n => new WorkflowNodeDefinition
        {
            Id = n.Id, BlockTypeId = n.BlockTypeId, ErrorPolicy = n.Policy ?? new NodeErrorConfig()
        })],
        Edges = []
    };

    private sealed class Walk
    {
        private readonly WorkflowDefinition definition;
        private readonly bool debugMode;
        private readonly Registry compileWith = new(withGone: true);
        private readonly Registry executeWith;
        private readonly WorkflowActivitySource? activitySource;

        public Walk(WorkflowDefinition definition, bool debugMode = false, (string From, string To)[]? edges = null,
            Registry? executeWith = null, WorkflowActivitySource? activitySource = null)
        {
            definition.Edges = [.. (edges ?? []).Select(e => new WorkflowConnectionDefinition
            {
                Id = $"{e.From}-{e.To}", SourceNodeId = e.From, TargetNodeId = e.To, Mappings = null
            })];
            this.definition = definition;
            this.debugMode = debugMode;
            this.executeWith = executeWith ?? compileWith;
            this.activitySource = activitySource;
            this.executeWith.Walk = this;
        }

        public Guid WorkflowId { get; } = Guid.NewGuid();
        public Guid ExecutionId { get; } = Guid.NewGuid();
        public List<WorkflowExecutionLogEntry> Logs { get; } = [];
        public List<WorkflowExecutionStep> Steps { get; } = [];
        public List<string> Events { get; } = [];
        public List<string> Metrics { get; } = [];

        public IEnumerable<string> Transcript => Interleaved();

        private readonly List<(int Logs, int Steps, string Line)> marks = [];

        public void Mark(string line) => marks.Add((Logs.Count, Steps.Count, $"{line} logs={Logs.Count} steps={Steps.Count}"));

        public IWorkflowDebugHook? DebugHook { get; init; }

        public DebugPausedCounter? DebugCounter { get; init; }

        public Dictionary<string, IReadOnlyDictionary<string, object?>> Executed { get; init; } = [];

        public async Task<Dictionary<string, IReadOnlyDictionary<string, object?>>> RunAsync()
        {
            var executor = new WorkflowGraphExecutor(executeWith, NullLoggerFactory.Instance, new RecordingMetrics(Metrics),
                new RecordingObserver(this), NullHelperResolver.Instance, activitySource: activitySource);
            return await executor.ExecuteGraphAsync(Executed, WorkflowId, ExecutionId, Guid.NewGuid(), EmptyServices.Instance,
                Logs, Steps, WorkflowTraceMode.Full, debugMode, null, null, depth: definition.Nodes.Any(n => n.BlockTypeId == "test.park") ? 0 : 1,
                visitedNodeIds: [], isInsideTryCatch: false, inputParametersForRun: null, triggerIdForRun: null,
                triggerEnvelopeForRun: null, cancellationToken: CancellationToken.None,
                compiled: TestPrograms.Walk(definition, compileWith), debugHook: DebugHook, debugCounter: DebugCounter);
        }

        private IEnumerable<string> Interleaved() =>
            marks.Select(mark => mark.Line)
                .Concat(Logs.Select(LogLine))
                .Concat(Steps.Where(step => step.NodeId != "earlier").Select(StepLine));

        private static string LogLine(WorkflowExecutionLogEntry entry) => $"log {entry.Level} {entry.NodeId}: {entry.Message}";

        private static string StepLine(WorkflowExecutionStep step)
        {
            var parts = new List<string> { $"step {step.NodeId} {step.Status} #{step.SortOrder}" };
            if (step.OutputsJson is { } outputs)
                parts.Add($"out={outputs}");
            if (step.ErrorMessage is { } message)
                parts.Add($"err={message}");
            if (step.ErrorMessage is not null)
                parts.Add($"stack={step.ErrorStackTrace is not null}");
            if (step.ErrorJson is { } json && !json.Contains("\"_error\"", StringComparison.Ordinal))
                parts.Add($"json={{caughtBy={Field(json, "caughtBy")},policy={Field(json, "policy")}}}");
            return string.Join(' ', parts);
        }

        private static string Field(string json, string name)
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty(name, out var value) ? value.ToString() : "?";
        }
    }

    private sealed class RecordingObserver(Walk walk) : IWorkflowNodeObserver
    {
        public Task NotifyNodeStartedAsync(Guid workflowId, Guid executionId, string nodeId,
            IReadOnlyDictionary<string, object?> inputs, CancellationToken cancellationToken = default)
        {
            walk.Mark($"started {nodeId}");
            return Task.CompletedTask;
        }

        public Task NotifyNodeCompletedAsync(Guid workflowId, Guid executionId, string nodeId,
            IReadOnlyDictionary<string, object?> inputs, IReadOnlyDictionary<string, object?> outputs,
            long durationMs, CancellationToken cancellationToken = default)
        {
            var shown = string.Join(',', outputs.Select(o => o.Value is string text ? $"{o.Key}={text}" : o.Key));
            walk.Mark($"completed {nodeId} {{{shown}}}");
            return Task.CompletedTask;
        }

        public Task NotifyNodeFailedAsync(Guid workflowId, Guid executionId, string nodeId,
            IReadOnlyDictionary<string, object?> inputs, string error, long durationMs, CancellationToken cancellationToken = default)
        {
            walk.Mark($"failed {nodeId} {error}");
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingDebugHook : IWorkflowDebugHook
    {
        public Walk? Walk { get; set; }

        public CancellationToken KillToken => CancellationToken.None;

        public Task OnNodeAsync(string nodeId, IReadOnlyDictionary<string, object?> inputs,
            IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> allOutputs, CancellationToken cancellationToken)
        {
            Walk!.Mark($"hook {nodeId}");
            return Task.CompletedTask;
        }

        public Task OnNodeCompletedAsync(string nodeId, IReadOnlyDictionary<string, object?> outputs,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class RecordingMetrics(List<string> recorded) : IWorkflowMetrics
    {
        public void RecordNodeError(string blockType, string policy, bool caught, string exceptionType) =>
            recorded.Add($"{blockType} {policy} caught={caught} {exceptionType}");

        public void RecordExecutionStarted() { }
        public void RecordExecutionCompleted(string status, double durationSeconds, string? triggerType = null) { }
        public void RecordSupersession(Guid workflowId, string mode, string outcome) { }
        public void RecordDebugSession(string outcome) { }
        public void RecordDebugPauseDuration(double durationSeconds) { }
        public void RecordSuspensionStarted(string kind) { }
        public void RecordSuspensionResolved(string kind, string outcome, double durationSeconds) { }
    }

    private sealed class Registry(bool withGone) : IWorkflowBlocks
    {
        public Walk? Walk { get; set; }

        public IWorkflowBlockFactory? Find(string blockTypeId) => blockTypeId switch
        {
            "test.gone" when !withGone => null,
            "test.ok" or "test.fail" or "test.coded" or "test.invalid" or "test.cancel" or "test.park" or "test.required" or "test.gone"
                => new Factory(blockTypeId, this),
            _ => null
        };

        public bool ContainsPrivilegedBlock(string? definitionJson) => false;
        public IReadOnlyCollection<IWorkflowBlockFactory> GetAll() => [];
    }

    private sealed class Factory(string blockTypeId, Registry registry) : IWorkflowBlockFactory
    {
        public string BlockTypeId => blockTypeId;
        public string DisplayName => blockTypeId;
        public string Description => string.Empty;
        public string Category => "test";
        public bool IsIdempotent => true;

        public IReadOnlyCollection<BlockPortDefinition> Inputs => blockTypeId == "test.required"
            ? [new BlockPortDefinition("Needed", "Needed", PortValueType.String, IsRequired: true)]
            : [];

        public IReadOnlyCollection<BlockPortDefinition> Outputs => [new BlockPortDefinition("Value", "Value", PortValueType.String, false)];
        public IWorkflowBlockPlugin Create() => new Plugin(blockTypeId, registry.Walk!);
    }

    private sealed class Plugin(string blockTypeId, Walk walk) : IWorkflowBlockPlugin
    {
        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(IReadOnlyDictionary<string, object?> inputs,
            WorkflowBlockContext context, CancellationToken cancellationToken)
        {
            walk.Mark($"run {context.NodeId}");
            return blockTypeId switch
            {
                "test.fail" => throw new InvalidOperationException("boom"),
                "test.coded" => throw new WorkflowResumedFaultException("test-code", "test-category", "coded"),
                "test.invalid" => throw new InvalidWorkflowDefinitionException("from the block"),
                "test.cancel" => throw new OperationCanceledException(),
                "test.park" => throw new WorkflowSuspendException(new SuspendResult(
                    WorkflowSuspensionKind.WaitForTrigger, "{}", DateTimeOffset.UnixEpoch.AddYears(60))),
                _ => Task.FromResult<IReadOnlyDictionary<string, object?>>(
                    new Dictionary<string, object?> { ["Value"] = context.NodeId })
            };
        }
    }

    private sealed class EmptyServices : IServiceProvider
    {
        public static readonly EmptyServices Instance = new();
        public object? GetService(Type serviceType) => null;
    }
}
