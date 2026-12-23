using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using ReeveWorkflow.Machine.Tests.Leaf;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;
using static ReeveWorkflow.Machine.Tests.Core.ContainerPrograms;

namespace ReeveWorkflow.Machine.Tests.Core;

internal static class ParkingScenarios
{
    private static readonly DateTimeOffset T = CoreWorld.Start;

    private static readonly Guid FiringTrigger = Guid.Parse("77777777-7777-7777-7777-777777777777");

    private const string HelperCondition = "expr:${helper.k} == \"hv\"";

    private sealed class HelperTrueFrom(FakeTimeProvider clock, TimeSpan after) : IHelperResolver
    {
        public ValueTask<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>> CheckAsync(
            IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>>(
                paths.ToDictionary(path => path, _ => new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "String")));

        public ValueTask<IReadOnlyDictionary<HelperPath, object?>> ReadAsync(IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyDictionary<HelperPath, object?>>(
                paths.ToDictionary(path => path, _ => (object?)(clock.GetUtcNow() >= T + after ? "hv" : "no")));
    }

    private sealed class ReasonWait(TimeProvider clock) : IWorkflowBlockFactory, IWorkflowBlockPlugin, IWorkflowLeafWaits, IWorkflowResumedOutputs
    {
        public string BlockTypeId => "reason-wait";
        public string DisplayName => "Reason wait";
        public string Description => "";
        public string Category => "test";
        public bool IsIdempotent => true;
        public bool CanSuspend => true;

        public IReadOnlyCollection<BlockPortDefinition> Inputs => [new("In", "In", PortValueType.String, false), WaitBlock.ConditionPort];

        public IReadOnlyCollection<BlockPortDefinition> Outputs => [new("Out", "Out", PortValueType.String, false)];

        public IWorkflowBlockPlugin Create() => this;

        public Task<WorkflowLeafAnswer> ExecuteOrWaitAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
            Task.FromResult(WorkflowLeafAnswer.Wait(new WorkflowWaitRecheck(Interval, new WorkflowWaitCheck(WaitBlock.ConditionPort.Name), Keys, null)));

        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
            throw new WorkflowSuspendException(new SuspendResult(
                WorkflowSuspensionKind.WaitTemplate, JsonSerializer.Serialize(new WorkflowWaitTemplateConfig { Input = WaitBlock.ConditionPort.Name }),
                clock.GetUtcNow() + TimeSpan.FromDays(365)));

        public IReadOnlyDictionary<string, object?> ResumedOutputs(JsonElement outcome, WorkflowBlockContext context) =>
            new Dictionary<string, object?> { ["Out"] = $"{context.NodeId}({outcome.GetProperty("_resumeReason").GetString()})" };

        public static TimeSpan Interval => TimeSpan.FromMinutes(5);

        public IReadOnlyCollection<string> Keys { get; init; } = [];
    }

    private sealed class IdentityCheck : IExpressionNamespaceStaticCheck
    {
        public string Namespace => "trigger";

        public NamespacePathCheckAnswer CheckWithKeyType(IReadOnlyList<string> segments) => segments switch
        {
            ["id"] => new(NamespacePathCheck.Yes, "String?"),
            ["firedAt"] => new(NamespacePathCheck.Yes, "DateTime?"),
            _ => NamespacePathCheckAnswer.No,
        };
    }

    private sealed class IdentityResolver(ExpressionNamespaceScope scope) : IExpressionNamespaceResolver
    {
        public string Namespace => "trigger";

        public ResolveResult Resolve(string[] segments) => segments[0] switch
        {
            "id" => ResolveResult.Resolved(scope.TriggerId?.ToString()),
            "firedAt" => ResolveResult.Resolved(scope.TriggerEnvelope?.FiredAtUtc),
            _ => ResolveResult.Failed(),
        };
    }

    private static MachineWorld WithRecheckInterval(MachineWorld source, TimeSpan interval) =>
        new MachineWorld(
            source.Compiled, () => source.NewBlocks(), source.Clock, source.Start, time => source.OptionsFor(time, "options"), () => source.NewHelpers(),
            () => source.NewServices(), source.Ledger, source.Sandbox, source.Cancellation, source.LeafMode)
        {
            RecheckInterval = interval,
        }.WithDeliveries(source.Deliveries);

    private static MachineScenario Parked(string name, Func<WaitWorld> create, IReadOnlyList<MachineDelivery> deliveries, TimeSpan? recheckInterval = null) =>
        new(name, () =>
        {
            var world = create();
            var started = world.World.World.WithStart(world.World.Begin() with { UserId = world.World.Root.OwnerId }).WithDeliveries(deliveries);
            return recheckInterval is { } interval ? WithRecheckInterval(started, interval) : started;
        });

    private static void RecordsTheTime(WaitWorld world, string node) =>
        world.State.Output(node, call => new Dictionary<string, object?> { ["Out"] = world.Clock.GetUtcNow().ToString("O"), ["Extra"] = "x" });

    private static WaitWorld TimedTrigger()
    {
        var world = WaitPrograms.Root((plan, _) => plan.Trigger("w", ["k"], TimeSpan.FromSeconds(60)));
        RecordsTheTime(world, "b");
        return world;
    }

    private static async Task WaitOnAsync(TimeProvider time, TimeSpan span)
    {
        var done = new TaskCompletionSource();
        using var timer = time.CreateTimer(_ => done.TrySetResult(), null, span, Timeout.InfiniteTimeSpan);
        await done.Task.ConfigureAwait(false);
    }

    internal static MachineScenario Waiting(
        string name, Func<WaitWorld> create, IReadOnlyList<MachineDelivery> deliveries, Func<MachineRunStart, MachineRunStart>? change = null) =>
        new(name, () =>
        {
            var world = create();
            var begun = world.World.Begin() with { UserId = world.World.Root.OwnerId };
            return world.World.World.WithStart(change?.Invoke(begun) ?? begun).WithDeliveries(deliveries);
        });

    internal static WaitWorld TriggerWait(TimeSpan? timeout = null) => WaitPrograms.Root((plan, _) => plan.Trigger("w", ["k"], timeout));

    internal static MachineScenario Calling(IReadOnlyList<MachineDelivery> deliveries) => new("a wait inside a callee", () =>
    {
        var world = MachineWaitCallTests.CallWorld(null);
        return world.World.WithStart(world.Begin() with { UserId = world.Root.OwnerId }).WithDeliveries(deliveries);
    });

    internal static MachineScenario RetriedAtOnce() => new("a failure retried at once", () =>
    {
        var core = CoreWorld.Chain(["a", "b"]);
        core.State.Throw("b", _ => new InvalidOperationException("every attempt"));
        return core.World.WithStart(core.Begin(retry: new WorkflowRetryPolicy { MaxAttempts = 2, InitialDelayMs = 0 }) with { UserId = core.Root.OwnerId });
    });

    internal static MachineScenario LoopCallingACalleeThatWaits() => new("a loop calling a callee that waits", () =>
    {
        var clock = new FakeTimeProvider(T);
        var state = new RecordingLedger();
        var plan = new WaitPlan().Trigger("w", ["k"]);
        var blocks = LeafWorld.BlocksWith(new RecordingBlock(state, true, false, ScriptBlock.Id, "Script"), new WaitBlock(state, plan, clock));
        var callee = MachineCompiledWorkflow.Compile(
            Graph(
                [StartNode(), Node("w", WaitBlock.DefaultTypeId), Node("out", WorkflowGraphHelpers.WorkflowOutputBlockTypeId)],
                [Edge("e0", "start", "w", ("Name", "In")), Edge("o", "w", "out", ("Out", "Result"))]),
            new CatalogueBlockShapeSource(blocks), CallPrograms.Sig, null, null, CallPrograms.A, CallPrograms.VersionOf(CallPrograms.A));
        var loop = Box("f", "ForLoop", Config(("To", 2)), Body(Canvas([CallPrograms.Call("k", CallPrograms.A)], Edge("e0", "bin", "k"))), null, null);
        var world = CoreWorld.Custom(
            Graph([StartNode(), loop, Output()], [Edge("e0", "start", "f"), Edge("o1", "f", "out", ("Iterations", "Count"))]),
            Out(("Count", PortValueType.Int)), state, [new WaitBlock(state, plan, clock)], clock: clock, callees: [callee]);
        return world.World.WithStart(world.Begin() with { UserId = world.Root.OwnerId })
            .WithDeliveries([new MachineDelivery(T.AddHours(1), "k"), new MachineDelivery(T.AddHours(2), "k")]);
    });

    internal static CoreWorld ReadingTheFire()
    {
        IReadOnlyList<ReeveWorkflow.Core.Expressions.WorkflowExpressionNamespace> namespaces =
            [new("trigger", 1, new IdentityCheck(), (scope, _) => Task.FromResult<IExpressionNamespaceResolver>(new IdentityResolver(scope)))];
        return CoreWorld.Custom(
            Graph(
                [StartNode(), Node("i", "Expression", new Dictionary<string, object?> { ["Expression"] = "expr:${trigger.id}" }),
                 Node("f", "Expression", new Dictionary<string, object?> { ["Expression"] = "expr:${trigger.firedAt}" }),
                 Node("out", WorkflowGraphHelpers.WorkflowOutputBlockTypeId)],
                [Edge("e0", "start", "i"), Edge("e1", "i", "f"), Edge("o1", "i", "out", ("Result", "Id")), Edge("o2", "f", "out", ("Result", "At"))]),
            Signature(inputs: [("Name", PortValueType.String, false)], outputs: [("Id", PortValueType.OfDeclaration("String?"), false), ("At", PortValueType.OfDeclaration("DateTime?"), false)]),
            compilation: new CompilationOptions { NamespaceRegistrations = namespaces }, namespaces: namespaces);
    }

    internal static MachineScenario ReshapedEnvelope(string shape)
    {
        return new MachineScenario(shape, () =>
        {
            var core = ReadingTheFire();
            var begun = core.Begin() with { UserId = core.Root.OwnerId };
            var start = shape == "an empty envelope"
                ? begun with { Envelope = new ReeveWorkflow.Core.Execution.TriggerEnvelope(T, new Dictionary<string, object?>()) }
                : begun with { TriggerId = FiringTrigger };
            return core.World.WithStart(start).WithDeliveries([new MachineDelivery(T.AddMinutes(1), "k")]);
        });
    }

    internal static MachineScenario DroppedDeliveries()
    {
        return Waiting(
            "dropped deliveries", () => TriggerWait(TimeSpan.FromSeconds(60)), [new MachineDelivery(T, "k"), new MachineDelivery(T.AddHours(2), "k")]);
    }

    internal static MachineScenario OutputUnderTheCap()
    {
        return Waiting("an output under the cap", () =>
        {
            var world = TriggerWait();
            world.State.Behaviours["b"] = _ => Task.FromResult<IReadOnlyDictionary<string, object?>>(
                new Dictionary<string, object?> { ["Out"] = new string('x', 7000), ["Extra"] = "x" });
            return world;
        }, [new MachineDelivery(T.AddMinutes(1), "k")]);
    }

    internal static MachineScenario WaitsBeforeItParks() => Waiting("a block that waits before it parks", () =>
    {
        var world = TriggerWait();
        world.State.Behaviours["a"] = async call =>
        {
            await WaitOnAsync(world.World.World.Time, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            return RecordingBlock.Default(call);
        };
        return world;
    }, [new MachineDelivery(T.AddMinutes(1), "k")]);

    internal static MachineScenario TimeoutAnsweredLate()
    {
        return Parked("a timeout answered late", TimedTrigger, []);
    }

    private static CoreWorld NestedWaits()
    {
        var clock = new FakeTimeProvider(T);
        var state = new RecordingLedger();
        var plan = new WaitPlan().Trigger("w1", ["k1"]).Recheck("w2", TimeSpan.FromSeconds(10));
        var blocks = LeafWorld.BlocksWith(new RecordingBlock(state, true, false, ScriptBlock.Id, "Script"), new WaitBlock(state, plan, clock));
        var second = Node("w2", WaitBlock.DefaultTypeId);
        CoreWorld.Configure(second, (WaitBlock.ConditionPort.Name, "expr:1 == 1"));
        var callee = MachineCompiledWorkflow.Compile(
            Graph(
                [StartNode(), Node("w1", WaitBlock.DefaultTypeId), second, Node("out", WorkflowGraphHelpers.WorkflowOutputBlockTypeId)],
                [Edge("e0", "start", "w1", ("Name", "In")), Edge("e1", "w1", "w2", ("Out", "In")), Edge("o", "w2", "out", ("Out", "Result"))]),
            new CatalogueBlockShapeSource(blocks), CallPrograms.Sig, null, null, CallPrograms.A, CallPrograms.VersionOf(CallPrograms.A));
        return CoreWorld.Custom(
            CallPrograms.Root(CallPrograms.Call("call", CallPrograms.A)), CallPrograms.Sig, state, [new WaitBlock(state, plan, clock)], clock: clock, callees: [callee]);
    }

    internal static MachineScenario TwoWaitsInACallee()
    {
        return new MachineScenario("two waits in a callee", () =>
        {
            var world = NestedWaits();
            return world.World.WithStart(world.Begin() with { UserId = world.Root.OwnerId }).WithDeliveries([new MachineDelivery(T.AddMinutes(1), "k1")]);
        });
    }

    private static WaitWorld HelperRecheck(TimeSpan helperTrueAfter, TimeSpan timeout, IReadOnlyCollection<string>? keys, TimeSpan interval)
    {
        var clock = new FakeTimeProvider(T);
        var world = WaitWorlds.Chain(
            ["a", "w", "b"], id => id == "w", (plan, _) => plan.Recheck("w", interval, keys, timeout),
            node =>
            {
                if (node.Id == "w")
                    CoreWorld.Configure(node, ("Condition", HelperCondition));
            },
            clock: clock, helpers: new HelperTrueFrom(clock, helperTrueAfter));
        RecordsTheTime(world, "b");
        return world;
    }

    internal static MachineScenario HelperTrueBetweenChecks()
    {
        return Parked(
            "a helper that turns true at 25 s", () => HelperRecheck(TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(60), null, TimeSpan.FromSeconds(10)), [], TimeSpan.FromSeconds(10));
    }

    internal static MachineScenario KeyedRecheck()
    {
        var keys = ExpressionDependencyWalker.Instance.DependenciesFromSource(HelperCondition).ToList();
        keys.Should().ContainSingle();
        return Parked(
            "a keyed recheck", () => HelperRecheck(TimeSpan.FromSeconds(30), TimeSpan.FromHours(1), keys, TimeSpan.FromMinutes(5)),
            [new MachineDelivery(T.AddMinutes(1), keys[0])], TimeSpan.FromMinutes(5));
    }

    internal static MachineScenario KeyedRecheckThatShowsItsReason()
    {
        var keys = ExpressionDependencyWalker.Instance.DependenciesFromSource(HelperCondition).ToList();
        return new MachineScenario("a keyed recheck that shows its reason", () =>
        {
            var clock = new FakeTimeProvider(T);
            var helpers = new HelperTrueFrom(clock, TimeSpan.FromSeconds(30));
            var state = new RecordingLedger();
            var wait = Node("w", "reason-wait");
            CoreWorld.Configure(wait, ("Condition", HelperCondition));
            var graph = Graph(
                [StartNode(), Node("a", ScriptBlock.Id), wait, Node("b", ScriptBlock.Id), Output()],
                [Edge("e0", "start", "a", ("Name", "In")), Edge("e1", "a", "w", ("Out", "In")), Edge("e2", "w", "b", ("Out", "In")), Edge("o", "b", "out", ("Out", "Result"))]);
            var core = CoreWorld.Custom(
                graph, Support.MachineFixtures.ChainSignature, state, [new ReasonWait(clock) { Keys = keys }], clock: clock, helpers: helpers);
            return WithRecheckInterval(
                core.World.WithStart(core.Begin() with { UserId = core.Root.OwnerId }).WithDeliveries([new MachineDelivery(T.AddMinutes(1), keys[0])]), ReasonWait.Interval);
        });
    }

    internal static MachineScenario SleepThenWait()
    {
        return Parked("a durable sleep then a wait", () =>
        {
            var clock = new FakeTimeProvider(T);
            var state = new RecordingLedger();
            var plan = new WaitPlan().Trigger("w", ["k"]);
            var graph = Graph(
                [
                    StartNode(), Node("a", ScriptBlock.Id), Node("s", "WaitForDuration", new Dictionary<string, object?> { ["DurationMs"] = 5000 }),
                    Node("w", WaitBlock.DefaultTypeId), Node("b", ScriptBlock.Id), Output(),
                ],
                [
                    Edge("e0", "start", "a", ("Name", "In")), Edge("e1", "a", "s"), Edge("e2", "s", "w"), Edge("e3", "w", "b", ("Out", "In")),
                    Edge("o", "b", "out", ("Out", "Result")),
                ]);
            var core = CoreWorld.Custom(
                graph, Support.MachineFixtures.ChainSignature, state, [new WaitBlock(state, plan, clock)], durableSleeps: ["WaitForDuration"], clock: clock);
            return new WaitWorld(core, plan, clock);
        }, [new MachineDelivery(T.AddMinutes(1), "k")]);
    }
}
