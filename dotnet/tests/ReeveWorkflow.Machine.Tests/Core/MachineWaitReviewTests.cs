using System.Text.Json;
using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineWaitReviewTests
{
    private static readonly DateTimeOffset T = CoreWorld.Start;

    private static readonly MachineNodePath A = MachineNodePath.Of("a");

    private static readonly MachineNodePath W = MachineNodePath.Of("w");

    private static readonly RunImageWaitTrigger Keys = new(["k"], null, null);

    private static MachineLeafError Error(string message) =>
        new("block-failed", null, message, "InvalidOperationException", null, false, false, true);

    private static RunImage Apply(WaitWorld world, RunImage image, MachineInput input, DateTimeOffset at) =>
        MachineCore.Apply(world.Program, world.Policy, image, input, at).Image;

    private static RunImage WaitingAt(WaitWorld world, WorkflowRetryPolicy retry)
    {
        var image = MachineCore.Start(world.Program, world.Policy, world.World.Begin(retry: retry), T).Image;
        image = Apply(world, image, new LeafStarted(A), T);
        image = Apply(world, image, new LeafCompleted(RunImageValues.Canonicalize(world.Program, A, new Dictionary<string, object?> { ["Out"] = "a" })), T);
        image = Apply(world, image, new LeafStarted(W), T);
        return Apply(world, image, new LeafWaits(Keys), T);
    }

    private static RunImageCanonicalValues Doc(WaitWorld world) => RunImageValues.Canonicalize(world.Program, W, new Dictionary<string, object?>
    {
        ["Out"] = "w(satisfied)",
        ["Outcome"] = "satisfied",
        ["Data"] = "",
        ["Doc"] = JsonDocument.Parse("""{"a":[1]}""").RootElement.Clone(),
    });

    [Fact]
    public void A_run_retry_after_a_wake_whose_settle_fails_restarts_after_the_woken_node_and_spends_the_budget_of_that_segment()
    {
        var world = WaitPrograms.UnbuildableEnd((plan, _) => plan.Trigger("w", ["k"]));
        var waiting = WaitingAt(world, new WorkflowRetryPolicy { MaxAttempts = 2, InitialDelayMs = 1 });

        var step = MachineCore.Apply(world.Program, world.Policy, waiting, new Woken(Doc(world), MachineWakeCause.Trigger), T.AddMinutes(1));
        var begins = step.Image.Clock.AttemptNotBefore!.Value;
        var attempt = AttemptSteps.Begin(world.Program, world.Policy, step.Image);

        step.Events.OfType<RunFinished>().Select(finished => finished.WillRetry).Should().Equal(true);
        step.Events.OfType<RunStarted>().Should().BeEmpty("the next attempt starts when its backoff is over");
        step.Image.Pending.Should().BeOfType<RunImageRestarting>("nothing of the next attempt runs before it begins");
        attempt.Events.OfType<RunStarted>().Should().ContainSingle().Which.Should().Match<RunStarted>(started => started.At == begins && started.Attempt == 2);
        attempt.Events.OfType<RunFinished>().Should().ContainSingle().Which.Should().Match<RunFinished>(finished => !finished.WillRetry && finished.At == begins && finished.Attempt == 2);
        attempt.Image.Ending!.Kind.Should().Be(RunImageEndingKind.Failed);
        attempt.Image.Clock.Attempt.Should().Be(2);
        step.Events.Concat(attempt.Events).OfType<NodeWoke>().Should().ContainSingle("the woken node is not woken again by the retry");
    }

    [Fact]
    public void Every_attempt_of_the_segment_that_a_failing_settle_after_a_wake_starts_counts_against_the_same_budget()
    {
        var world = WaitPrograms.UnbuildableEnd((plan, _) => plan.Trigger("w", ["k"]));
        var waiting = WaitingAt(world, new WorkflowRetryPolicy { MaxAttempts = 3, InitialDelayMs = 1 });

        var step = MachineCore.Apply(world.Program, world.Policy, waiting, new Woken(Doc(world), MachineWakeCause.Trigger), T.AddMinutes(1));
        var (image, later) = AttemptSteps.Through(world.Program, world.Policy, step.Image, T.AddMinutes(1));
        var events = step.Events.Concat(later).ToList();

        image.Ending!.Kind.Should().Be(RunImageEndingKind.Failed);
        events.OfType<RunFinished>().Should().HaveCount(3);
        events.OfType<RunStarted>().Should().HaveCount(2);
        image.Clock.Attempt.Should().Be(3);
    }

    [Fact]
    public async Task A_wake_that_runs_out_again_and_again_is_retried_from_the_previous_point_with_the_shared_budget_and_then_fails_the_run()
    {
        var world = WaitPrograms.ForLoop(1, (plan, _) => plan.Trigger("w", ["k"]), ("timeoutSeconds", 10));
        var start = world.World.Begin(retry: new WorkflowRetryPolicy { MaxAttempts = 2, InitialDelayMs = 1 });
        var run = MachineReferenceDriver.Begin(world.World.World.WithStart(start), new MachineDriverOptions(), MachineCoreAdapter.Factory, null, 0);
        run.Start(start);
        await run.ContinueAsync(4, CancellationToken.None);
        var leaf = run.Image.Pending.Should().BeOfType<RunImageWaiting>().Subject.Node.ToMachine();
        var began = T.AddHours(1);

        var first = MachineCore.Apply(world.Program, world.Policy, run.Image, new WakeRanOut(began), began.AddSeconds(10));
        var again = began.AddHours(1);
        var image = first.Image;
        while (image.Pending is not RunImageWaiting)
        {
            switch (MachineCore.Decide(world.Program, world.Policy, image, again))
            {
                case Advance advance:
                    image = Apply(world, image, advance.Input, again);
                    break;
                case InvokeLeaf invoke when invoke.Node == leaf:
                    image = Apply(world, image, new LeafStarted(leaf), again);
                    image = Apply(world, image, new LeafWaits(Keys), again);
                    break;
                case InvokeLeaf invoke:
                    image = Apply(world, image, new LeafStarted(invoke.Node), again);
                    image = Apply(world, image, await MachineReferenceDriver.RunLeafAsync(world.World.World, world.World.Process, image, invoke), again);
                    break;
                default:
                    throw new InvalidOperationException("the retried run is not at a leaf");
            }
        }

        var second = MachineCore.Apply(world.Program, world.Policy, image, new WakeRanOut(again.AddHours(1)), again.AddHours(1).AddSeconds(10));

        first.Image.Pending.Should().BeOfType<RunImageRestarting>();
        first.Image.Restart.Should().BeNull("a wake that ran out is not a wake the run restarts from");
        second.Image.Ending!.Kind.Should().Be(RunImageEndingKind.Failed);
        second.Image.Clock.Attempt.Should().Be(2);
    }

    [Fact]
    public void A_wake_that_faults_every_time_is_retried_only_as_often_as_the_run_retry_allows()
    {
        var world = WaitWorlds.Chain(["w"], _ => true, (plan, _) => plan.Trigger("w", ["k"]));
        var image = MachineCore.Start(world.Program, world.Policy, world.World.Begin(retry: new WorkflowRetryPolicy { MaxAttempts = 2, InitialDelayMs = 1 }), T).Image;
        image = Apply(world, image, new LeafStarted(W), T);
        image = Apply(world, image, new LeafWaits(Keys), T);
        image = Apply(world, image, new LeafFailed(Error("the wake faults")), T.AddHours(1));

        var (ended, events) = AttemptSteps.Through(world.Program, world.Policy, image, T.AddHours(1));

        ended.Ending.Should().NotBeNull("two attempts are all the run retry allows");
        ended.Clock.Attempt.Should().Be(2);
        events.OfType<NodeWaiting>().Should().BeEmpty("the wait never parks again");
    }

    [Fact]
    public void A_failure_of_a_sleep_is_not_an_answer_for_a_durable_sleep_the_runner_never_answers_for()
    {
        var world = WaitPrograms.Sleep(1000);
        var s = MachineNodePath.Of("s");
        var image = MachineCore.Start(world.Program, world.Policy, world.World.Begin(), T).Image;
        image = Apply(world, image, new LeafStarted(A), T);
        image = Apply(world, image, new LeafCompleted(RunImageValues.Canonicalize(world.Program, A, new Dictionary<string, object?> { ["Out"] = "a" })), T);
        image = Apply(world, image, new LeafStarted(s), T);
        image = Apply(world, image, new LeafWaits(new RunImageWaitSleep(T.AddSeconds(1), 1000, """{"Completed":true,"DurationMs":1000}""")), T);

        var refused = () => MachineCore.Apply(world.Program, world.Policy, image, new LeafFailed(Error("x")), T.AddSeconds(2));

        refused.Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.InputNotExpected);
    }

    [Fact]
    public void A_failure_answered_after_the_wait_ran_out_is_applied_only_when_it_answers_the_timeout()
    {
        var world = WaitWorlds.Chain(["w"], _ => true, (plan, _) => plan.Trigger("w", ["k"], TimeSpan.FromSeconds(30)));
        var image = MachineCore.Start(world.Program, world.Policy, world.World.Begin(), T).Image;
        image = Apply(world, image, new LeafStarted(W), T);
        image = Apply(world, image, new LeafWaits(new RunImageWaitTrigger(["k"], null, TimeSpan.FromSeconds(30))), T);

        var late = () => MachineCore.Apply(world.Program, world.Policy, image, new LeafFailed(Error("x")), T.AddSeconds(31));
        var inTime = MachineCore.Apply(world.Program, world.Policy, image, new LeafFailed(Error("x")), T.AddSeconds(29));
        var answeringTimeout = MachineCore.Apply(world.Program, world.Policy, image, new LeafFailed(Error("x"), null, true), T.AddSeconds(31));

        late.Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.WaitAlreadyTimedOut);
        inTime.Events.OfType<NodeFinished>().Should().ContainSingle();
        answeringTimeout.Events.OfType<NodeFinished>().Should().ContainSingle();
    }

    [Fact]
    public async Task A_block_that_answers_nothing_fails_the_leaf_instead_of_completing_it()
    {
        var world = WaitWorlds.Chain(["w"], _ => true, (plan, _) => plan.Silent.Add("w"));
        var image = MachineCore.Start(world.Program, world.Policy, world.World.Begin(), T).Image;
        image = Apply(world, image, new LeafStarted(W), T);
        var invoke = (InvokeLeaf)MachineCore.Decide(world.Program, world.Policy, image, T);

        var answer = await MachineReferenceDriver.RunLeafAsync(world.World.World, world.World.Process, image, invoke);

        var failed = answer.Should().BeOfType<LeafFailed>().Subject;
        failed.Error.Message.Should().Contain("answered ExecuteOrWaitAsync with nothing");
    }

    private sealed class Helpers : IHelperResolver
    {
        public int Reads { get; private set; }

        public Func<int, Task<IReadOnlyDictionary<HelperPath, object?>>> Read { get; set; } = _ => Task.FromResult<IReadOnlyDictionary<HelperPath, object?>>(new Dictionary<HelperPath, object?> { [new HelperPath(["k"])] = "hv" });

        public ValueTask<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>> CheckAsync(IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>>(paths.ToDictionary(path => path, _ => new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "String")));

        public async ValueTask<IReadOnlyDictionary<HelperPath, object?>> ReadAsync(IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            await Read(++Reads).ConfigureAwait(false);
    }

    private sealed class Quiet : IExpressionNamespaceResolver
    {
        public string Namespace => "ctx";

        public ResolveResult Resolve(string[] segments) => ResolveResult.Failed();
    }

    private sealed class NoPaths : IExpressionNamespaceStaticCheck
    {
        public string Namespace => "ctx";

        public NamespacePathCheckAnswer CheckWithKeyType(IReadOnlyList<string> segments) => NamespacePathCheckAnswer.No;
    }

    private static WaitWorld Rechecking(Helpers helpers) => WaitWorlds.Chain(
        ["w"], _ => true, (plan, _) => plan.Recheck("w", TimeSpan.FromSeconds(10)),
        node => CoreWorld.Configure(node, ("Condition", "expr:${helper.k} == \"hv\"")), helpers: helpers);

    private static RunImage WaitingAtW(WaitWorld world, RunImageWaitSpec spec)
    {
        var image = MachineCore.Start(world.Program, world.Policy, world.World.Begin(), T).Image;
        image = Apply(world, image, new LeafStarted(W), T);
        return Apply(world, image, new LeafWaits(spec), T);
    }

    private static readonly RunImageWaitRecheck RecheckSpec = new(TimeSpan.FromSeconds(10), new RunImageWaitCheck("Condition"), [], null);

    [Fact]
    public async Task A_helper_read_for_the_outputs_of_a_wake_that_gives_up_fails_the_leaf_like_the_block_that_gives_up_and_one_that_throws_is_a_fault()
    {
        MachineLeafError ErrorOf(Exception failure)
        {
            var helpers = new Helpers();
            var world = Rechecking(helpers);
            var image = WaitingAtW(world, RecheckSpec);
            helpers.Read = reads => reads == 1
                ? Task.FromResult<IReadOnlyDictionary<HelperPath, object?>>(new Dictionary<HelperPath, object?> { [new HelperPath(["k"])] = "hv" })
                : throw failure;
            var answer = world.World.Runner.ResumeAsync(world.Program, image, MachineDue.RecheckDue, world.World.Process.Services, CancellationToken.None).GetAwaiter().GetResult();
            helpers.Reads.Should().Be(2);
            return answer.Should().BeOfType<LeafFailed>().Subject.Error;
        }

        await Task.CompletedTask;
        var gaveUp = ErrorOf(new OperationCanceledException("gave up"));
        var threw = ErrorOf(new InvalidOperationException("threw"));

        (gaveUp.Code, gaveUp.ExceptionType, gaveUp.Retryable, gaveUp.EscapesPolicy).Should().Be(("block-failed", "OperationCanceledException", false, false));
        threw.Code.Should().Be(WorkflowErrorCodes.ExpressionRuntimeError);
    }

    [Fact]
    public async Task A_block_whose_resumed_outputs_give_up_on_a_checked_wait_fails_the_leaf_instead_of_dropping_the_delivery()
    {
        var world = WaitWorlds.Chain(
            ["w"], _ => true, (plan, _) => plan.Trigger("w", ["k"], null, new WorkflowWaitCheck("Predicate")),
            node => CoreWorld.Configure(node, ("Predicate", "expr:${value} > 5")));
        var image = WaitingAtW(world, new RunImageWaitTrigger(["k"], new RunImageWaitCheck("Predicate"), null, """{"h":1}"""));
        MachineInput? Answer(int value) => world.World.Runner.DeliverAsync(
            world.Program, image, new MachineWakeDelivery("k", null, new Dictionary<string, object?> { ["value"] = value }), world.World.Process.Services, CancellationToken.None)
            .GetAwaiter().GetResult();

        await Task.CompletedTask;
        var gaveUp = Answer(99).Should().BeOfType<LeafFailed>().Subject.Error;
        var unsatisfied = Answer(1);
        var satisfied = Answer(7);

        (gaveUp.Code, gaveUp.Retryable, gaveUp.EscapesPolicy).Should().Be(("block-failed", false, false));
        unsatisfied.Should().BeNull();
        satisfied.Should().BeOfType<Woken>();
    }

    [Fact]
    public async Task A_recheck_that_ran_out_and_whose_lookup_fails_is_refused_by_name_because_no_check_is_evaluated_for_it()
    {
        var failing = false;
        var space = new WorkflowExpressionNamespace("ctx", 1, new NoPaths(),
            (_, _) => failing ? throw new InvalidOperationException("the directory is down") : Task.FromResult<IExpressionNamespaceResolver>(new Quiet()));
        var world = WaitWorlds.Chain(
            ["w"], _ => true, (plan, _) => plan.Recheck("w", TimeSpan.FromSeconds(10), null, TimeSpan.FromSeconds(30)),
            node => CoreWorld.Configure(node, ("Condition", "expr:1 == 1")), namespaces: [space]);
        var image = WaitingAtW(world, new RunImageWaitRecheck(TimeSpan.FromSeconds(10), new RunImageWaitCheck("Condition"), [], TimeSpan.FromSeconds(30)));
        failing = true;
        world.Clock.Advance(TimeSpan.FromSeconds(30));

        var timedOut = () => world.World.Runner.ResumeAsync(world.Program, image, MachineDue.TimedOut, world.World.Process.Services, CancellationToken.None);
        var due = await world.World.Runner.ResumeAsync(world.Program, image, MachineDue.RecheckDue, world.World.Process.Services, CancellationToken.None);

        (await timedOut.Should().ThrowAsync<MachineStepException>()).Which.Code.Should().Be(MachineRules.WakeLookupFailed);
        due.Should().BeOfType<WaitRechecked>();
    }

    [Fact]
    public void A_restart_point_that_holds_a_value_the_program_does_not_write_is_refused_by_name_before_the_run_goes_on()
    {
        var world = WaitWorlds.Chain(["a", "w", "b"], id => id == "w", (plan, _) => plan.Trigger("w", ["k"]));
        var image = MachineCore.Start(world.Program, world.Policy, world.World.Begin(retry: new WorkflowRetryPolicy { MaxAttempts = 2, InitialDelayMs = 1 }), T).Image;
        image = Apply(world, image, new LeafStarted(A), T);
        image = Apply(world, image, new LeafCompleted(RunImageValues.Canonicalize(world.Program, A, new Dictionary<string, object?> { ["Out"] = "a" })), T);
        image = Apply(world, image, new LeafStarted(W), T);
        image = Apply(world, image, new LeafWaits(Keys), T);
        image = Apply(world, image, new Woken(RunImageValues.Canonicalize(world.Program, W, new Dictionary<string, object?> { ["Out"] = "w" }), MachineWakeCause.Trigger), T.AddMinutes(1));
        var ghost = RunImageLiveValue.Of(MachineNodePath.Of("ghost"), "Out", JsonDocument.Parse("\"x\"").RootElement.Clone());
        var tampered = image with { Restart = image.Restart! with { LiveValues = [.. image.Restart.LiveValues, ghost] } };

        var refused = () => MachineCore.Decide(world.Program, world.Policy, tampered, T.AddMinutes(1));

        refused.Should().Throw<RunImageException>().Which.Code.Should().Be(RunImageRules.LiveValueUnknown);
        MachineCore.Decide(world.Program, world.Policy, image, T.AddMinutes(1)).Should().BeOfType<InvokeLeaf>();
    }

    [Fact]
    public void The_restart_point_holds_only_the_values_live_at_its_own_instruction()
    {
        var world = WaitWorlds.Chain(["a", "w", "b"], id => id == "w", (plan, _) => plan.Trigger("w", ["k"]));
        var image = MachineCore.Start(world.Program, world.Policy, world.World.Begin(retry: new WorkflowRetryPolicy { MaxAttempts = 2, InitialDelayMs = 1 }), T).Image;
        image = Apply(world, image, new LeafStarted(A), T);
        image = Apply(world, image, new LeafCompleted(RunImageValues.Canonicalize(world.Program, A, new Dictionary<string, object?> { ["Out"] = "a" })), T);
        image = Apply(world, image, new LeafStarted(W), T);
        image = Apply(world, image, new LeafWaits(Keys), T);

        var woken = Apply(world, image, new Woken(RunImageValues.Canonicalize(world.Program, W, new Dictionary<string, object?> { ["Out"] = "w" }), MachineWakeCause.Trigger), T.AddMinutes(1));

        woken.Restart!.LiveValues.Select(value => value.Node.ToMachine().NodeId).Should().OnlyContain(node => node == "w");
        woken.Restart.LiveValues.Should().NotBeEmpty();
    }

    [Theory]
    [InlineData(TimeoutFault.Throws)]
    [InlineData(TimeoutFault.ReturnsNull)]
    [InlineData(TimeoutFault.ReturnsWhatTheGateRefuses)]
    [InlineData(TimeoutFault.CannotReadItsValue)]
    public async Task A_timed_out_wake_whose_resumed_outputs_fail_fails_the_node_under_its_policy_instead_of_being_refused_as_late(TimeoutFault fault)
    {
        var world = WaitWorlds.Chain(["w"], _ => true, (plan, _) =>
        {
            plan.Trigger("w", ["k"], TimeSpan.FromSeconds(30));
            plan.TimeoutFaults["w"] = fault;
        });
        var image = WaitingAtW(world, new RunImageWaitTrigger(["k"], null, TimeSpan.FromSeconds(30)));
        var due = T.AddSeconds(30);
        MachineCore.Decide(world.Program, world.Policy, image, due).Should().Be(new ResumeLeaf(W, WaitBlock.DefaultTypeId, MachineDue.TimedOut));
        world.Clock.Advance(TimeSpan.FromSeconds(30));

        var answer = await world.World.Runner.ResumeAsync(world.Program, image, MachineDue.TimedOut, world.World.Process.Services, CancellationToken.None);
        var failed = answer.Should().BeOfType<LeafFailed>().Subject;
        var step = MachineCore.Apply(world.Program, world.Policy, image, failed, due);

        failed.AnswersTimeout.Should().BeTrue();
        step.Image.Ending!.Kind.Should().Be(RunImageEndingKind.Failed);
        if (fault != TimeoutFault.CannotReadItsValue)
            step.Events.OfType<NodeFinished>().Single().Status.Should().Be(WorkflowExecutionStepStatus.Failed);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_failure_of_a_due_recheck_does_not_say_it_answers_the_timeout(int failingRead)
    {
        var helpers = new Helpers();
        var world = Rechecking(helpers);
        var image = WaitingAtW(world, RecheckSpec);
        helpers.Read = reads => reads == failingRead
            ? throw new InvalidOperationException("the read failed")
            : Task.FromResult<IReadOnlyDictionary<HelperPath, object?>>(new Dictionary<HelperPath, object?> { [new HelperPath(["k"])] = "hv" });

        var answer = await world.World.Runner.ResumeAsync(world.Program, image, MachineDue.RecheckDue, world.World.Process.Services, CancellationToken.None);

        answer.Should().BeOfType<LeafFailed>().Which.AnswersTimeout.Should().BeFalse();
    }

    private sealed class Answers(Func<ResolveResult> answer) : IExpressionNamespaceResolver
    {
        public string Namespace => "ctx";

        public ResolveResult Resolve(string[] segments) => answer();
    }

    private sealed class AsBoolean : IExpressionNamespaceStaticCheck
    {
        public string Namespace => "ctx";

        public NamespacePathCheckAnswer CheckWithKeyType(IReadOnlyList<string> segments) => new(NamespacePathCheck.Yes, "Boolean");
    }

    [Theory]
    [InlineData("throws", "expr:${ctx.a} == true")]
    [InlineData("null", "expr:${ctx.a}")]
    public async Task A_condition_that_cannot_be_evaluated_fails_the_leaf_with_a_check_fault_that_does_not_answer_the_timeout(string how, string condition)
    {
        var space = new WorkflowExpressionNamespace("ctx", 1, new AsBoolean(), (_, _) => Task.FromResult<IExpressionNamespaceResolver>(
            new Answers(() => how == "throws" ? throw new InvalidOperationException("the host cannot answer") : ResolveResult.Resolved(null))));
        var world = WaitWorlds.Chain(
            ["w"], _ => true, (plan, _) => plan.Recheck("w", TimeSpan.FromSeconds(10)), node => CoreWorld.Configure(node, ("Condition", condition)), namespaces: [space],
            compilation: new ReeveWorkflow.Core.Compilation.CompilationOptions { NamespaceRegistrations = [space] });
        var image = WaitingAtW(world, RecheckSpec);

        var answer = await world.World.Runner.ResumeAsync(world.Program, image, MachineDue.RecheckDue, world.World.Process.Services, CancellationToken.None);

        var failed = answer.Should().BeOfType<LeafFailed>().Subject;
        failed.AnswersTimeout.Should().BeFalse();
        failed.Error.Code.Should().Be(WorkflowErrorCodes.ExpressionRuntimeError);
    }

    private sealed class GivesUp : IExpressionNamespaceResolver
    {
        public string Namespace => "ctx";

        public ResolveResult Resolve(string[] segments) => throw new OperationCanceledException("the directory gave up");
    }

    private sealed class AnyInt : IExpressionNamespaceStaticCheck
    {
        public string Namespace => "ctx";

        public NamespacePathCheckAnswer CheckWithKeyType(IReadOnlyList<string> segments) => new(NamespacePathCheck.Yes, "Int");
    }

    [Fact]
    public async Task A_condition_whose_evaluation_gives_up_is_asked_again_when_due_and_dropped_when_delivered_like_a_failed_lookup()
    {
        var space = new WorkflowExpressionNamespace("ctx", 1, new AnyInt(), (_, _) => Task.FromResult<IExpressionNamespaceResolver>(new GivesUp()));
        var world = WaitWorlds.Chain(
            ["w"], _ => true, (plan, _) => plan.Recheck("w", TimeSpan.FromSeconds(10), ["k"]), node => CoreWorld.Configure(node, ("Condition", "expr:${ctx.a} == 1")), namespaces: [space],
            compilation: new ReeveWorkflow.Core.Compilation.CompilationOptions { NamespaceRegistrations = [space] });
        var image = WaitingAtW(world, new RunImageWaitRecheck(TimeSpan.FromSeconds(10), new RunImageWaitCheck("Condition"), ["k"], null));

        var due = await world.World.Runner.ResumeAsync(world.Program, image, MachineDue.RecheckDue, world.World.Process.Services, CancellationToken.None);
        var delivered = await world.World.Runner.DeliverAsync(world.Program, image, new MachineWakeDelivery("k"), world.World.Process.Services, CancellationToken.None);

        due.Should().BeOfType<WaitRechecked>();
        delivered.Should().BeNull();
    }

    [Fact]
    public async Task Cancelled_resume_read_fails_the_node_where_1x_leaves_the_row_taken_and_the_run_stranded()
    {
        var predicate = WaitWorlds.Chain(
            ["w"], _ => true, (plan, _) => plan.Trigger("w", ["k"], null, new WorkflowWaitCheck("Predicate")),
            node => CoreWorld.Configure(node, ("Predicate", "expr:${value} > 5")));
        var predicateImage = WaitingAtW(predicate, new RunImageWaitTrigger(["k"], new RunImageWaitCheck("Predicate"), null, """{"h":1}"""));
        var helpers = new Helpers();
        var recheck = Rechecking(helpers);
        var recheckImage = WaitingAtW(recheck, RecheckSpec);
        helpers.Read = reads => reads == 1
            ? Task.FromResult<IReadOnlyDictionary<HelperPath, object?>>(new Dictionary<HelperPath, object?> { [new HelperPath(["k"])] = "hv" })
            : throw new OperationCanceledException("the read gave up");

        var byBlock = await predicate.World.Runner.DeliverAsync(
            predicate.Program, predicateImage, new MachineWakeDelivery("k", null, new Dictionary<string, object?> { ["value"] = 99 }), predicate.World.Process.Services, CancellationToken.None);
        var byRead = await recheck.World.Runner.ResumeAsync(recheck.Program, recheckImage, MachineDue.RecheckDue, recheck.World.Process.Services, CancellationToken.None);

        foreach (var answer in new[] { byBlock, byRead })
        {
            var failed = answer.Should().BeOfType<LeafFailed>().Subject;
            (failed.Error.Code, failed.Error.ExceptionType, failed.Error.EscapesPolicy).Should().Be(("block-failed", "OperationCanceledException", false));
        }
    }

    [Fact]
    public void A_faulted_wake_that_answers_the_timeout_is_replayed_for_every_attempt_and_the_budget_starts_once()
    {
        var world = WaitWorlds.Chain(["w"], _ => true, (plan, _) => plan.Trigger("w", ["k"], TimeSpan.FromSeconds(30)));
        var spec = new RunImageWaitTrigger(["k"], null, TimeSpan.FromSeconds(30));
        var image = MachineCore.Start(world.Program, world.Policy, world.World.Begin(retry: new WorkflowRetryPolicy { MaxAttempts = 3, InitialDelayMs = 1 }), T).Image;
        image = Apply(world, image, new LeafStarted(W), T);
        image = Apply(world, image, new LeafWaits(spec), T);

        var step = MachineCore.Apply(world.Program, world.Policy, image, new LeafFailed(Error("the timeout outputs fault"), null, true), T.AddSeconds(30));
        var (ended, later) = AttemptSteps.Through(world.Program, world.Policy, step.Image, T.AddSeconds(30));
        var events = step.Events.Concat(later).ToList();

        step.Image.Pending.Should().BeOfType<RunImageRestarting>();
        ended.Ending!.Kind.Should().Be(RunImageEndingKind.Failed);
        ended.Clock.Attempt.Should().Be(3);
        ended.Clock.SegmentFirstAttempt.Should().Be(1);
        events.OfType<NodeFinished>().Select(finished => (finished.Attempt, finished.Status)).Should().Equal(
            (1, WorkflowExecutionStepStatus.Failed), (2, WorkflowExecutionStepStatus.Failed), (3, WorkflowExecutionStepStatus.Failed));
        events.OfType<NodeLogged>().Count(entry => entry.Level == LogEntryLevel.Error).Should().Be(3);
        events.OfType<NodeWaiting>().Should().BeEmpty();
    }

    [Fact]
    public void A_restart_point_with_a_fault_away_from_a_leaf_that_waits_by_contract_or_with_flags_a_wake_never_writes_is_refused_by_name()
    {
        var world = WaitWorlds.Chain(["a", "w", "b"], id => id == "w", (plan, _) => plan.Trigger("w", ["k"]));
        var image = MachineCore.Start(world.Program, world.Policy, world.World.Begin(retry: new WorkflowRetryPolicy { MaxAttempts = 2, InitialDelayMs = 1 }), T).Image;
        image = Apply(world, image, new LeafStarted(A), T);
        image = Apply(world, image, new LeafCompleted(RunImageValues.Canonicalize(world.Program, A, new Dictionary<string, object?> { ["Out"] = "a" })), T);
        image = Apply(world, image, new LeafStarted(W), T);
        image = Apply(world, image, new LeafWaits(Keys), T);
        var woken = Apply(world, image, new Woken(RunImageValues.Canonicalize(world.Program, W, new Dictionary<string, object?> { ["Out"] = "w" }), MachineWakeCause.Trigger), T.AddMinutes(1));
        var fault = new RunImageRestartFault(Error("the wake faults"), "{}");
        var atW = world.Program.Instructions.ToList().FindIndex(instruction => instruction is MachineLeaf leaf && leaf.Node == W);
        var images = new[]
        {
            woken with { Restart = woken.Restart! with { Ip = world.Program.Instructions.Count - 1, Fault = fault } },
            woken with { Restart = woken.Restart! with { Fault = fault } },
            woken with { Restart = woken.Restart! with { Ip = atW, Fault = fault with { Error = fault.Error with { Retryable = true } } } },
            woken with { Restart = woken.Restart! with { Ip = atW, Fault = fault with { Error = fault.Error with { EscapesPolicy = true } } } },
        };
        var placed = woken with { Restart = woken.Restart! with { Ip = atW, Fault = fault } };

        foreach (var misplaced in images)
        {
            var refused = () => MachineCore.Decide(world.Program, world.Policy, misplaced, T.AddMinutes(1));
            refused.Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.RestartFaultInvalid);
        }

        MachineCore.Decide(world.Program, world.Policy, placed, T.AddMinutes(1)).Should().BeOfType<InvokeLeaf>();
    }
}
