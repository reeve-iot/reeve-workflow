using AwesomeAssertions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using ReeveWorkflow.Machine.Tests.Leaf;
using static ReeveWorkflow.Machine.Tests.Core.CoreWorld;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineHarnessTests
{
    internal static MachineScenario Chain3(bool idempotent = true) => new("chain of three", () =>
    {
        var world = Chain(["a", "b", "c"], idempotent: idempotent);
        return world.World.WithStart(world.Begin());
    });

    private class DelegatingCore : IMachineCore
    {
        protected IMachineCore Inner { get; } = MachineCoreAdapter.Instance;

        public virtual MachineStep Start(MachineLinkedStart linked, MachineBlockPolicy policy, MachineRunStart start, DateTimeOffset now) =>
            Inner.Start(linked, policy, start, now);

        public virtual MachineAction Decide(MachineProgram program, MachineBlockPolicy policy, RunImage image, DateTimeOffset now) =>
            Inner.Decide(program, policy, image, now);

        public virtual MachineStep Apply(MachineProgram program, MachineBlockPolicy policy, RunImage image, MachineInput input, DateTimeOffset now) =>
            Inner.Apply(program, policy, image, input, now);
    }

    private sealed class KeepsTheResultInAField : DelegatingCore
    {
        private IReadOnlyList<RunImageLiveValue> held = [];

        private static bool HoldsTheResult(RunImageLiveValue value) => value.Node.ToMachine().NodeId == "c";

        private MachineStep Strip(MachineStep step)
        {
            var kept = step.Image.LiveValues.Where(HoldsTheResult).ToList();
            if (kept.Count > 0)
                held = kept;
            return step with { Image = step.Image with { LiveValues = [.. step.Image.LiveValues.Where(value => !HoldsTheResult(value))] } };
        }

        private RunImage Restore(RunImage image) =>
            held.Count == 0 || image.LiveValues.Any(HoldsTheResult) ? image : image with { LiveValues = [.. image.LiveValues, .. held] };

        public override MachineStep Start(MachineLinkedStart linked, MachineBlockPolicy policy, MachineRunStart start, DateTimeOffset now) =>
            Strip(base.Start(linked, policy, start, now));

        public override MachineAction Decide(MachineProgram program, MachineBlockPolicy policy, RunImage image, DateTimeOffset now) =>
            base.Decide(program, policy, Restore(image), now);

        public override MachineStep Apply(MachineProgram program, MachineBlockPolicy policy, RunImage image, MachineInput input, DateTimeOffset now) =>
            Strip(base.Apply(program, policy, Restore(image), input, now));
    }

    private sealed class RunsAnyLeafAgainOnRecovery : DelegatingCore
    {
        public override MachineAction Decide(MachineProgram program, MachineBlockPolicy policy, RunImage image, DateTimeOffset now)
        {
            if (image.Pending is not RunImageStarted started)
                return base.Decide(program, policy, image, now);
            var leaf = program.LeafOf(started.Node.ToMachine())!;
            return new InvokeLeaf(leaf.Node, leaf.BlockTypeId, TimeSpan.FromSeconds(30), 0, true);
        }

        public override MachineStep Apply(MachineProgram program, MachineBlockPolicy policy, RunImage image, MachineInput input, DateTimeOffset now) =>
            base.Apply(program, policy, input is LeafStarted && image.Pending is RunImageStarted ? image with { Pending = new RunImageNotPending() } : image, input, now);
    }

    private sealed class ChangesAnOutput : DelegatingCore
    {
        public override MachineStep Apply(MachineProgram program, MachineBlockPolicy policy, RunImage image, MachineInput input, DateTimeOffset now)
        {
            if (input is not LeafCompleted completed || image.Pending is not RunImageStarted started)
                return base.Apply(program, policy, image, input, now);
            var changed = completed.Outputs.ToDictionary(entry => entry.Key, entry => (object?)(entry.Value.GetString() + "!"));
            var outputs = RunImageValues.Canonicalize(program, started.Node.ToMachine(), changed);
            return base.Apply(program, policy, image, completed with { Outputs = outputs.Json }, now);
        }
    }

    private sealed class SkipsLogLines : DelegatingCore
    {
        public override MachineStep Apply(MachineProgram program, MachineBlockPolicy policy, RunImage image, MachineInput input, DateTimeOffset now)
        {
            var step = base.Apply(program, policy, image, input, now);
            return step with { Events = [.. step.Events.Where(machineEvent => machineEvent is not NodeLogged)] };
        }
    }

    private sealed class CountsStartsInAField : DelegatingCore
    {
        private int starts;

        public override MachineStep Apply(MachineProgram program, MachineBlockPolicy policy, RunImage image, MachineInput input, DateTimeOffset now)
        {
            var step = base.Apply(program, policy, image, input, now);
            if (input is not LeafStarted started)
                return step;
            var leaf = program.LeafOf(started.Node)!;
            return step with
            {
                Events = [.. step.Events, new NodeLogged(now, image.Clock.Attempt, leaf.Node, leaf.BlockTypeId, LogEntryLevel.Info, $"start {++starts}", null)],
            };
        }
    }

    private sealed class RepeatsAnEffectOnceAfterAResume(Func<RecordingLedger> ledger) : DelegatingCore
    {
        private bool decided;

        public override MachineAction Decide(MachineProgram program, MachineBlockPolicy policy, RunImage image, DateTimeOffset now)
        {
            if (!decided && image.Ip > 0)
                ledger().Record("a", ExecutionId, new Dictionary<string, object?>(), CancellationToken.None);
            decided = true;
            return base.Decide(program, policy, image, now);
        }
    }

    private sealed class StampsACounterFromAFieldIntoTheImage : DelegatingCore
    {
        private int applied;

        public override MachineStep Apply(MachineProgram program, MachineBlockPolicy policy, RunImage image, MachineInput input, DateTimeOffset now)
        {
            var step = base.Apply(program, policy, image, input, now);
            return step with { Image = step.Image with { Run = step.Image.Run with { InitialDelayMs = ++applied } } };
        }
    }

    private sealed class ComputesTheBackoffWakeFromAField : DelegatingCore
    {
        private DateTimeOffset? appliedAt;

        public override MachineStep Apply(MachineProgram program, MachineBlockPolicy policy, RunImage image, MachineInput input, DateTimeOffset now)
        {
            appliedAt = now;
            return base.Apply(program, policy, image, input, now);
        }

        public override MachineAction Decide(MachineProgram program, MachineBlockPolicy policy, RunImage image, DateTimeOffset now) =>
            base.Decide(program, policy, image, now) is Wait { Kind: MachineWaitKind.Backoff } wait
                ? wait with { WakeAt = (appliedAt ?? now) + TimeSpan.FromSeconds(2) }
                : base.Decide(program, policy, image, now);
    }

    private sealed class FailsTheDefaultPath : DelegatingCore
    {
        public override MachineStep Apply(MachineProgram program, MachineBlockPolicy policy, RunImage image, MachineInput input, DateTimeOffset now) =>
            base.Apply(program, policy, image, input is LeafFailed { Error.ExceptionType: nameof(TaskCanceledException) } failed
                ? failed with { Error = failed.Error with { EscapesPolicy = true } }
                : input, now);
    }

    private sealed class LogsWhenItEndsARecovery : DelegatingCore
    {
        public override MachineStep Apply(MachineProgram program, MachineBlockPolicy policy, RunImage image, MachineInput input, DateTimeOffset now)
        {
            var step = base.Apply(program, policy, image, input, now);
            if (input is not LeafFailed { Error.Code: WorkflowRunRecoverySweep.NotIdempotentReason })
                return step;
            var leaf = program.LeafOf(((RunImageStarted)image.Pending).Node.ToMachine())!;
            return step with { Events = [new NodeLogged(now, image.Clock.Attempt, leaf.Node, leaf.BlockTypeId, LogEntryLevel.Error, "recovery refused", null), .. step.Events] };
        }
    }

    private sealed class DivergesFromTheSecondAttempt : DelegatingCore
    {
        public override MachineStep Apply(MachineProgram program, MachineBlockPolicy policy, RunImage image, MachineInput input, DateTimeOffset now)
        {
            var step = base.Apply(program, policy, image, input, now);
            if (input is not LeafStarted started || image.Clock.Attempt < 2)
                return step;
            var leaf = program.LeafOf(started.Node)!;
            return step with { Events = [.. step.Events, new NodeLogged(now, image.Clock.Attempt, leaf.Node, leaf.BlockTypeId, LogEntryLevel.Info, "later attempt", null)] };
        }
    }

    private sealed class FinishesTheLeafItCouldNotRecover : DelegatingCore
    {
        public override MachineStep Apply(MachineProgram program, MachineBlockPolicy policy, RunImage image, MachineInput input, DateTimeOffset now)
        {
            var step = base.Apply(program, policy, image, input, now);
            if (input is not LeafFailed { Error.Code: WorkflowRunRecoverySweep.NotIdempotentReason })
                return step;
            var leaf = program.LeafOf(((RunImageStarted)image.Pending).Node.ToMachine())!;
            var finished = new NodeFinished(now, image.Clock.Attempt, leaf.Node, leaf.BlockTypeId, WorkflowExecutionStepStatus.Failed, now, now, 0, null, null, null);
            return step with { Events = [finished, .. step.Events] };
        }
    }

    private sealed class StampsTheImageOnlyWhenItRecovers : DelegatingCore
    {
        public override MachineStep Apply(MachineProgram program, MachineBlockPolicy policy, RunImage image, MachineInput input, DateTimeOffset now)
        {
            var step = base.Apply(program, policy, image, input, now);
            return input is LeafStarted && image.Pending is RunImageStarted
                ? step with { Image = step.Image with { Run = step.Image.Run with { InitialDelayMs = 7 } } }
                : step;
        }
    }

    private sealed class StampsTheImageWhenItRefusesARecovery : DelegatingCore
    {
        public override MachineStep Apply(MachineProgram program, MachineBlockPolicy policy, RunImage image, MachineInput input, DateTimeOffset now)
        {
            var step = base.Apply(program, policy, image, input, now);
            return input is LeafFailed { Error.Code: WorkflowRunRecoverySweep.NotIdempotentReason }
                ? step with { Image = step.Image with { Run = step.Image.Run with { InitialDelayMs = 9 } } }
                : step;
        }
    }

    private sealed class WaitsForSomethingThatNeverComes : DelegatingCore
    {
        public override MachineAction Decide(MachineProgram program, MachineBlockPolicy policy, RunImage image, DateTimeOffset now) =>
            new Wait(new RunImageWaitTrigger(["k"], null, null), MachineWaitKind.Leaf, null);
    }

    private sealed class WaitsUntilBeforeNow : DelegatingCore
    {
        public override MachineAction Decide(MachineProgram program, MachineBlockPolicy policy, RunImage image, DateTimeOffset now) =>
            new Wait(null, MachineWaitKind.Backoff, now - TimeSpan.FromSeconds(1));
    }

    private sealed class NeverDecidesToStop : DelegatingCore
    {
        public override MachineAction Decide(MachineProgram program, MachineBlockPolicy policy, RunImage image, DateTimeOffset now) =>
            new Wait(null, MachineWaitKind.Backoff, now);
    }

    [Fact]
    public async Task A_core_that_keeps_a_leaf_output_in_a_field_instead_of_the_image_is_caught_at_the_first_cut_that_loses_it_and_the_report_names_the_cut_the_step_and_the_difference()
    {
        var scenario = Chain3();

        await MachineHarness.CutAnywhereAsync(scenario);
        var caught = await FluentActions.Awaiting(() => MachineHarness.CutAnywhereAsync(scenario, () => new KeepsTheResultInAField()))
            .Should().ThrowAsync<MachineHarnessException>();

        var failure = caught.Which;
        failure.Kind.Should().Be(MachineHarnessFailure.CutMismatch);
        failure.Cut.Should().Be(6);
        failure.Message.Should().Contain("scenario 'chain of three'").And.Contain("cut 6 of").And.Contain("after LeafCompleted").And.Contain("first difference at line");
    }

    [Fact]
    public async Task A_core_that_counts_in_a_field_what_it_puts_into_the_events_is_caught_though_the_image_and_the_outcome_agree()
    {
        var caught = await FluentActions.Awaiting(() => MachineHarness.CutAnywhereAsync(Chain3(), () => new CountsStartsInAField()))
            .Should().ThrowAsync<MachineHarnessException>();

        caught.Which.Message.Should().Contain("the resumed run's events differ").And.Contain("start 1");
    }

    [Fact]
    public async Task A_core_that_stamps_a_counter_from_a_field_into_the_image_is_caught_by_the_final_image_alone()
    {
        var caught = await FluentActions.Awaiting(() => MachineHarness.CutAnywhereAsync(Chain3(), () => new StampsACounterFromAFieldIntoTheImage()))
            .Should().ThrowAsync<MachineHarnessException>();

        caught.Which.Message.Should().Contain("the resumed run's final image differ");
    }

    [Fact]
    public async Task A_core_that_makes_an_effect_happen_twice_on_resume_is_caught_by_the_effect_count_alone()
    {
        RecordingLedger? current = null;
        var scenario = new MachineScenario("chain of three", () =>
        {
            var world = Chain(["a", "b", "c"]);
            current = world.State;
            return world.World.WithStart(world.Begin());
        });

        var caught = await FluentActions.Awaiting(() => MachineHarness.CutAnywhereAsync(scenario, () => new RepeatsAnEffectOnceAfterAResume(() => current!)))
            .Should().ThrowAsync<MachineHarnessException>();

        caught.Which.Message.Should().Contain("the resumed run's effects differ");
    }

    [Fact]
    public async Task A_core_that_runs_a_leaf_that_is_not_idempotent_again_on_recovery_is_caught_at_the_cut_in_the_middle_of_that_leaf()
    {
        var scenario = Chain3(idempotent: false);

        var caught = await FluentActions.Awaiting(() => MachineHarness.CutAnywhereAsync(scenario, () => new RunsAnyLeafAgainOnRecovery()))
            .Should().ThrowAsync<MachineHarnessException>();

        caught.Which.Cut.Should().Be(1);
        caught.Which.Message.Should().Contain("after LeafStarted(a)").And.Contain("is not idempotent").And.Contain("block_not_idempotent_during_recovery");
    }

    [Fact]
    public async Task A_block_that_is_not_idempotent_ends_the_run_failed_at_every_crash_cut_and_its_effect_count_stays_what_it_was()
    {
        var report = await MachineHarness.CutAnywhereAsync(Chain3(idempotent: false));

        report.CrashCuts.Should().Be(3);
        report.Cuts.Should().Be(7);
    }

    [Fact]
    public async Task An_idempotent_block_runs_again_once_at_a_crash_cut_and_the_events_differ_only_by_the_recovered_start_and_the_timing_of_that_step()
    {
        var report = await MachineHarness.CutAnywhereAsync(Chain3(idempotent: true));

        report.CrashCuts.Should().Be(3);
    }

    [Fact]
    public async Task A_core_that_changes_an_output_differs_from_1x_and_the_report_says_where()
    {
        var caught = await FluentActions.Awaiting(() => MachineHarness.DifferentialAsync(Chain3(), MachineCoreFactory<ChangesAnOutput>(), null))
            .Should().ThrowAsync<MachineHarnessException>();

        caught.Which.Kind.Should().Be(MachineHarnessFailure.DifferentialMismatch);
        caught.Which.Message.Should().Contain("scenario 'chain of three'").And.Contain("differ from 1.x").And.Contain("first difference at line");
    }

    private static readonly string[] RetryWarnings =
    [
        "attempt 1: b|Warning|Retrying block 'Script' (attempt 1/3) due to: net",
        "attempt 1: b|Warning|Retrying block 'Script' (attempt 2/3) due to: net",
    ];

    [Fact]
    public async Task A_core_that_skips_a_log_line_differs_from_1x_in_the_log_and_naming_exactly_that_difference_lets_the_check_pass()
    {
        var scenario = M4Programs.Of("retry until it succeeds");
        var intended = new[] { new MachineIntendedDifference("no-retry-warning", MachineDifferenceFacet.Log, "the planted core does not log", [], RetryWarnings, "b") };

        var caught = await FluentActions.Awaiting(() => MachineHarness.DifferentialAsync(scenario, MachineCoreFactory<SkipsLogLines>(), null))
            .Should().ThrowAsync<MachineHarnessException>();
        var named = await MachineHarness.DifferentialAsync(scenario, MachineCoreFactory<SkipsLogLines>(), intended);

        caught.Which.Message.Should().Contain("the Log of the machine differ from 1.x");
        named.AppliedDifferences.Should().Equal("no-retry-warning");
    }

    [Fact]
    public async Task A_named_difference_the_machine_does_not_show_is_refused_even_though_the_machine_differs_from_1x()
    {
        var scenario = M4Programs.Of("retry until it succeeds");
        var intended = new[] { new MachineIntendedDifference("wrong-lines", MachineDifferenceFacet.Log, "not what the machine shows", ["attempt 1: b|Warning|something else"], RetryWarnings, "b") };

        var caught = await FluentActions.Awaiting(() => MachineHarness.DifferentialAsync(scenario, MachineCoreFactory<SkipsLogLines>(), intended))
            .Should().ThrowAsync<MachineHarnessException>();

        caught.Which.Kind.Should().Be(MachineHarnessFailure.IntendedDifferenceNotShown);
        caught.Which.Message.Should().Contain("the machine does not show what 'wrong-lines' says").And.Contain("something else");
    }

    [Fact]
    public async Task A_named_difference_that_1x_does_not_show_is_refused()
    {
        var scenario = M4Programs.Of("retry until it succeeds");
        var intended = new[] { new MachineIntendedDifference("wrong-1x", MachineDifferenceFacet.Log, "1.x shows something else", [], ["attempt 1: b|Warning|something else"], "b") };

        var caught = await FluentActions.Awaiting(() => MachineHarness.DifferentialAsync(scenario, MachineCoreFactory<SkipsLogLines>(), intended))
            .Should().ThrowAsync<MachineHarnessException>();

        caught.Which.Kind.Should().Be(MachineHarnessFailure.IntendedDifferenceNotShown);
        caught.Which.Message.Should().Contain("1.x does not show what 'wrong-1x' says");
    }

    [Fact]
    public async Task A_difference_named_for_a_node_where_the_sides_agree_is_refused_as_stale_even_when_another_node_differs()
    {
        var scenario = M4Programs.Of("retry until it succeeds");
        var intended = new[]
        {
            new MachineIntendedDifference("real", MachineDifferenceFacet.Log, "the planted core does not log", [], RetryWarnings, "b"),
            new MachineIntendedDifference("stale", MachineDifferenceFacet.Log, "nothing differs at c", [], [], "c"),
        };

        var caught = await FluentActions.Awaiting(() => MachineHarness.DifferentialAsync(scenario, MachineCoreFactory<SkipsLogLines>(), intended))
            .Should().ThrowAsync<MachineHarnessException>();

        caught.Which.Kind.Should().Be(MachineHarnessFailure.StaleIntendedDifference);
        caught.Which.Message.Should().Contain("'stale'").And.Contain("'c'").And.Contain("Remove it");
    }

    [Fact]
    public async Task A_difference_the_caller_does_not_name_is_a_mismatch_even_when_the_outcome_and_message_are_covered()
    {
        var scenario = M4Programs.Of("a block that cancels itself");
        var onlyTheOutcome = M4Programs.IntendedDifferences("a block that cancels itself").Where(difference => difference.Facet is MachineDifferenceFacet.Outcome or MachineDifferenceFacet.Message).ToList();

        var caught = await FluentActions.Awaiting(() => MachineHarness.DifferentialAsync(scenario, onlyTheOutcome))
            .Should().ThrowAsync<MachineHarnessException>();

        caught.Which.Kind.Should().Be(MachineHarnessFailure.DifferentialMismatch);
        caught.Which.Message.Should().Contain("the Steps of the machine differ from 1.x");
    }

    [Fact]
    public async Task A_core_whose_default_output_path_fails_the_run_is_caught_even_with_that_difference_named()
    {
        var scenario = M4Programs.Of("a block that cancels itself");
        var intended = M4Programs.IntendedDifferences("a block that cancels itself");

        await MachineHarness.DifferentialAsync(scenario, intended);
        var caught = await FluentActions.Awaiting(() => MachineHarness.DifferentialAsync(scenario, MachineCoreFactory<FailsTheDefaultPath>(), intended))
            .Should().ThrowAsync<MachineHarnessException>();

        caught.Which.Kind.Should().Be(MachineHarnessFailure.IntendedDifferenceNotShown);
        caught.Which.Message.Should().Contain("the machine does not show what 'block-cancellation-follows-the-error-policy' says");
    }

    [Fact]
    public async Task An_intended_difference_that_shows_no_difference_is_refused_as_stale()
    {
        var intended = new[] { new MachineIntendedDifference("stale", MachineDifferenceFacet.Outcome, "nothing differs", ["x"], ["x"]) };

        var caught = await FluentActions.Awaiting(() => MachineHarness.DifferentialAsync(Chain3(), intended))
            .Should().ThrowAsync<MachineHarnessException>();

        caught.Which.Kind.Should().Be(MachineHarnessFailure.StaleIntendedDifference);
        caught.Which.Message.Should().Contain("'stale'").And.Contain("Remove it");
    }

    [Fact]
    public async Task A_core_that_never_settles_is_refused_by_the_step_bound_instead_of_hanging()
    {
        var caught = await FluentActions.Awaiting(() => MachineHarness.CutAnywhereAsync(
                Chain3(), () => new NeverDecidesToStop(), new MachineDriverOptions { MaxSteps = 40 }))
            .Should().ThrowAsync<MachineDriverException>();

        caught.Which.Code.Should().Be(MachineDriverRules.StepLimit);
    }

    [Fact]
    public async Task The_recording_block_counts_its_effect_by_run_and_node_and_resumes_a_persisted_image_in_a_fresh_process()
    {
        var world = Chain(["a", "b", "c"]);
        var driver = new MachineReferenceDriver(world.World);
        var first = await driver.RunAsync();
        var cut = first.Steps.Single(step => step.Input is LeafStarted { Node.NodeId: "b" });

        var resumed = await new MachineReferenceDriver(world.World).ResumeAsync(RunImageSerializer.Deserialize(RunImageSerializer.Serialize(cut.Image).Utf8Json));

        world.State.EffectsOf(ExecutionId, "a").Should().Be(1);
        world.State.EffectsOf(ExecutionId, "b").Should().Be(2);
        world.State.EffectCounts().Should().Equal(new Dictionary<string, int> { ["a"] = 1, ["b"] = 2, ["c"] = 2 });
        resumed.Events.OfType<NodeStarted>().Single(started => started.Node.NodeId == "b").Recovered.Should().BeTrue();
        resumed.Outcome.Should().BeOfType<MachineOutcome.Completed>();
    }

    internal static MachineScenario HangUnderATimeout()
    {
        return WithoutLedger("hang under a timeout", ledger => ledger.Hang("b"), node =>
        {
            if (node.Id == "b")
                Configure(node, ("timeoutSeconds", 4), ("retryEnabled", false));
        });
    }

    internal static MachineScenario PollyBackoff()
    {
        return WithoutLedger("backoff", ledger => ledger.Throw("b", call => call < 2 ? new HttpRequestException("net") : null), node =>
        {
            if (node.Id == "b")
                Configure(node, ("retryCount", 1), ("retryBackoffSeconds", 2));
        });
    }

    private static MachineScenario Backoff() => new("retry with a backoff", () =>
    {
        var world = Chain(["a", "b"], node =>
        {
            if (node.Id == "b")
                Configure(node, ("retryCount", 1), ("retryBackoffSeconds", 2));
        });
        world.State.Throw("b", call => call < 2 ? new HttpRequestException("net") : null);
        return world.World.WithStart(world.Begin());
    });

    private static MachineScenario WithoutLedger(string name, Action<RecordingLedger> script, Action<WorkflowNodeDefinition>? tune = null) => new(name, () =>
    {
        var core = Chain(["a", "b"], tune);
        script(core.State);
        return new MachineWorld(
            core.World.Compiled, () => LeafWorld.BlocksWith(new RecordingBlock(core.State, true, false, ScriptBlock.Id, "Script")), core.Clock, core.Begin());
    });

    [Fact]
    public async Task A_core_that_computes_a_wake_from_a_field_is_caught_by_the_resume_inside_the_wait_though_every_resume_at_the_cut_agrees()
    {
        var report = await MachineHarness.CutAnywhereAsync(Backoff());

        var caught = await FluentActions.Awaiting(() => MachineHarness.CutAnywhereAsync(Backoff(), () => new ComputesTheBackoffWakeFromAField()))
            .Should().ThrowAsync<MachineHarnessException>();

        report.Resumes.Should().BeGreaterThan(report.Cuts);
        caught.Which.Message.Should().Contain("inside the wait that follows the cut").And.Contain("the resumed run's events differ");
    }

    [Fact]
    public async Task A_run_that_is_cut_resumes_after_its_deadline_passed_during_the_downtime_and_ends_timed_out_without_running_a_leaf()
    {
        foreach (var cut in new[] { 2, 3 })
        {
            var world = Chain(["a", "b", "c"]);
            var first = await new MachineReferenceDriver(world.World).RunAsync(world.Begin(timeoutSeconds: 10));
            var image = RunImageSerializer.Deserialize(RunImageSerializer.Serialize(first.Steps[cut].Image).Utf8Json);
            var callsBefore = world.State.CallLog().Count;
            world.Clock.SetUtcNow(Start.AddSeconds(11));

            var resumed = await new MachineReferenceDriver(world.World).ResumeAsync(image);

            resumed.Outcome.Should().Be(new MachineOutcome.TimedOut(10));
            resumed.Events.Should().ContainSingle().Which.Should().Be(new RunFinished(
                Start.AddSeconds(11), 1, WorkflowExecutionStatus.TimedOut, "Workflow execution timed out after 10 seconds.", null, null, false, null));
            world.State.CallLog().Count.Should().Be(callsBefore);
        }
    }

    [Fact]
    public async Task A_crash_cut_is_also_resumed_later_and_the_step_that_was_running_starts_at_the_resume()
    {
        var report = await MachineHarness.CutAnywhereAsync(Chain3());

        report.Resumes.Should().Be(report.Cuts + report.CrashCuts);
    }

    [Fact]
    public async Task The_events_of_a_run_that_cannot_recover_a_leaf_must_be_exactly_what_the_reference_core_emits()
    {
        var caught = await FluentActions.Awaiting(() => MachineHarness.CutAnywhereAsync(Chain3(idempotent: false), () => new LogsWhenItEndsARecovery()))
            .Should().ThrowAsync<MachineHarnessException>();

        caught.Which.Cut.Should().Be(1);
        caught.Which.Message.Should().Contain("which is not idempotent").And.Contain("the resumed run's events differ").And.Contain("recovery refused");
    }

    [Fact]
    public async Task A_block_that_hangs_on_its_token_under_a_node_timeout_is_ended_by_the_timeout_on_the_machine_and_on_1x_without_a_ledger()
    {
        var scenario = HangUnderATimeout();

        var report = await MachineHarness.DifferentialAsync(scenario);
        var machine = await new MachineReferenceDriver(scenario.Create()).RunAsync();

        report.Attempts.Should().Be(1);
        machine.Outcome.Should().BeOfType<MachineOutcome.Failed>().Which.Failure.NodeId.Should().Be("b");
    }

    [Fact]
    public async Task A_block_that_hangs_and_ignores_its_token_is_refused_by_name_on_the_machine_and_on_1x_once_no_timer_is_due()
    {
        var scenario = WithoutLedger("a block that never ends", ledger =>
            ledger.Behaviours["b"] = _ => new TaskCompletionSource<IReadOnlyDictionary<string, object?>>().Task);

        var onTheMachine = await FluentActions.Awaiting(() => new MachineReferenceDriver(scenario.Create()).RunAsync()).Should().ThrowAsync<MachineDriverException>();
        var onOneX = await FluentActions.Awaiting(() => MachineOneXRunner.RunAsync(scenario.Create())).Should().ThrowAsync<MachineDriverException>();

        onTheMachine.Which.Code.Should().Be(MachineDriverRules.LeafStuck);
        onOneX.Which.Code.Should().Be(MachineDriverRules.OneXStuck);
    }

    [Fact]
    public async Task A_wait_with_no_wake_time_is_refused_by_name_and_so_is_a_wake_time_before_the_clock()
    {
        var never = await FluentActions.Awaiting(() => MachineHarness.CutAnywhereAsync(Chain3(), () => new WaitsForSomethingThatNeverComes()))
            .Should().ThrowAsync<MachineDriverException>();
        var past = await FluentActions.Awaiting(() => MachineHarness.CutAnywhereAsync(Chain3(), () => new WaitsUntilBeforeNow()))
            .Should().ThrowAsync<MachineDriverException>();

        never.Which.Code.Should().Be(MachineDriverRules.WaitNeverEnds);
        past.Which.Code.Should().Be(MachineDriverRules.WakeInThePast);
    }

    [Fact]
    public async Task The_block_registry_is_built_again_for_every_process_and_for_the_1x_executor()
    {
        var builds = 0;
        var core = Chain(["a", "b"]);
        var world = new MachineWorld(
            core.World.Compiled, () =>
            {
                builds++;
                return LeafWorld.BlocksWith(new RecordingBlock(core.State, true, false, ScriptBlock.Id, "Script"));
            }, core.Clock, core.Begin(), ledger: core.State);

        var first = await new MachineReferenceDriver(world).RunAsync();
        builds.Should().Be(1);
        await new MachineReferenceDriver(world).ResumeAsync(first.Steps[2].Image);
        builds.Should().Be(2);
        await MachineOneXRunner.RunAsync(world);

        builds.Should().Be(3);
    }

    private static MachineScenario Scripted(string name, Action<RecordingLedger, Func<MachineWorld>> script) => new(name, () =>
    {
        MachineWorld? world = null;
        var core = Chain(["a", "b"]);
        script(core.State, () => world!);
        world = new MachineWorld(
            core.World.Compiled, () => LeafWorld.BlocksWith(new RecordingBlock(core.State, true, false, ScriptBlock.Id, "Script")), core.Clock, core.Begin());
        return world;
    });

    private static void OnAnotherThread(Action work)
    {
        var thread = new Thread(() => work());
        thread.Start();
        thread.Join();
    }

    private static async Task BothSidesRefuseAsync(MachineScenario scenario, string machineCode, string oneXCode)
    {
        var onTheMachine = await FluentActions.Awaiting(() => new MachineReferenceDriver(scenario.Create()).RunAsync()).Should().ThrowAsync<MachineDriverException>();
        var onOneX = await FluentActions.Awaiting(() => MachineOneXRunner.RunAsync(scenario.Create())).Should().ThrowAsync<MachineDriverException>();

        onTheMachine.Which.Code.Should().Be(machineCode);
        onOneX.Which.Code.Should().Be(oneXCode);
    }

    [Fact]
    public async Task A_polly_backoff_is_waited_out_on_the_clock_on_the_machine_and_on_1x_without_a_ledger()
    {
        var scenario = PollyBackoff();

        var report = await MachineHarness.DifferentialAsync(scenario);
        var machine = await new MachineReferenceDriver(scenario.Create()).RunAsync();

        report.Attempts.Should().Be(1);
        machine.Outcome.Should().BeOfType<MachineOutcome.Completed>();
    }

    [Fact]
    public async Task A_block_that_posts_back_to_the_harness_from_another_thread_is_refused_by_name_on_both_sides()
    {
        var scenario = Scripted("posts back", (ledger, _) => ledger.Behaviours["b"] = _ =>
        {
            var context = SynchronizationContext.Current!;
            OnAnotherThread(() => context.Post(_ => { }, null));
            return new TaskCompletionSource<IReadOnlyDictionary<string, object?>>().Task;
        });

        await BothSidesRefuseAsync(scenario, MachineDriverRules.LeftThePump, MachineDriverRules.LeftThePump);
    }

    [Fact]
    public async Task A_block_that_creates_a_timer_of_the_world_from_another_thread_is_refused_by_name_on_both_sides()
    {
        var scenario = Scripted("timer from a thread", (ledger, world) => ledger.Behaviours["b"] = _ =>
        {
            var time = world().Time;
            OnAnotherThread(() => time.CreateTimer(_ => { }, null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan));
            return new TaskCompletionSource<IReadOnlyDictionary<string, object?>>().Task;
        });

        await BothSidesRefuseAsync(scenario, MachineDriverRules.LeftThePump, MachineDriverRules.LeftThePump);
    }

    [Fact]
    public async Task A_block_that_waits_on_the_system_time_provider_is_refused_as_stuck_on_both_sides_because_no_timer_of_the_world_is_due()
    {
        using var real = new CancellationTokenSource();
        var scenario = Scripted("system time", (ledger, _) => ledger.Behaviours["b"] = async _ =>
        {
            await Task.Delay(TimeSpan.FromHours(1), TimeProvider.System, real.Token);
            return new Dictionary<string, object?>();
        });

        await BothSidesRefuseAsync(scenario, MachineDriverRules.LeafStuck, MachineDriverRules.OneXStuck);
        await real.CancelAsync();
    }

    [Fact]
    public async Task A_core_that_diverges_only_in_a_later_attempt_fails_the_differential_because_every_attempt_is_compared()
    {
        var scenario = M4Programs.Of("a run attempted three times with a shared backoff");

        await MachineHarness.DifferentialAsync(scenario);
        var caught = await FluentActions.Awaiting(() => MachineHarness.DifferentialAsync(scenario, MachineCoreFactory<DivergesFromTheSecondAttempt>(), null))
            .Should().ThrowAsync<MachineHarnessException>();

        caught.Which.Kind.Should().Be(MachineHarnessFailure.DifferentialMismatch);
        caught.Which.Message.Should().Contain("the Log of the machine differ from 1.x").And.Contain("attempt 2: ");
    }

    [Fact]
    public async Task A_core_that_changes_the_image_only_when_it_recovers_an_idempotent_leaf_is_caught_by_the_final_image_at_that_crash_cut()
    {
        var caught = await FluentActions.Awaiting(() => MachineHarness.CutAnywhereAsync(Chain3(), () => new StampsTheImageOnlyWhenItRecovers()))
            .Should().ThrowAsync<MachineHarnessException>();

        caught.Which.Message.Should().Contain("crash in the middle of idempotent leaf").And.Contain("final image differ");
    }

    [Fact]
    public async Task A_core_that_changes_the_image_when_it_refuses_a_recovery_is_caught_by_the_final_image_it_must_have()
    {
        var caught = await FluentActions.Awaiting(() => MachineHarness.CutAnywhereAsync(Chain3(idempotent: false), () => new StampsTheImageWhenItRefusesARecovery()))
            .Should().ThrowAsync<MachineHarnessException>();

        caught.Which.Message.Should().Contain("which is not idempotent").And.Contain("final image differ");
    }

    [Fact]
    public async Task A_core_that_finishes_the_leaf_it_could_not_recover_is_caught_by_the_tail_it_must_have()
    {
        var caught = await FluentActions.Awaiting(() => MachineHarness.CutAnywhereAsync(Chain3(idempotent: false), () => new FinishesTheLeafItCouldNotRecover()))
            .Should().ThrowAsync<MachineHarnessException>();

        caught.Which.Cut.Should().Be(1);
        caught.Which.Message.Should().Contain("started or finished a leaf");
    }

    private sealed class ContinuesOnAnotherThread : System.Runtime.CompilerServices.INotifyCompletion
    {
        public bool IsCompleted => false;

        public ContinuesOnAnotherThread GetAwaiter() => this;

        public void GetResult()
        {
        }

        public void OnCompleted(Action continuation) => OnAnotherThread(continuation);
    }

    private static readonly IReadOnlyDictionary<string, object?> NoOutputs = new Dictionary<string, object?>();

    [Theory]
    [MemberData(nameof(TwentyRows))]
    public async Task A_block_whose_run_completes_on_another_thread_is_refused_by_name_on_both_sides(int row)
    {
        var scenario = Scripted("completes elsewhere " + row, (ledger, _) => ledger.Behaviours["b"] = async _ =>
        {
            await Task.Yield();
            await new ContinuesOnAnotherThread();
            return NoOutputs;
        });

        await BothSidesRefuseAsync(scenario, MachineDriverRules.LeftThePump, MachineDriverRules.LeftThePump);
    }

    public static TheoryData<int> TwentyRows() => [.. Enumerable.Range(1, 20)];

    [Fact]
    public async Task A_block_that_yields_twice_leaves_the_pump_after_its_first_await_and_is_never_green_and_never_a_timeout()
    {
        var scenario = Scripted("two yields", (ledger, _) => ledger.Behaviours["b"] = async _ =>
        {
            await Task.Yield();
            await Task.Yield();
            return NoOutputs;
        });
        var codes = new List<string>();

        for (var run = 0; run < 20; run++)
        {
            var refused = await FluentActions.Awaiting(() => new MachineReferenceDriver(scenario.Create()).RunAsync()).Should().ThrowAsync<MachineDriverException>();
            codes.Add(refused.Which.Code);
        }

        codes.Should().OnlyContain(code => code == MachineDriverRules.LeftThePump || code == MachineDriverRules.LeafStuck);
    }

    [Fact]
    public async Task A_callback_sent_to_the_harness_from_another_thread_is_refused_by_name_on_both_sides()
    {
        var scenario = Scripted("sent from a thread", (ledger, _) => ledger.Behaviours["b"] = _ =>
        {
            var source = new CancellationTokenSource();
            source.Token.Register(() => { }, useSynchronizationContext: true);
            OnAnotherThread(() =>
            {
                try
                {
                    source.Cancel();
                }
                catch (AggregateException)
                {
                }
            });
            return new TaskCompletionSource<IReadOnlyDictionary<string, object?>>().Task;
        });

        await BothSidesRefuseAsync(scenario, MachineDriverRules.LeftThePump, MachineDriverRules.LeftThePump);
    }

    [Fact]
    public async Task A_block_that_reads_the_clock_of_the_world_from_another_thread_is_refused_by_name_on_both_sides()
    {
        var scenario = Scripted("clock from a thread", (ledger, world) => ledger.Behaviours["b"] = _ =>
        {
            var time = world().Time;
            OnAnotherThread(() => time.GetUtcNow());
            return new TaskCompletionSource<IReadOnlyDictionary<string, object?>>().Task;
        });

        await BothSidesRefuseAsync(scenario, MachineDriverRules.LeftThePump, MachineDriverRules.LeftThePump);
    }

    [Fact]
    public async Task A_block_that_disposes_a_timer_of_the_world_from_another_thread_is_refused_by_name_on_both_sides()
    {
        var scenario = Scripted("dispose from a thread", (ledger, world) => ledger.Behaviours["b"] = _ =>
        {
            var timer = world().Time.CreateTimer(_ => { }, null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
            OnAnotherThread(timer.Dispose);
            return new TaskCompletionSource<IReadOnlyDictionary<string, object?>>().Task;
        });

        await BothSidesRefuseAsync(scenario, MachineDriverRules.LeftThePump, MachineDriverRules.LeftThePump);
    }

    [Fact]
    public async Task A_block_that_changes_a_timer_of_the_world_from_another_thread_is_refused_by_name_on_both_sides()
    {
        var scenario = Scripted("change from a thread", (ledger, world) => ledger.Behaviours["b"] = _ =>
        {
            var timer = world().Time.CreateTimer(_ => { }, null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
            OnAnotherThread(() => timer.Change(TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan));
            return new TaskCompletionSource<IReadOnlyDictionary<string, object?>>().Task;
        });

        await BothSidesRefuseAsync(scenario, MachineDriverRules.LeftThePump, MachineDriverRules.LeftThePump);
    }

    [Fact]
    public async Task A_run_that_touched_a_timer_of_the_world_from_another_thread_is_refused_even_though_it_completes()
    {
        var scenario = Scripted("touches and completes", (ledger, world) => ledger.Behaviours["b"] = _ =>
        {
            var time = world().Time;
            OnAnotherThread(() => time.CreateTimer(_ => { }, null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan));
            return Task.FromResult(NoOutputs);
        });

        await BothSidesRefuseAsync(scenario, MachineDriverRules.LeftThePump, MachineDriverRules.LeftThePump);
    }

    [Fact]
    public void A_task_that_is_completed_on_another_thread_after_it_started_is_refused_even_when_nothing_else_of_the_world_was_touched()
    {
        var world = Chain(["a"]).World;
        var source = new TaskCompletionSource<int>();

        Action run = () => MachinePump.Run(world, () =>
        {
            SynchronizationContext.Current!.Post(_ => OnAnotherThread(() => source.SetResult(1)), null);
            return source.Task;
        }, MachineDriverRules.LeafStuck, "The task");

        run.Should().Throw<MachineDriverException>().Which.Should().Match<MachineDriverException>(
            thrown => thrown.Code == MachineDriverRules.LeftThePump && thrown.Message.Contains("completed on another thread"));
    }

    private static Func<IMachineCore> MachineCoreFactory<TCore>() where TCore : IMachineCore, new() => () => new TCore();
}
