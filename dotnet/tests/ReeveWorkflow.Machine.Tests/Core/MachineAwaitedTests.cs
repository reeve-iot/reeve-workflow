using System.Net;
using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;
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
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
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

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_timer_of_the_world_that_a_leaf_creates_and_disposes_before_it_completes_is_not_refused()
    {
        await using var echo = new EchoServer();
        var scenario = Awaited("timer created and disposed", (core, world) =>
            core.State.Behaviours["b"] = async call =>
            {
                var timer = world().Time.CreateTimer(_ => { }, null, TimeSpan.FromHours(1), Timeout.InfiniteTimeSpan);
                timer.Dispose();
                return Answer(call, await echo.RoundTripAsync("after the timer"));
            });

        await PassesBothChecksAsync(scenario);
        var run = await new MachineReferenceDriver(scenario.Create()).RunAsync();

        run.Outcome.Should().BeOfType<Completed>();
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
    public async Task The_1x_walk_does_not_move_the_clock_while_a_block_runs_even_when_a_live_wait_of_the_world_exists_outside_the_block()
    {
        await using var echo = new EchoServer();
        var observed = new List<bool>();
        var scenario = new MachineScenario("a stray wait", () =>
        {
            MachineWorld? world = null;
            var core = Chain(["a"]);
            core.State.Behaviours["a"] = async call =>
            {
                var before = core.Clock.GetUtcNow();
                var echoed = await echo.RoundTripAsync("stray");
                lock (observed)
                    observed.Add(core.Clock.GetUtcNow() == before);
                return Answer(call, echoed);
            };
            world = new MachineWorld(
                core.World.Compiled, () => LeafWorld.BlocksWith(new StraysAWait(new RecordingBlock(core.State, true, false, ScriptBlock.Id, "Script"), () => world!.Time)),
                core.Clock, core.Begin(), leafMode: MachineLeafMode.Awaited);
            return world;
        });

        await MachineOneXRunner.RunAsync(scenario.Create());

        observed.Should().Equal(true);
    }

    [Fact]
    public void A_world_is_pumped_until_it_opts_in_and_the_mode_never_changes_by_itself()
    {
        var world = Chain(["a"]).World;

        var awaited = world.WithLeafMode(MachineLeafMode.Awaited);

        world.LeafMode.Should().Be(MachineLeafMode.Pumped);
        awaited.LeafMode.Should().Be(MachineLeafMode.Awaited);
        awaited.WithStart(world.Start).LeafMode.Should().Be(MachineLeafMode.Awaited);
    }

    private sealed class StraysAWait(RecordingBlock inner, Func<TimeProvider> time) : IWorkflowBlockFactory
    {
        public string BlockTypeId => inner.BlockTypeId;
        public string DisplayName => inner.DisplayName;
        public string Description => inner.Description;
        public string Category => inner.Category;
        public bool IsIdempotent => inner.IsIdempotent;
        public IReadOnlyCollection<BlockPortDefinition> Inputs => inner.Inputs;
        public IReadOnlyCollection<BlockPortDefinition> Outputs => inner.Outputs;

        public IWorkflowBlockPlugin Create()
        {
            _ = Task.Delay(TimeSpan.FromSeconds(1), time());
            return inner.Create();
        }
    }
}
