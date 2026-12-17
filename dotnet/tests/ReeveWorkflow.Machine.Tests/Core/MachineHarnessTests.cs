using AwesomeAssertions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using static ReeveWorkflow.Machine.Tests.Core.CoreWorld;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineHarnessTests
{
    private static MachineScenario Chain3(bool idempotent = true) => new("chain of three", () =>
    {
        var world = Chain(["a", "b", "c"], idempotent: idempotent);
        return world.World.WithStart(world.Begin());
    });

    private class DelegatingCore : IMachineCore
    {
        protected IMachineCore Inner { get; } = MachineCoreAdapter.Instance;

        public virtual MachineStep Start(MachineProgram program, MachineBlockPolicy policy, MachineRunStart start, DateTimeOffset now) =>
            Inner.Start(program, policy, start, now);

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

        public override MachineStep Start(MachineProgram program, MachineBlockPolicy policy, MachineRunStart start, DateTimeOffset now) =>
            Strip(base.Start(program, policy, start, now));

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
            var changed = completed.Outputs.Json.ToDictionary(entry => entry.Key, entry => (object?)(entry.Value.GetString() + "!"));
            var outputs = RunImageValues.Canonicalize(program, started.Node.ToMachine(), changed);
            return base.Apply(program, policy, image, completed with { Outputs = outputs }, now);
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
                Events = [.. step.Events, new NodeLogged(now, image.Clock.Attempt, leaf.Node, leaf.BlockTypeId, LogEntryLevel.Info, $"start {++starts}")],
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

    private sealed class NeverDecidesToStop : DelegatingCore
    {
        public override MachineAction Decide(MachineProgram program, MachineBlockPolicy policy, RunImage image, DateTimeOffset now) =>
            new Wait(new RunImageWaitUntil(now), MachineWaitKind.Backoff, now);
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

    [Fact]
    public async Task A_core_that_skips_a_log_line_differs_from_1x_in_the_log_and_naming_that_difference_lets_the_check_pass()
    {
        var scenario = M4Programs.Of("retry until it succeeds");
        var intended = new[] { new MachineIntendedDifference("no-retry-warning", MachineDifferenceFacet.Log, "the planted core does not log", "b") };

        var caught = await FluentActions.Awaiting(() => MachineHarness.DifferentialAsync(scenario, MachineCoreFactory<SkipsLogLines>(), null))
            .Should().ThrowAsync<MachineHarnessException>();
        var named = await MachineHarness.DifferentialAsync(scenario, MachineCoreFactory<SkipsLogLines>(), intended);

        caught.Which.Message.Should().Contain("the Log of the machine differ from 1.x");
        named.AppliedDifferences.Should().Equal("no-retry-warning");
    }

    [Fact]
    public async Task A_difference_named_for_another_node_does_not_cover_the_node_that_differs()
    {
        var scenario = M4Programs.Of("retry until it succeeds");
        var intended = new[] { new MachineIntendedDifference("wrong-node", MachineDifferenceFacet.Log, "not the node that differs", "c") };

        var caught = await FluentActions.Awaiting(() => MachineHarness.DifferentialAsync(scenario, MachineCoreFactory<SkipsLogLines>(), intended))
            .Should().ThrowAsync<MachineHarnessException>();

        caught.Which.Kind.Should().Be(MachineHarnessFailure.DifferentialMismatch);
        caught.Which.Message.Should().Contain("beyond what 'wrong-node' name");
    }

    [Fact]
    public async Task An_intended_difference_that_shows_no_difference_is_refused_as_stale()
    {
        var intended = new[] { new MachineIntendedDifference("stale", MachineDifferenceFacet.Outcome, "nothing differs") };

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
        world.State.Effects.Should().Equal(new Dictionary<string, int> { ["a"] = 1, ["b"] = 2, ["c"] = 2 });
        resumed.Events.OfType<NodeStarted>().Single(started => started.Node.NodeId == "b").Recovered.Should().BeTrue();
        resumed.Outcome.Should().BeOfType<Completed>();
    }

    private static Func<IMachineCore> MachineCoreFactory<TCore>() where TCore : IMachineCore, new() => () => new TCore();
}
