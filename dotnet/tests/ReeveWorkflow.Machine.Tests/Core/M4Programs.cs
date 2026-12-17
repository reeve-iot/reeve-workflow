using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using static ReeveWorkflow.Machine.Tests.Core.CoreWorld;

namespace ReeveWorkflow.Machine.Tests.Core;

internal static class M4Programs
{
    private static readonly Dictionary<string, MachineCoreDrivenTests.Scenario> Table = Build();

    public static IEnumerable<string> Names => Table.Keys;

    public const string JitteredBackoffAgainstTheDeadline = "the deadline during a retry backoff";

    public static IEnumerable<string> Comparable => Table.Keys.Where(name => name != JitteredBackoffAgainstTheDeadline);

    public static IReadOnlyList<MachineIntendedDifference> IntendedDifferences(string name) => name switch
    {
        "a block that cancels itself" =>
        [
            new MachineIntendedDifference(
                "block-cancellation-follows-the-error-policy", MachineDifferenceFacet.Outcome,
                "A block that throws a cancellation nobody asked for, after its retries, is a failure under the node's error policy in the machine; the 1.x walk lets it escape the policy and ends the run."),
            new MachineIntendedDifference(
                "block-cancellation-follows-the-error-policy", MachineDifferenceFacet.Steps,
                "The steps of the failed node and of the nodes after it exist only in the machine, which continues under the policy.", "b", "c"),
            new MachineIntendedDifference(
                "block-cancellation-follows-the-error-policy", MachineDifferenceFacet.Log,
                "The machine logs the policy it applied to the failed node, as it does for any failure that follows the policy.", "b"),
        ],
        "a suspend failure is not attempted again" =>
        [
            new MachineIntendedDifference(
                "a-block-that-suspends-is-refused-until-waits-are-held", MachineDifferenceFacet.Outcome,
                "The machine refuses a block that asks to suspend the run with a named failure until leaf waits exist; 1.x suspends the run."),
            new MachineIntendedDifference(
                "a-block-that-suspends-is-refused-until-waits-are-held", MachineDifferenceFacet.Steps,
                "1.x records the suspended step of the node, which the machine does not hold.", "b"),
            new MachineIntendedDifference(
                "a-block-that-suspends-is-refused-until-waits-are-held", MachineDifferenceFacet.Log,
                "1.x logs that the block requested suspension.", "b"),
        ],
        _ => [],
    };

    public static MachineScenario Of(string name)
    {
        var scenario = Table[name];
        return new MachineScenario(name, () =>
        {
            var world = scenario.World();
            return world.World.WithStart(scenario.Begin(world));
        });
    }

    private static Action<WorkflowNodeDefinition> Node(string id, NodeErrorPolicy policy, params (string Key, object Value)[] config) => node =>
    {
        if (node.Id != id)
            return;
        node.ErrorPolicy = new NodeErrorConfig(policy);
        Configure(node, config);
    };

    private static MachineCoreDrivenTests.Scenario Plain(Func<CoreWorld> world, Func<CoreWorld, MachineRunStart>? begin = null) =>
        new(world, begin ?? (built => built.Begin()));

    private static Dictionary<string, MachineCoreDrivenTests.Scenario> Build()
    {
        var table = new Dictionary<string, MachineCoreDrivenTests.Scenario>();
        foreach (var (name, scenario) in MachineCoreDrivenTests.Scenarios)
            table["driven: " + name] = scenario;

        foreach (var policy in Enum.GetValues<NodeErrorPolicy>())
        {
            foreach (var failure in Enum.GetValues<MachineCoreErrorPolicyTests.Failure>())
            {
                var (captured, kind) = (policy, failure);
                table[$"error policy {captured} against {kind}"] = Plain(() => MachineCoreErrorPolicyTests.WorldOf(captured, kind));
            }
        }

        table["retry until it succeeds"] = Plain(() =>
        {
            var world = Chain(["a", "b", "c"], Node("b", NodeErrorPolicy.FailWorkflow, ("retryCount", 3), ("retryBackoffSeconds", 0)));
            world.State.Throw("b", call => call < 3 ? new HttpRequestException("net") : null);
            return world;
        });
        table["retries exhausted fall to EmitError"] = Plain(() =>
        {
            var world = Chain(["a", "b", "c"], Node("b", NodeErrorPolicy.EmitError, ("retryCount", 2), ("retryBackoffSeconds", 0)));
            world.State.Throw("b", _ => new HttpRequestException("net"));
            return world;
        });
        table["a failure 1.x does not retry"] = Plain(() =>
        {
            var world = Chain(["a", "b", "c"], Node("b", NodeErrorPolicy.FailWorkflow, ("retryCount", 3), ("retryBackoffSeconds", 0)));
            world.State.Throw("b", _ => new InvalidOperationException("boom"));
            return world;
        });
        foreach (var (idempotent, enabled) in new (bool, bool?)[] { (true, null), (false, null), (false, true), (true, false) })
        {
            var (captured, switched) = (idempotent, enabled);
            table[$"retry with idempotent {captured} and retryEnabled {switched?.ToString() ?? "unset"}"] = Plain(() =>
            {
                (string, object)[] config = switched is { } on
                    ? [("retryCount", 2), ("retryBackoffSeconds", 0), ("retryEnabled", on)]
                    : [("retryCount", 2), ("retryBackoffSeconds", 0)];
                var world = Chain(["a", "b", "c"], Node("b", NodeErrorPolicy.Skip, config), idempotent: captured);
                world.State.Throw("b", _ => new HttpRequestException("net"));
                return world;
            });
        }

        table["a retry count on a block that does not retry"] = Plain(() =>
        {
            var world = Chain(["a", "b", "c"], Node("b", NodeErrorPolicy.Skip, ("retryCount", 2)), idempotent: false);
            world.State.Throw("b", _ => new HttpRequestException("net"));
            return world;
        });
        table["a node timeout"] = Plain(() =>
        {
            var world = Chain(["a", "b", "c"], Node("b", NodeErrorPolicy.FailWorkflow, ("timeoutSeconds", 5), ("retryEnabled", false)));
            world.State.Hang("b");
            return world;
        });
        table["a timeout burns a retry"] = Plain(() =>
        {
            var world = Chain(["a", "b", "c"], Node("b", NodeErrorPolicy.Skip, ("timeoutSeconds", 5), ("retryCount", 2), ("retryBackoffSeconds", 0)));
            world.State.Hang("b");
            return world;
        });
        table["a block that cancels itself"] = Plain(() =>
        {
            var world = Chain(["a", "b", "c"], Node("b", NodeErrorPolicy.ContinueWithDefault, ("retryCount", 1), ("retryBackoffSeconds", 0)));
            world.State.Throw("b", _ => new TaskCanceledException("the block's own client timed out"));
            return world;
        });
        table["an exhausted timeout that is skipped"] = Plain(() =>
        {
            var world = Chain(["a", "b"], node =>
            {
                if (node.Id != "b")
                    return;
                Configure(node, ("timeoutSeconds", 5), ("retryEnabled", false));
                node.ErrorPolicy = new NodeErrorConfig(NodeErrorPolicy.Skip);
            });
            world.State.Hang("b");
            return world;
        });
        table["a skipped node"] = Plain(() =>
        {
            var world = Chain(["a", "b", "c"], node =>
            {
                if (node.Id == "a")
                    node.ErrorPolicy = new NodeErrorConfig(NodeErrorPolicy.Skip);
            });
            world.State.Throw("a", _ => new InvalidOperationException("boom"));
            return world;
        });
        table["a failed default"] = Plain(() =>
        {
            var world = Chain(["a", "b"], node =>
            {
                if (node.Id == "b")
                    node.ErrorPolicy = new NodeErrorConfig(NodeErrorPolicy.ContinueWithDefault, """{"Out":"x"}""");
            });
            world.State.Throw("b", _ => new InvalidOperationException("boom"));
            return world;
        });
        table["the deadline in the middle of a leaf"] = Plain(() =>
        {
            var world = Chain(["a", "b"]);
            world.State.Hang("a");
            return world;
        }, world => world.Begin(timeoutSeconds: 10));
        table["a node timeout shorter than the deadline"] = Plain(() =>
        {
            var world = Chain(["a"], node => Configure(node, ("timeoutSeconds", 5)));
            world.State.Hang("a");
            return world;
        }, world => world.Begin(timeoutSeconds: 100));
        table[JitteredBackoffAgainstTheDeadline] = Plain(() =>
        {
            var world = Chain(["a"], node => Configure(node, ("retryCount", 1), ("retryBackoffSeconds", 20)));
            world.State.Throw("a", _ => new HttpRequestException("net"));
            return world;
        }, world => world.Begin(timeoutSeconds: 10));
        table["a timed out run that has a retry policy"] = Plain(() =>
        {
            var world = Chain(["a"]);
            world.State.Hang("a");
            return world;
        }, world => world.Begin(timeoutSeconds: 10, retry: new WorkflowRetryPolicy { MaxAttempts = 3, InitialDelayMs = 10 }));
        table["a run attempted three times with a shared backoff"] = Plain(() =>
        {
            var world = Chain(["a", "b"]);
            world.State.Throw("b", _ => new InvalidOperationException("boom"));
            return world;
        }, world => world.Begin(timeoutSeconds: 60, retry: new WorkflowRetryPolicy { MaxAttempts = 3, InitialDelayMs = 1000, BackoffStrategy = "exponential" }));
        foreach (var kind in new[] { "definition", "suspend" })
        {
            var captured = kind;
            table[$"a {captured} failure is not attempted again"] = Plain(() =>
            {
                var world = Chain(["a", "b"]);
                world.State.Throw("b", _ => captured == "definition"
                    ? new InvalidWorkflowDefinitionException("the block cannot run this")
                    : new WorkflowSuspendException(
                        new SuspendResult(WorkflowSuspensionKind.Sleep, "{}", Start)));
                return world;
            }, world => world.Begin(retry: new WorkflowRetryPolicy { MaxAttempts = 3, InitialDelayMs = 0 }));
        }

        table["a helper value read before the leaf"] = Plain(() =>
        {
            var clock = new FakeTimeProvider(Start);
            return Chain(["a"], node => Configure(node, ("Other", "expr:${helper.k}")), helpers: new MachineCoreReviewTests.Helpers(clock, TimeSpan.Zero), clock: clock);
        });
        return table;
    }
}
