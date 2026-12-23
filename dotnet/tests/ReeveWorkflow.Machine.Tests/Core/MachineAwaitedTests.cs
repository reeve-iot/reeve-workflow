using System.Net;
using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using ReeveWorkflow.Machine.Tests.Leaf;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;
using static ReeveWorkflow.Machine.Tests.Core.CoreWorld;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineAwaitedTests
{
    private const int HangGuardMilliseconds = 60_000;

    private static readonly IReadOnlyDictionary<string, object?> NoOutputs = new Dictionary<string, object?>();

    internal sealed class EchoServer : IAsyncDisposable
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

    internal static MachineScenario TaskRunAndYield()
    {
        return Awaited("task run and yield", (core, _) =>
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
    }

    internal static MachineScenario LoopbackEcho(EchoServer echo)
    {
        return Awaited("loopback echo", (core, _) =>
        {
            foreach (var node in new[] { "a", "b", "c" })
                core.State.Behaviours[node] = async call => Answer(call, await echo.RoundTripAsync($"hello {call.NodeId}"));
        });
    }

    internal static MachineScenario IoRunBackoffIo(EchoServer echo, List<(string Node, DateTimeOffset Before, DateTimeOffset After)> observed)
    {
        return Awaited("io, run backoff, io", (core, _) =>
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
    }

    internal static MachineScenario IoThenARetriedFailure(EchoServer echo)
    {
        return Awaited("io then a retried failure", (core, _) =>
        {
            core.State.Behaviours["b"] = async call =>
            {
                var echoed = await echo.RoundTripAsync($"try {call.Number}");
                return call.Number < 3 ? throw new HttpRequestException(echoed) : Answer(call, echoed);
            };
        }, tune: node => Configured(node, "b", ("retryCount", 2), ("retryBackoffSeconds", 2)));
    }

    internal static MachineScenario ArmedTimeout(EchoServer echo)
    {
        return Awaited("armed timeout", (core, _) =>
            core.State.Behaviours["b"] = async call => Answer(call, await echo.RoundTripAsync("slow")),
            tune: node => Configured(node, "b", ("timeoutSeconds", 1), ("retryEnabled", false)));
    }

    internal static MachineScenario GuardOnAServiceClock(EchoServer echo)
    {
        return new MachineScenario("guard on a service clock", () =>
        {
            var core = Custom(
                Graph(
                    [StartNode(), Node("a", ServiceBlock.Id), Node("out", WorkflowGraphHelpers.WorkflowOutputBlockTypeId)],
                    [Edge("e0", "start", "a"), Edge("o1", "a", "out", ("Out", "Result"))]),
                Signature(inputs: [("Name", PortValueType.String, false)], outputs: [("Result", PortValueType.String, false)]),
                extraBlocks: [new ServiceBlock(echo)],
                services: () => new ServiceCollection().AddSingleton<TimeProvider>(new FakeTimeProvider(Start)).BuildServiceProvider());
            return core.World.WithLeafMode(MachineLeafMode.Awaited);
        });
    }

    internal static MachineScenario AttemptWaitPastTheOldDeadline()
    {
        return Awaited("attempt wait past the old deadline", (core, _) =>
            core.State.Throw("a", _ => new InvalidOperationException("boom")),
            ["a"], begin: core => core.Begin(timeoutSeconds: 10, retry: new WorkflowRetryPolicy { MaxAttempts = 2, InitialDelayMs = 20_000 }));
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
        var scenario = TaskRunAndYield();

        await PassesBothChecksAsync(scenario);
        var run = await new MachineReferenceDriver(scenario.Create()).RunAsync();

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        run.Events.OfType<NodeFinished>().Select(finished => finished.Outputs!["Out"].GetString()).Should().Equal("a:5050", "b:5050", "c:5050");
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_block_that_does_io_against_a_local_server_passes_cut_anywhere_and_the_differential()
    {
        await using var echo = new EchoServer();
        var scenario = LoopbackEcho(echo);

        await PassesBothChecksAsync(scenario);
        var run = await new MachineReferenceDriver(scenario.Create()).RunAsync();

        run.Events.OfType<NodeFinished>().Select(finished => finished.Outputs!["Out"].GetString()).Should().Equal("a:hello a", "b:hello b", "c:hello c");
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_wait_between_two_leaves_that_do_io_moves_the_clock_only_between_the_steps_on_both_sides_and_both_checks_pass()
    {
        await using var echo = new EchoServer();
        var observed = new List<(string Node, DateTimeOffset Before, DateTimeOffset After)>();
        var scenario = IoRunBackoffIo(echo, observed);

        await PassesBothChecksAsync(scenario);
        observed.Clear();
        var world = scenario.Create();
        var run = await new MachineReferenceDriver(world).RunAsync();

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        observed.Should().OnlyContain(entry => entry.Before == entry.After);
        observed.Select(entry => entry.Node).Should().Equal("a", "b", "a", "b");
        observed.Select(entry => entry.Before).Distinct().Should().Equal(Start, Start + TimeSpan.FromSeconds(3));
        world.Clock.GetUtcNow().Should().Be(Start + TimeSpan.FromSeconds(3));
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_block_that_fails_after_io_under_a_retry_policy_with_backoff_passes_both_checks_and_waits_out_the_backoff_on_the_clock()
    {
        await using var echo = new EchoServer();
        var scenario = IoThenARetriedFailure(echo);

        await PassesBothChecksAsync(scenario);
        var world = scenario.Create();
        var run = await new MachineReferenceDriver(world).RunAsync();

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        world.Ledger!.CallsOf("b").Should().Be(3);
        world.Clock.GetUtcNow().Should().Be(Start + TimeSpan.FromSeconds(2 + 4));
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_node_timeout_that_is_armed_never_fires_while_a_leaf_does_io_and_the_clock_stays_where_it_was_on_both_sides()
    {
        await using var echo = new EchoServer();
        var scenario = ArmedTimeout(echo);

        await PassesBothChecksAsync(scenario);
        var onTheMachine = scenario.Create();
        var run = await new MachineReferenceDriver(onTheMachine).RunAsync();
        var onOneX = scenario.Create();
        await MachineOneXRunner.RunAsync(onOneX);

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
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
    public async Task The_same_guard_on_a_pinned_time_provider_from_the_services_of_the_world_passes_cut_anywhere_and_the_differential()
    {
        await using var echo = new EchoServer();
        var scenario = GuardOnAServiceClock(echo);

        await MachineHarness.CutAnywhereAsync(scenario);
        await MachineHarness.DifferentialAsync(scenario);
        var run = await new MachineReferenceDriver(scenario.Create()).RunAsync();

        run.Events.OfType<NodeFinished>().Single(finished => finished.Node.NodeId == "a").Outputs!["Out"].GetString().Should().Be("budgeted");
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_timer_operation_in_flight_never_shows_the_walk_as_parked_or_the_run_as_settled()
    {
        await using var echo = new EchoServer();
        var scenario = Awaited("backoff after io", (core, _) =>
            core.State.Behaviours["b"] = async call =>
            {
                var echoed = await echo.RoundTripAsync("try");
                return call.Number < 3 ? throw new HttpRequestException(echoed) : Answer(call, echoed);
            }, tune: node => Configured(node, "b", ("retryCount", 2), ("retryBackoffSeconds", 2)));
        var world = scenario.Create();
        var seen = new List<(AwaitedWalkView View, AwaitedState Look)>();
        using var scope = world.Tracking.OpenRun();
        world.Tracking.BetweenBeginAndRecord = () =>
        {
            lock (seen)
                seen.Add((world.Tracking.ViewOfWalk(), world.Tracking.Look(scope)));
        };

        var run = await MachineOneXRunner.RunAsync(world);

        run.Outputs.Should().NotBeNull();
        seen.Should().NotBeEmpty();
        seen.Should().OnlyContain(entry => entry.View is WalkRunning && entry.Look is AwaitedUnsettled);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_timer_that_work_left_behind_by_a_leaf_creates_after_the_leaf_completed_is_refused_as_outside_a_leaf()
    {
        var released = new ManualResetEventSlim();
        var created = new ManualResetEventSlim();
        var scenario = Awaited("work left behind", (core, world) =>
            core.State.Behaviours["a"] = call =>
            {
                _ = Task.Run(() =>
                {
                    released.Wait();
                    world().Time.CreateTimer(_ => { }, null, TimeSpan.FromHours(1), Timeout.InfiniteTimeSpan);
                    created.Set();
                });
                return Task.FromResult(Answer(call, "left"));
            });
        var world = scenario.Create();
        var core = new ReleasesAfter("a", released, created);

        var run = MachineReferenceDriver.Begin(world, new MachineDriverOptions(), () => core, null, 0);
        run.Start(world.Start);
        var refused = await FluentActions.Awaiting(() => run.ContinueAsync(null, CancellationToken.None)).Should().ThrowAsync<MachineDriverException>();

        refused.Which.Code.Should().Be(MachineDriverRules.AwaitedTimerOutsideALeaf);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task An_advance_that_would_fire_a_live_timer_of_someone_else_is_refused_by_name_the_same_way_on_both_sides()
    {
        var scenario = new MachineScenario("a loop on the world clock", () =>
        {
            var core = Chain(["a"], node => Configured(node, "a", ("retryCount", 1), ("retryBackoffSeconds", 2)));
            core.State.Throw("a", call => call < 2 ? new HttpRequestException("net") : null);
            var world = core.World.WithLeafMode(MachineLeafMode.Awaited);
            world.Time.CreateTimer(_ => { }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
            return world;
        });

        await RefusedEveryTimeAsync(scenario, MachineDriverRules.AwaitedAdvanceFiresATimer);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_leaf_that_creates_a_timer_at_the_moment_it_completes_is_refused_because_the_driver_reads_completion_before_the_flag()
    {
        var machine = await FluentActions.Awaiting(() => new MachineReferenceDriver(CreatesAtTheMomentItCompletes()).RunAsync()).Should().ThrowAsync<MachineDriverException>();
        var oneX = await FluentActions.Awaiting(() => MachineOneXRunner.RunAsync(CreatesAtTheMomentItCompletes())).Should().ThrowAsync<MachineDriverException>();

        machine.Which.Code.Should().Be(MachineDriverRules.AwaitedLeafWaitsOnTheClock);
        oneX.Which.Code.Should().Be(MachineDriverRules.AwaitedLeafWaitsOnTheClock);
    }

    private static MachineWorld CreatesAtTheMomentItCompletes()
    {
        var go = new TaskCompletionSource();
        var armed = new TaskCompletionSource();
        var world = Awaited("create and complete", (core, world) =>
            core.State.Behaviours["b"] = async call =>
            {
                armed.TrySetResult();
                world().Time.CreateTimer(_ => { }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan).Dispose();
                await go.Task;
                await Task.Run(() => world().Time.CreateTimer(_ => { }, null, TimeSpan.FromHours(1), Timeout.InfiniteTimeSpan));
                return Answer(call, "late");
            }).Create();
        world.Tracking.BetweenReads = read =>
        {
            if (read.Done || !armed.Task.IsCompleted)
                return;
            go.TrySetResult();
            read.Work.Wait();
        };
        return world;
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_leaf_that_completes_while_a_timer_it_started_is_still_being_created_is_not_accepted_and_is_refused_once_the_creation_ends()
    {
        var creation = new HeldCreation();
        var world = CompletesMidCreation(creation);
        var looks = new CompletedLooks(world.Tracking, creation);
        var core = new AcceptanceOf("b", creation);
        var run = MachineReferenceDriver.Begin(world, new MachineDriverOptions(), () => core, null, 0);
        run.Start(world.Start);

        try
        {
            var refused = await FluentActions.Awaiting(() => run.ContinueAsync(null, CancellationToken.None)).Should().ThrowAsync<MachineDriverException>();

            refused.Which.Code.Should().Be(MachineDriverRules.AwaitedLeafWaitsOnTheClock);
            refused.Which.Message.Should().StartWith("The leaf 'b'");
            core.Accepted.Should().BeFalse();
            looks.Count.Should().BeGreaterThanOrEqualTo(2);
            looks.Spun.Should().BeFalse();
        }
        finally
        {
            creation.Release();
        }
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_1x_walk_that_completes_while_a_timer_a_block_started_is_still_being_created_is_not_accepted_and_is_refused_once_the_creation_ends()
    {
        var creation = new HeldCreation();
        var world = CompletesMidCreation(creation);
        var looks = new CompletedLooks(world.Tracking, creation);

        try
        {
            var refused = await FluentActions.Awaiting(() => MachineOneXRunner.RunAsync(world)).Should().ThrowAsync<MachineDriverException>();

            refused.Which.Code.Should().Be(MachineDriverRules.AwaitedLeafWaitsOnTheClock);
            looks.Count.Should().BeGreaterThanOrEqualTo(2);
            looks.Spun.Should().BeFalse();
        }
        finally
        {
            creation.Release();
        }
    }

    private static MachineWorld CompletesMidCreation(HeldCreation creation)
    {
        var world = Awaited("completes mid-creation", (core, world) =>
            core.State.Behaviours["b"] = async call =>
            {
                _ = Task.Run(() =>
                {
                    creation.Arm();
                    world().Time.CreateTimer(_ => { }, null, TimeSpan.FromHours(1), Timeout.InfiniteTimeSpan);
                });
                await creation.Held;
                return Answer(call, "left mid-creation");
            }).Create();
        world.Tracking.BetweenBeginAndRecord = creation.Hook;
        return world;
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_leaf_that_waits_on_the_clock_is_refused_while_another_thread_is_still_creating_a_timer_on_both_sides()
    {
        var onTheMachine = new HeldCreation();
        var onOneX = new HeldCreation();

        try
        {
            var machine = await FluentActions.Awaiting(() => new MachineReferenceDriver(WaitsBesideAStuckCreation(onTheMachine)).RunAsync()).Should().ThrowAsync<MachineDriverException>();
            var machineStillHeld = !onTheMachine.Released;
            var oneX = await FluentActions.Awaiting(() => MachineOneXRunner.RunAsync(WaitsBesideAStuckCreation(onOneX))).Should().ThrowAsync<MachineDriverException>();
            var oneXStillHeld = !onOneX.Released;

            machine.Which.Code.Should().Be(MachineDriverRules.AwaitedLeafWaitsOnTheClock);
            oneX.Which.Code.Should().Be(MachineDriverRules.AwaitedLeafWaitsOnTheClock);
            machineStillHeld.Should().BeTrue();
            oneXStillHeld.Should().BeTrue();
        }
        finally
        {
            onTheMachine.Release();
            onOneX.Release();
        }
    }

    private static MachineWorld WaitsBesideAStuckCreation(HeldCreation creation)
    {
        var recorded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var world = Awaited("a wait beside a stuck creation", (core, world) =>
            core.State.Behaviours["b"] = async call =>
            {
                _ = Task.Run(() =>
                {
                    creation.Arm();
                    world().Time.CreateTimer(_ => { }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                });
                await creation.Held;
                var delay = Task.Delay(TimeSpan.FromHours(1), world().Time);
                recorded.TrySetResult();
                await delay;
                return Answer(call, "late");
            }).Create();
        world.Tracking.BetweenBeginAndRecord = creation.Hook;
        var reads = 0;
        world.Tracking.BetweenReads = read =>
        {
            if (!recorded.Task.IsCompleted)
                return;
            switch (++reads)
            {
                case 1:
                    _ = Task.Run(() => world.Time.CreateTimer(_ => { }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan).Dispose());
                    break;
                case 2:
                    creation.Release();
                    break;
            }
        };
        return world;
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_timer_created_after_a_leaf_settled_and_before_its_window_closed_is_refused_as_outside_a_leaf_on_both_sides()
    {
        var onTheMachine = CreatesAtTheClose();
        var onOneX = CreatesAtTheClose();

        var machine = await FluentActions.Awaiting(() => new MachineReferenceDriver(onTheMachine).RunAsync()).Should().ThrowAsync<MachineDriverException>();
        var oneX = await FluentActions.Awaiting(() => MachineOneXRunner.RunAsync(onOneX)).Should().ThrowAsync<MachineDriverException>();

        machine.Which.Code.Should().Be(MachineDriverRules.AwaitedTimerOutsideALeaf);
        oneX.Which.Code.Should().Be(MachineDriverRules.AwaitedTimerOutsideALeaf);
    }

    private static MachineWorld CreatesAtTheClose()
    {
        var world = Awaited("a timer at the close of a leaf", (_, _) => { }, ["a", "b"]).Create();
        var once = 0;
        world.Tracking.BetweenSettleAndClose = () =>
        {
            if (Interlocked.Exchange(ref once, 1) == 0)
                world.Time.CreateTimer(_ => { }, null, TimeSpan.FromHours(1), Timeout.InfiniteTimeSpan);
        };
        return world;
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_timer_created_between_two_attempts_of_the_1x_walk_is_refused_before_the_backoff_moves_the_clock()
    {
        var core = Chain(["a"]);
        core.State.Throw("a", call => call < 2 ? new InvalidOperationException("boom") : null);
        var world = core.World.WithStart(core.Begin(retry: new WorkflowRetryPolicy { MaxAttempts = 2, InitialDelayMs = 3000 })).WithLeafMode(MachineLeafMode.Awaited);
        world.Tracking.BeforeMovingTheClock = () => world.Time.CreateTimer(_ => { }, null, TimeSpan.FromHours(1), Timeout.InfiniteTimeSpan);

        var refused = await FluentActions.Awaiting(() => MachineOneXRunner.RunAsync(world)).Should().ThrowAsync<MachineDriverException>();

        refused.Which.Code.Should().Be(MachineDriverRules.AwaitedTimerOutsideALeaf);
        world.Ledger!.CallsOf("a").Should().Be(1);
        world.Clock.GetUtcNow().Should().Be(Start);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_timer_created_between_the_cut_and_a_later_resume_is_refused_before_the_harness_moves_the_clock()
    {
        var scenario = new MachineScenario("a timer before the resume", () =>
        {
            var world = Chain(["a", "b"]).World.WithLeafMode(MachineLeafMode.Awaited);
            world.Tracking.BeforeMovingTheClock = () => world.Time.CreateTimer(_ => { }, null, TimeSpan.FromHours(1), Timeout.InfiniteTimeSpan);
            return world;
        });

        var refused = await FluentActions.Awaiting(() => MachineHarness.CutAnywhereAsync(scenario)).Should().ThrowAsync<MachineDriverException>();

        refused.Which.Code.Should().Be(MachineDriverRules.AwaitedTimerOutsideALeaf);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task An_options_factory_that_waits_on_the_time_provider_it_is_given_is_refused_by_name_on_the_machine()
    {
        var core = Chain(["a"]);
        var world = new MachineWorld(
            core.World.Compiled, () => LeafWorld.BlocksWith(new RecordingBlock(core.State, true, false, ScriptBlock.Id, "Script")), core.Clock, core.Begin(),
            time => new WorkflowGraphExecutorOptions
            {
                TimeProvider = time,
                ResolveTimeZone = async (_, token) =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), time, token);
                    return TimeZoneInfo.Utc;
                },
            },
            leafMode: MachineLeafMode.Awaited);

        var refused = await FluentActions.Awaiting(() => new MachineReferenceDriver(world).RunAsync()).Should().ThrowAsync<MachineDriverException>();

        refused.Which.Code.Should().Be(MachineDriverRules.AwaitedLeafWaitsOnTheClock);
        refused.Which.Message.Should().StartWith("The leaf 'a'");
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_block_that_cancels_the_world_in_the_attempt_after_a_1x_retry_delay_is_not_refused_on_either_side()
    {
        var scenario = new MachineScenario("a cancel after a retry delay", () =>
        {
            var cancel = new CancellationTokenSource();
            var core = Chain(["a", "b"], node => Configured(node, "a", ("retryCount", 1), ("retryBackoffSeconds", 2)), cancellation: cancel.Token);
            core.State.Behaviours["a"] = call =>
            {
                if (call.Number < 2)
                    throw new HttpRequestException("net");
                cancel.Cancel();
                return Task.FromResult(Answer(call, "cancelled"));
            };
            return core.World.WithLeafMode(MachineLeafMode.Awaited);
        });

        var onTheMachine = scenario.Create();
        var run = await new MachineReferenceDriver(onTheMachine).RunAsync();
        var onOneX = scenario.Create();
        var walk = await MachineOneXRunner.RunAsync(onOneX);

        run.Outcome.Should().BeOfType<MachineOutcome.Cancelled>();
        onTheMachine.Ledger!.CallsOf("a").Should().Be(2);
        walk.Last.Failure.Should().BeAssignableTo<OperationCanceledException>();
        onOneX.Ledger!.CallsOf("a").Should().Be(2);
    }

    [Fact]
    public void A_leaf_mode_that_is_not_defined_is_refused_by_the_world()
    {
        var core = Chain(["a"]);

        var created = FluentActions.Invoking(() => new MachineWorld(
            core.World.Compiled, () => LeafWorld.BlocksWith(new RecordingBlock(core.State, true, false, ScriptBlock.Id, "Script")), core.Clock, core.Begin(),
            leafMode: (MachineLeafMode)7));
        var switched = FluentActions.Invoking(() => core.World.WithLeafMode((MachineLeafMode)7));

        created.Should().Throw<ArgumentOutOfRangeException>().Which.ParamName.Should().Be("leafMode");
        switched.Should().Throw<ArgumentOutOfRangeException>().Which.ParamName.Should().Be("leafMode");
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_timer_that_another_thread_is_still_creating_does_not_stop_the_pump_from_moving_the_clock_to_the_next_due_timer()
    {
        var creation = new HeldCreation();
        var core = Chain(["a"]);
        var world = core.World;
        core.State.Behaviours["a"] = async call =>
        {
            _ = Task.Run(() =>
            {
                creation.Arm();
                world.Time.CreateTimer(_ => { }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            });
            creation.WaitUntilHeld();
            await Task.Delay(TimeSpan.FromSeconds(1), world.Time);
            return Answer(call, "on time");
        };
        world.Tracking.BetweenBeginAndRecord = creation.Hook;

        MachineDriveResult run;
        try
        {
            run = await new MachineReferenceDriver(world).RunAsync();
        }
        finally
        {
            creation.Release();
        }

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        world.Clock.GetUtcNow().Should().Be(Start + TimeSpan.FromSeconds(1));
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_timer_the_world_clock_refuses_to_create_leaves_nothing_behind_for_the_pump()
    {
        var core = Chain(["a"]);
        var world = core.World;
        core.State.Behaviours["a"] = async call =>
        {
            var refused = Record.Exception(() => world.Time.CreateTimer(_ => { }, null, TimeSpan.FromSeconds(-5), Timeout.InfiniteTimeSpan));
            await Task.Delay(TimeSpan.FromSeconds(1), world.Time);
            return Answer(call, refused?.GetType().Name ?? "created");
        };

        var run = await new MachineReferenceDriver(world).RunAsync();

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        run.Events.OfType<NodeFinished>().Single().Outputs!["Out"].GetString().Should().Be("a:ArgumentOutOfRangeException");
        world.Clock.GetUtcNow().Should().Be(Start + TimeSpan.FromSeconds(1));
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_timer_the_world_clock_refuses_to_create_in_a_leaf_is_neither_refused_nor_in_the_way_of_a_later_wait_on_both_sides()
    {
        var scenario = Awaited("a refused timer", (core, world) =>
        {
            core.State.Behaviours["a"] = call =>
            {
                var refused = Record.Exception(() => world().Time.CreateTimer(_ => { }, null, TimeSpan.FromSeconds(-5), Timeout.InfiniteTimeSpan));
                return Task.FromResult(Answer(call, refused?.GetType().Name ?? "created"));
            };
            core.State.Throw("b", call => call < 2 ? new HttpRequestException("net") : null);
        }, ["a", "b"], node => Configured(node, "b", ("retryCount", 1), ("retryBackoffSeconds", 2)));

        var onTheMachine = scenario.Create();
        var run = await new MachineReferenceDriver(onTheMachine).RunAsync();
        var onOneX = scenario.Create();
        var walk = await MachineOneXRunner.RunAsync(onOneX);

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        run.Events.OfType<NodeFinished>().First().Outputs!["Out"].GetString().Should().Be("a:ArgumentOutOfRangeException");
        onTheMachine.Clock.GetUtcNow().Should().Be(Start + TimeSpan.FromSeconds(2));
        walk.Outputs.Should().NotBeNull();
        onOneX.Clock.GetUtcNow().Should().BeAfter(Start);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_run_attempt_backoff_that_would_fire_a_live_timer_of_someone_else_is_refused_by_name_on_both_sides()
    {
        var scenario = new MachineScenario("an attempt wait past a foreign timer", () =>
        {
            var core = Chain(["a"]);
            core.State.Throw("a", call => call < 2 ? new InvalidOperationException("boom") : null);
            var world = core.World.WithStart(core.Begin(retry: new WorkflowRetryPolicy { MaxAttempts = 2, InitialDelayMs = 3000 })).WithLeafMode(MachineLeafMode.Awaited);
            world.Time.CreateTimer(_ => { }, null, TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);
            return world;
        });

        await RefusedEveryTimeAsync(scenario, MachineDriverRules.AwaitedAdvanceFiresATimer);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_resume_later_that_would_fire_a_live_timer_of_someone_else_is_refused_by_name()
    {
        var scenario = new MachineScenario("a resume past a foreign timer", () =>
        {
            var world = Chain(["a", "b"]).World.WithLeafMode(MachineLeafMode.Awaited);
            world.Time.CreateTimer(_ => { }, null, TimeSpan.FromMilliseconds(500), Timeout.InfiniteTimeSpan);
            return world;
        });

        var refused = await FluentActions.Awaiting(() => MachineHarness.CutAnywhereAsync(scenario)).Should().ThrowAsync<MachineDriverException>();

        refused.Which.Code.Should().Be(MachineDriverRules.AwaitedAdvanceFiresATimer);
        refused.Which.Message.Should().StartWith("The resumed run");
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_delay_of_the_1x_walk_cancelled_from_another_thread_before_the_clock_reaches_it_is_refused_by_name()
    {
        using var cancel = new CancellationTokenSource();
        var core = Chain(["a"], node => Configured(node, "a", ("retryCount", 1), ("retryBackoffSeconds", 2)), cancellation: cancel.Token);
        core.State.Throw("a", call => call < 2 ? new HttpRequestException("net") : null);
        var world = core.World.WithLeafMode(MachineLeafMode.Awaited);
        world.Tracking.BetweenParkAndAdvance = cancel.Cancel;

        var refused = await FluentActions.Awaiting(() => MachineOneXRunner.RunAsync(world)).Should().ThrowAsync<MachineDriverException>();

        refused.Which.Code.Should().Be(MachineDriverRules.AwaitedWaitCancelled);
        world.Ledger!.CallsOf("a").Should().Be(1);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_timer_a_services_factory_creates_while_the_driver_reboots_between_leaves_is_refused_as_outside_a_leaf()
    {
        var core = Chain(["a", "b"]);
        MachineWorld? world = null;
        world = new MachineWorld(
            core.World.Compiled, () => LeafWorld.BlocksWith(new RecordingBlock(core.State, true, false, ScriptBlock.Id, "Script")), core.Clock, core.Begin(),
            services: () =>
            {
                world!.Time.CreateTimer(_ => { }, null, TimeSpan.FromHours(1), Timeout.InfiniteTimeSpan);
                return new ServiceCollection().BuildServiceProvider();
            },
            leafMode: MachineLeafMode.Awaited);

        var refused = await FluentActions.Awaiting(() => new MachineReferenceDriver(world, new MachineDriverOptions { RebootEveryStep = true }).RunAsync())
            .Should().ThrowAsync<MachineDriverException>();

        refused.Which.Code.Should().Be(MachineDriverRules.AwaitedTimerOutsideALeaf);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_timer_that_work_left_behind_creates_after_the_last_leaf_while_the_core_decides_the_run_is_finished_is_refused()
    {
        var released = new ManualResetEventSlim();
        var created = new ManualResetEventSlim();
        var world = Awaited("work left behind at the end", (core, world) =>
            core.State.Behaviours["a"] = call =>
            {
                _ = Task.Run(() =>
                {
                    released.Wait();
                    world().Time.CreateTimer(_ => { }, null, TimeSpan.FromHours(1), Timeout.InfiniteTimeSpan);
                    created.Set();
                });
                return Task.FromResult(Answer(call, "left"));
            }, ["a"]).Create();
        var run = MachineReferenceDriver.Begin(world, new MachineDriverOptions(), () => new ReleasesBeforeFinishing(released, created), null, 0);
        run.Start(world.Start);

        var refused = await FluentActions.Awaiting(() => run.ContinueAsync(null, CancellationToken.None)).Should().ThrowAsync<MachineDriverException>();

        refused.Which.Code.Should().Be(MachineDriverRules.AwaitedTimerOutsideALeaf);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task The_run_between_leaves_is_not_settled_while_a_timer_is_being_created_and_is_refused_once_it_is()
    {
        var creation = new HeldCreation();
        var world = Chain(["a"]).World.WithLeafMode(MachineLeafMode.Awaited);
        world.Tracking.BetweenBeginAndRecord = creation.Hook;
        using var scope = world.Tracking.OpenRun();
        _ = Task.Run(() =>
        {
            creation.Arm();
            world.Time.CreateTimer(_ => { }, null, TimeSpan.FromHours(1), Timeout.InfiniteTimeSpan);
        });
        await creation.Held;

        var refusing = MachineAwaited.RefuseTimersOutsideALeafAsync(world, scope);
        var settledWhileHeld = refusing.IsCompleted;
        creation.Release();
        var refused = await FluentActions.Awaiting(() => refusing).Should().ThrowAsync<MachineDriverException>();

        settledWhileHeld.Should().BeFalse();
        refused.Which.Code.Should().Be(MachineDriverRules.AwaitedTimerOutsideALeaf);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task An_options_factory_that_does_not_read_the_time_provider_it_is_given_is_refused_in_awaited_mode_by_name()
    {
        var core = Chain(["a"]);
        WorkflowGraphExecutorOptions? first = null;
        var world = new MachineWorld(
            core.World.Compiled, () => LeafWorld.BlocksWith(new RecordingBlock(core.State, true, false, ScriptBlock.Id, "Script")), core.Clock, core.Begin(),
            time => first ??= new WorkflowGraphExecutorOptions { TimeProvider = time }, leafMode: MachineLeafMode.Awaited);

        var onTheMachine = await FluentActions.Awaiting(() => new MachineReferenceDriver(world).RunAsync()).Should().ThrowAsync<ArgumentException>();
        var onOneX = await FluentActions.Awaiting(() => MachineOneXRunner.RunAsync(world)).Should().ThrowAsync<ArgumentException>();

        onTheMachine.Which.Message.Should().Contain("caches its first result");
        onOneX.Which.Message.Should().Contain("caches its first result");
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

        var ledgers = new List<RecordingLedger>();
        var recording = new MachineScenario(scenario.Name, () =>
        {
            var world = scenario.Create();
            ledgers.Add(world.Ledger!);
            return world;
        });

        await RefusedEveryTimeAsync(recording, MachineDriverRules.AwaitedBlockCanSuspend);

        ledgers.Should().NotBeEmpty().And.OnlyContain(ledger => ledger.CallsOf("a") == 0);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_run_attempt_backoff_longer_than_the_run_deadline_is_waited_out_because_the_deadline_belongs_to_the_attempt_that_ended()
    {
        var scenario = AttemptWaitPastTheOldDeadline();

        var world = scenario.Create();
        var run = await new MachineReferenceDriver(world).RunAsync();
        var report = await MachineHarness.DifferentialAsync(scenario);

        run.Outcome.Should().BeOfType<MachineOutcome.Failed>();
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
        awaited.Outcome.Should().BeOfType<MachineOutcome.Completed>();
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

    private sealed class ServiceBlock(EchoServer echo) : IWorkflowBlockFactory, IWorkflowBlockPlugin
    {
        public const string Id = "svc";

        public string BlockTypeId => Id;
        public string DisplayName => "Service";
        public string Description => "";
        public string Category => "test";
        public bool IsIdempotent => true;
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [new("Out", "Out", PortValueType.String, false)];

        public IWorkflowBlockPlugin Create() => this;

        public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
        {
            var time = context.Services.GetRequiredService<TimeProvider>();
            await echo.RoundTripAsync("budget").WaitAsync(TimeSpan.FromSeconds(30), time, cancellationToken);
            return new Dictionary<string, object?> { ["Out"] = "budgeted" };
        }
    }

    private sealed class HeldCreation
    {
        private readonly ManualResetEventSlim held = new();
        private readonly ManualResetEventSlim release = new();
        private readonly TaskCompletionSource heldSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int armed;

        public Task Held => heldSignal.Task;

        public void Arm() => Volatile.Write(ref armed, 1);

        public void Hook()
        {
            if (Interlocked.Exchange(ref armed, 0) == 0)
                return;
            held.Set();
            heldSignal.TrySetResult();
            release.Wait();
        }

        public void WaitUntilHeld() => held.Wait();

        public bool Released => release.IsSet;

        public void Release() => release.Set();
    }

    private sealed class CompletedLooks
    {
        private readonly TrackingTimeProvider tracking;
        private readonly HeldCreation creation;
        private Task? previous;

        public CompletedLooks(TrackingTimeProvider tracking, HeldCreation creation)
        {
            this.tracking = tracking;
            this.creation = creation;
            tracking.BetweenReads = Seen;
        }

        public int Count { get; private set; }

        public bool Spun { get; private set; }

        private void Seen(AwaitedRead read)
        {
            if (!read.Done || !creation.Held.IsCompleted)
                return;
            Spun |= ReferenceEquals(read.Changed, previous);
            previous = read.Changed;
            Count++;
            switch (Count)
            {
                case 1:
                    _ = Task.Run(() => tracking.CreateTimer(_ => { }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan).Dispose());
                    break;
                case 2:
                    creation.Release();
                    break;
            }
        }
    }

    private sealed class AcceptanceOf(string node, HeldCreation creation) : IMachineCore
    {
        public bool Accepted { get; private set; }

        public MachineStep Start(MachineLinkedStart linked, MachineBlockPolicy policy, MachineRunStart start, DateTimeOffset now) =>
            MachineCoreAdapter.Instance.Start(linked, policy, start, now);

        public MachineAction Decide(MachineProgram program, MachineBlockPolicy policy, RunImage image, DateTimeOffset now) =>
            MachineCoreAdapter.Instance.Decide(program, policy, image, now);

        public MachineStep Apply(MachineProgram program, MachineBlockPolicy policy, RunImage image, MachineInput input, DateTimeOffset now)
        {
            if (input is LeafCompleted && image.Pending is RunImageStarted started && started.Node.ToMachine().NodeId == node)
            {
                Accepted = true;
                creation.Release();
            }

            return MachineCoreAdapter.Instance.Apply(program, policy, image, input, now);
        }
    }

    private sealed class ReleasesBeforeFinishing(ManualResetEventSlim released, ManualResetEventSlim created) : IMachineCore
    {
        public MachineStep Start(MachineLinkedStart linked, MachineBlockPolicy policy, MachineRunStart start, DateTimeOffset now) =>
            MachineCoreAdapter.Instance.Start(linked, policy, start, now);

        public MachineAction Decide(MachineProgram program, MachineBlockPolicy policy, RunImage image, DateTimeOffset now)
        {
            var decided = MachineCoreAdapter.Instance.Decide(program, policy, image, now);
            if (decided is Finished)
            {
                released.Set();
                created.Wait();
            }

            return decided;
        }

        public MachineStep Apply(MachineProgram program, MachineBlockPolicy policy, RunImage image, MachineInput input, DateTimeOffset now) =>
            MachineCoreAdapter.Instance.Apply(program, policy, image, input, now);
    }

    private sealed class ReleasesAfter(string node, ManualResetEventSlim released, ManualResetEventSlim created) : IMachineCore
    {
        public MachineStep Start(MachineLinkedStart linked, MachineBlockPolicy policy, MachineRunStart start, DateTimeOffset now) =>
            MachineCoreAdapter.Instance.Start(linked, policy, start, now);

        public MachineAction Decide(MachineProgram program, MachineBlockPolicy policy, RunImage image, DateTimeOffset now) =>
            MachineCoreAdapter.Instance.Decide(program, policy, image, now);

        public MachineStep Apply(MachineProgram program, MachineBlockPolicy policy, RunImage image, MachineInput input, DateTimeOffset now)
        {
            if (input is LeafCompleted && image.Pending is RunImageStarted started && started.Node.ToMachine().NodeId == node)
            {
                released.Set();
                created.Wait();
            }

            return MachineCoreAdapter.Instance.Apply(program, policy, image, input, now);
        }
    }
}
