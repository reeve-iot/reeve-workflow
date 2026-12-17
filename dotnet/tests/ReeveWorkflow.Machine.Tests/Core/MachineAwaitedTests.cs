using System.Net;
using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using ReeveWorkflow.Machine.Tests.Leaf;
using static ReeveWorkflow.Machine.Tests.Core.CoreWorld;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineAwaitedTests
{
    private const int HangGuardMilliseconds = 60_000;

    private static readonly IReadOnlyDictionary<string, object?> NoOutputs = new Dictionary<string, object?>();

    private sealed class EchoServer : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        private readonly Task accepting;

        public EchoServer()
        {
            listener.Start();
            accepting = AcceptAsync();
        }

        public async Task<string> RoundTripAsync(string text)
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port).ConfigureAwait(false);
            var stream = client.GetStream();
            var sent = Encoding.UTF8.GetBytes(text);
            await stream.WriteAsync(sent).ConfigureAwait(false);
            var received = new byte[sent.Length];
            await stream.ReadExactlyAsync(received).ConfigureAwait(false);
            return Encoding.UTF8.GetString(received);
        }

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            listener.Stop();
            await accepting;
            stop.Dispose();
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                    _ = EchoAsync(await listener.AcceptTcpClientAsync(stop.Token).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException or InvalidOperationException)
            {
            }
        }

        private static async Task EchoAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    var buffer = new byte[256];
                    int read;
                    while ((read = await stream.ReadAsync(buffer).ConfigureAwait(false)) > 0)
                        await stream.WriteAsync(buffer.AsMemory(0, read)).ConfigureAwait(false);
                }
                catch (IOException)
                {
                }
            }
        }
    }

    private static IReadOnlyDictionary<string, object?> Answer(RecordingCall call, string what) =>
        new Dictionary<string, object?> { ["Out"] = $"{call.NodeId}:{what}", ["Extra"] = "x" };

    private static MachineScenario Awaited(
        string name, Action<CoreWorld, Func<MachineWorld>> script, string[]? nodes = null, Action<WorkflowNodeDefinition>? tune = null,
        Func<CoreWorld, MachineRunStart>? begin = null) => new(name, () =>
    {
        MachineWorld? world = null;
        var core = Chain(nodes ?? ["a", "b", "c"], tune);
        script(core, () => world!);
        world = core.World.WithStart((begin ?? (built => built.Begin()))(core)).WithLeafMode(MachineLeafMode.Awaited);
        return world;
    });

    private static void Configured(WorkflowNodeDefinition node, string id, params (string Key, object Value)[] config)
    {
        if (node.Id == id)
            Configure(node, config);
    }

    private static async Task PassesBothChecksAsync(MachineScenario scenario)
    {
        var cut = await MachineHarness.CutAnywhereAsync(scenario);
        var differential = await MachineHarness.DifferentialAsync(scenario);

        cut.Cuts.Should().BeGreaterThan(3);
        cut.CrashCuts.Should().BeGreaterThan(0);
        differential.Steps.Should().BeGreaterThan(0);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_block_that_awaits_a_task_run_and_then_yields_passes_cut_anywhere_and_the_differential()
    {
        var scenario = Awaited("task run and yield", (core, _) =>
        {
            foreach (var node in new[] { "a", "b", "c" })
            {
                core.State.Behaviours[node] = async call =>
                {
                    var sum = await Task.Run(() => Enumerable.Range(1, 100).Sum());
                    await Task.Yield();
                    return Answer(call, sum.ToString());
                };
            }
        });

        await PassesBothChecksAsync(scenario);
        var run = await new MachineReferenceDriver(scenario.Create()).RunAsync();

        run.Outcome.Should().BeOfType<Completed>();
        run.Events.OfType<NodeFinished>().Select(finished => finished.Outputs!["Out"].GetString()).Should().Equal("a:5050", "b:5050", "c:5050");
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_block_that_does_io_against_a_local_server_passes_cut_anywhere_and_the_differential()
    {
        await using var echo = new EchoServer();
        var scenario = Awaited("loopback echo", (core, _) =>
        {
            foreach (var node in new[] { "a", "b", "c" })
                core.State.Behaviours[node] = async call => Answer(call, await echo.RoundTripAsync($"hello {call.NodeId}"));
        });

        await PassesBothChecksAsync(scenario);
        var run = await new MachineReferenceDriver(scenario.Create()).RunAsync();

        run.Events.OfType<NodeFinished>().Select(finished => finished.Outputs!["Out"].GetString()).Should().Equal("a:hello a", "b:hello b", "c:hello c");
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_wait_between_two_leaves_that_do_io_moves_the_clock_only_between_the_steps_on_both_sides_and_both_checks_pass()
    {
        await using var echo = new EchoServer();
        var observed = new List<(string Node, DateTimeOffset Before, DateTimeOffset After)>();
        var scenario = Awaited("io, run backoff, io", (core, _) =>
        {
            foreach (var node in new[] { "a", "b" })
            {
                core.State.Behaviours[node] = async call =>
                {
                    var before = core.Clock.GetUtcNow();
                    var echoed = await echo.RoundTripAsync($"hi {call.NodeId}");
                    lock (observed)
                        observed.Add((call.NodeId, before, core.Clock.GetUtcNow()));
                    return call is { NodeId: "b", Number: 1 } ? throw new InvalidOperationException("boom") : Answer(call, echoed);
                };
            }
        }, ["a", "b"], begin: core => core.Begin(timeoutSeconds: 60, retry: new WorkflowRetryPolicy { MaxAttempts = 2, InitialDelayMs = 3000 }));

        await PassesBothChecksAsync(scenario);
        observed.Clear();
        var world = scenario.Create();
        var run = await new MachineReferenceDriver(world).RunAsync();

        run.Outcome.Should().BeOfType<Completed>();
        observed.Should().OnlyContain(entry => entry.Before == entry.After);
        observed.Select(entry => entry.Node).Should().Equal("a", "b", "a", "b");
        observed.Select(entry => entry.Before).Distinct().Should().Equal(Start, Start + TimeSpan.FromSeconds(3));
        world.Clock.GetUtcNow().Should().Be(Start + TimeSpan.FromSeconds(3));
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_block_that_fails_after_io_under_a_retry_policy_with_backoff_passes_both_checks_and_waits_out_the_backoff_on_the_clock()
    {
        await using var echo = new EchoServer();
        var scenario = Awaited("io then a retried failure", (core, _) =>
        {
            core.State.Behaviours["b"] = async call =>
            {
                var echoed = await echo.RoundTripAsync($"try {call.Number}");
                return call.Number < 3 ? throw new HttpRequestException(echoed) : Answer(call, echoed);
            };
        }, tune: node => Configured(node, "b", ("retryCount", 2), ("retryBackoffSeconds", 2)));

        await PassesBothChecksAsync(scenario);
        var world = scenario.Create();
        var run = await new MachineReferenceDriver(world).RunAsync();

        run.Outcome.Should().BeOfType<Completed>();
        world.Ledger!.CallsOf("b").Should().Be(3);
        world.Clock.GetUtcNow().Should().Be(Start + TimeSpan.FromSeconds(2 + 4));
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_node_timeout_that_is_armed_never_fires_while_a_leaf_does_io_and_the_clock_stays_where_it_was_on_both_sides()
    {
        await using var echo = new EchoServer();
        var scenario = Awaited("armed timeout", (core, _) =>
            core.State.Behaviours["b"] = async call => Answer(call, await echo.RoundTripAsync("slow")),
            tune: node => Configured(node, "b", ("timeoutSeconds", 1), ("retryEnabled", false)));

        await PassesBothChecksAsync(scenario);
        var onTheMachine = scenario.Create();
        var run = await new MachineReferenceDriver(onTheMachine).RunAsync();
        var onOneX = scenario.Create();
        await MachineOneXRunner.RunAsync(onOneX);

        run.Outcome.Should().BeOfType<Completed>();
        onTheMachine.Clock.GetUtcNow().Should().Be(Start);
        onOneX.Clock.GetUtcNow().Should().Be(Start);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_leaf_that_waits_on_the_clock_of_the_world_is_refused_by_name_on_both_sides_and_never_hangs()
    {
        var scenario = Awaited("delay on the world clock", (core, world) =>
            core.State.Behaviours["b"] = async call =>
            {
                await Task.Delay(TimeSpan.FromHours(1), world().Time);
                return Answer(call, "late");
            });

        var onTheMachine = await FluentActions.Awaiting(() => new MachineReferenceDriver(scenario.Create()).RunAsync()).Should().ThrowAsync<MachineDriverException>();
        var onOneX = await FluentActions.Awaiting(() => MachineOneXRunner.RunAsync(scenario.Create())).Should().ThrowAsync<MachineDriverException>();

        onTheMachine.Which.Code.Should().Be(MachineDriverRules.AwaitedLeafWaitsOnTheClock);
        onTheMachine.Which.Message.Should().Contain("The leaf 'b'");
        onOneX.Which.Code.Should().Be(MachineDriverRules.AwaitedLeafWaitsOnTheClock);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_leaf_that_waits_on_a_token_cancelled_by_a_timer_of_the_world_is_refused_by_name_too()
    {
        var scenario = Awaited("token cancelled by the world clock", (core, world) =>
            core.State.Behaviours["b"] = async call =>
            {
                using var source = new CancellationTokenSource(TimeSpan.FromMinutes(5), world().Time);
                await Task.Delay(Timeout.Infinite, source.Token);
                return Answer(call, "late");
            });

        var onTheMachine = await FluentActions.Awaiting(() => new MachineReferenceDriver(scenario.Create()).RunAsync()).Should().ThrowAsync<MachineDriverException>();
        var onOneX = await FluentActions.Awaiting(() => MachineOneXRunner.RunAsync(scenario.Create())).Should().ThrowAsync<MachineDriverException>();

        onTheMachine.Which.Code.Should().Be(MachineDriverRules.AwaitedLeafWaitsOnTheClock);
        onOneX.Which.Code.Should().Be(MachineDriverRules.AwaitedLeafWaitsOnTheClock);
    }

    private static async Task RefusedEveryTimeAsync(MachineScenario scenario, string code)
    {
        for (var run = 0; run < 20; run++)
        {
            var onTheMachine = await FluentActions.Awaiting(() => new MachineReferenceDriver(scenario.Create()).RunAsync()).Should().ThrowAsync<MachineDriverException>();
            var onOneX = await FluentActions.Awaiting(() => MachineOneXRunner.RunAsync(scenario.Create())).Should().ThrowAsync<MachineDriverException>();
            onTheMachine.Which.Code.Should().Be(code);
            onOneX.Which.Code.Should().Be(code);
        }
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_timer_of_the_world_that_a_leaf_creates_and_disposes_before_it_completes_is_still_refused_every_time_on_both_sides()
    {
        await using var echo = new EchoServer();
        var scenario = Awaited("timer created and disposed", (core, world) =>
            core.State.Behaviours["b"] = async call =>
            {
                var timer = world().Time.CreateTimer(_ => { }, null, TimeSpan.FromHours(1), Timeout.InfiniteTimeSpan);
                timer.Dispose();
                return Answer(call, await echo.RoundTripAsync("after the timer"));
            });

        await RefusedEveryTimeAsync(scenario, MachineDriverRules.AwaitedLeafWaitsOnTheClock);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_guard_on_the_clock_of_the_world_around_io_that_completes_is_refused_every_time_on_both_sides()
    {
        await using var echo = new EchoServer();
        var scenario = Awaited("guard on the world clock", (core, world) =>
            core.State.Behaviours["b"] = async call =>
            {
                using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30), world().Time);
                return Answer(call, await echo.RoundTripAsync("guarded").WaitAsync(guard.Token));
            });

        await RefusedEveryTimeAsync(scenario, MachineDriverRules.AwaitedLeafWaitsOnTheClock);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task The_same_guard_on_a_time_provider_that_is_not_the_world_s_passes_cut_anywhere_and_the_differential()
    {
        await using var echo = new EchoServer();
        var separate = new FakeTimeProvider(Start);
        var scenario = Awaited("guard on another clock", (core, _) =>
            core.State.Behaviours["b"] = async call =>
            {
                using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30), separate);
                return Answer(call, await echo.RoundTripAsync("guarded").WaitAsync(guard.Token));
            });

        await PassesBothChecksAsync(scenario);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_timer_that_a_leaf_leaks_is_refused_at_that_leaf_and_the_next_leaf_is_not_blamed()
    {
        var scenario = Awaited("a leaked timer", (core, world) =>
            core.State.Behaviours["a"] = call =>
            {
                _ = world().Time.CreateTimer(_ => { }, null, TimeSpan.FromHours(1), Timeout.InfiniteTimeSpan);
                return Task.FromResult(Answer(call, "leaked"));
            });

        var onTheMachine = await FluentActions.Awaiting(() => new MachineReferenceDriver(scenario.Create()).RunAsync()).Should().ThrowAsync<MachineDriverException>();

        onTheMachine.Which.Code.Should().Be(MachineDriverRules.AwaitedLeafWaitsOnTheClock);
        onTheMachine.Which.Message.Should().StartWith("The leaf 'a'");
        await RefusedEveryTimeAsync(scenario, MachineDriverRules.AwaitedLeafWaitsOnTheClock);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_timer_of_the_world_created_outside_a_block_while_the_walk_runs_is_refused_every_time_on_both_sides()
    {
        var scenario = new MachineScenario("a stray wait", () =>
        {
            MachineWorld? world = null;
            var core = Chain(["a"]);
            world = new MachineWorld(
                core.World.Compiled,
                () => LeafWorld.BlocksWith(new WrappedBlock(new RecordingBlock(core.State, true, false, ScriptBlock.Id, "Script"), false, () => Task.Delay(TimeSpan.FromHours(1), world!.Time))),
                core.Clock, core.Begin(), leafMode: MachineLeafMode.Awaited);
            return world;
        });

        await RefusedEveryTimeAsync(scenario, MachineDriverRules.AwaitedLeafWaitsOnTheClock);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_timer_of_the_world_that_exists_before_the_walk_starts_is_not_waited_for_by_the_1x_walk()
    {
        await using var echo = new EchoServer();
        var scenario = Awaited("a timer from before", (core, _) =>
            core.State.Behaviours["a"] = async call => Answer(call, await echo.RoundTripAsync("early")), ["a"]);
        var world = scenario.Create();
        var before = Task.Delay(TimeSpan.FromHours(1), world.Time);

        await MachineOneXRunner.RunAsync(world);

        before.IsCompleted.Should().BeFalse();
        world.Clock.GetUtcNow().Should().Be(Start);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_program_with_a_block_that_can_suspend_is_refused_by_name_on_both_sides_before_anything_runs()
    {
        var scenario = new MachineScenario("a suspending block", () =>
        {
            var core = Chain(["a", "b"]);
            var world = new MachineWorld(
                core.World.Compiled, () => LeafWorld.BlocksWith(new WrappedBlock(new RecordingBlock(core.State, true, false, ScriptBlock.Id, "Script"), true, null)),
                core.Clock, core.Begin(), ledger: core.State, leafMode: MachineLeafMode.Awaited);
            return world;
        });

        await RefusedEveryTimeAsync(scenario, MachineDriverRules.AwaitedBlockCanSuspend);
        scenario.Create().Ledger!.CallsOf("a").Should().Be(0);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_run_attempt_backoff_longer_than_the_run_deadline_is_waited_out_because_the_deadline_belongs_to_the_attempt_that_ended()
    {
        var scenario = Awaited("attempt wait past the old deadline", (core, _) =>
            core.State.Throw("a", _ => new InvalidOperationException("boom")),
            ["a"], begin: core => core.Begin(timeoutSeconds: 10, retry: new WorkflowRetryPolicy { MaxAttempts = 2, InitialDelayMs = 20_000 }));

        var world = scenario.Create();
        var run = await new MachineReferenceDriver(world).RunAsync();
        var report = await MachineHarness.DifferentialAsync(scenario);

        run.Outcome.Should().BeOfType<Failed>();
        run.Events.OfType<RunFinished>().Select(finished => finished.Attempt).Should().Equal(1, 2);
        world.Clock.GetUtcNow().Should().Be(Start + TimeSpan.FromSeconds(20));
        report.Attempts.Should().Be(2);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_leaf_that_moves_the_clock_is_refused_by_name_on_both_sides()
    {
        var scenario = Awaited("a leaf that advances the clock", (core, _) =>
            core.State.Behaviours["b"] = async call =>
            {
                await Task.Yield();
                core.Clock.Advance(TimeSpan.FromSeconds(1));
                return Answer(call, "moved");
            });

        var onTheMachine = await FluentActions.Awaiting(() => new MachineReferenceDriver(scenario.Create()).RunAsync()).Should().ThrowAsync<MachineDriverException>();
        var onOneX = await FluentActions.Awaiting(() => MachineOneXRunner.RunAsync(scenario.Create())).Should().ThrowAsync<MachineDriverException>();

        onTheMachine.Which.Code.Should().Be(MachineDriverRules.AwaitedClockMoved);
        onOneX.Which.Code.Should().Be(MachineDriverRules.AwaitedClockMoved);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_backoff_that_reaches_the_deadline_of_the_run_is_refused_by_name_on_both_sides_because_a_timeout_is_never_fired()
    {
        var scenario = Awaited("backoff past the deadline", (core, _) =>
            core.State.Throw("a", _ => new HttpRequestException("net")),
            ["a"], node => Configured(node, "a", ("retryCount", 1), ("retryBackoffSeconds", 20)), core => core.Begin(timeoutSeconds: 10));

        var onTheMachine = await FluentActions.Awaiting(() => new MachineReferenceDriver(scenario.Create()).RunAsync()).Should().ThrowAsync<MachineDriverException>();
        var onOneX = await FluentActions.Awaiting(() => MachineOneXRunner.RunAsync(scenario.Create())).Should().ThrowAsync<MachineDriverException>();

        onTheMachine.Which.Code.Should().Be(MachineDriverRules.AwaitedTimeoutNeeded);
        onOneX.Which.Code.Should().Be(MachineDriverRules.AwaitedTimeoutNeeded);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_world_that_has_not_opted_in_refuses_a_leaf_that_leaves_the_pump_and_the_same_world_in_awaited_mode_runs_it()
    {
        var pumped = Awaited("task run", (core, _) =>
            core.State.Behaviours["b"] = async call =>
            {
                await Task.Yield();
                await Task.Yield();
                return Answer(call, "done");
            });
        var codes = new List<string>();

        for (var run = 0; run < 20; run++)
        {
            var refused = await FluentActions.Awaiting(() => new MachineReferenceDriver(pumped.Create().WithLeafMode(MachineLeafMode.Pumped)).RunAsync())
                .Should().ThrowAsync<MachineDriverException>();
            codes.Add(refused.Which.Code);
        }

        var awaited = await new MachineReferenceDriver(pumped.Create()).RunAsync();

        codes.Should().OnlyContain(code => code == MachineDriverRules.LeftThePump || code == MachineDriverRules.LeafStuck);
        awaited.Outcome.Should().BeOfType<Completed>();
    }

    private sealed class WrappedBlock(RecordingBlock inner, bool canSuspend, Func<Task>? onCreate) : IWorkflowBlockFactory
    {
        public string BlockTypeId => inner.BlockTypeId;
        public string DisplayName => inner.DisplayName;
        public string Description => inner.Description;
        public string Category => inner.Category;
        public bool IsIdempotent => inner.IsIdempotent;
        public bool CanSuspend => canSuspend;
        public IReadOnlyCollection<BlockPortDefinition> Inputs => inner.Inputs;
        public IReadOnlyCollection<BlockPortDefinition> Outputs => inner.Outputs;

        public IWorkflowBlockPlugin Create()
        {
            _ = onCreate?.Invoke();
            return inner.Create();
        }
    }
}
