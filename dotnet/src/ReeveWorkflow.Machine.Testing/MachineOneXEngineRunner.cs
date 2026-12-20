using System.Text.Json;
using System.Text.RegularExpressions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine.Testing;

internal sealed partial record MachineOneXEngineRun(
    MachineOneXEngine Engine, IReadOnlyDictionary<string, object?>? Outputs, Exception? Failure, IReadOnlyList<WorkflowExecutionLog> RootLogs,
    IReadOnlyList<WorkflowExecutionLog> CallLogs, bool EndedInAResumedSegment)
{
    private const string WokenMask = "<woken>";
    private const string ParkOutputs = """{"outcome":"suspended"}""";

    [GeneratedRegex(@"^[^|]+\|Debug\|(Executing block '.*'|Block '.*' completed with \d+ outputs\.)$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ChildDebugRegex();

    private static readonly Regex ChildDebug = ChildDebugRegex();

    public int Parks => Engine.Suspensions.Resolved.Count;

    public IReadOnlyList<string> RootNodesWithRows => NodesWithRows(RootLogs);

    public IReadOnlyList<string> CallNodesWithRows(int call) => NodesWithRows([CallLogs[call]]);

    public (IReadOnlyList<MachineHistory.HistoryLine> Steps, IReadOnlyList<MachineHistory.HistoryLine> Log) Root() => Scope(RootLogs, null);

    public (IReadOnlyList<MachineHistory.HistoryLine> Steps, IReadOnlyList<MachineHistory.HistoryLine> Log) Call(int call) => Scope([CallLogs[call]], call);

    public static IReadOnlyList<MachineHistory.HistoryLine> Masked(IReadOnlyList<MachineHistory.HistoryLine> steps, IReadOnlyCollection<string> nodes) =>
        [.. steps.Select(line =>
        {
            var fields = line.Text.Split('|');
            return fields.Length > 4 && nodes.Contains(fields[0]) && fields[2] == nameof(WorkflowExecutionStepStatus.Succeeded) && fields[4] == "-"
                ? line with { Text = line.Text[..line.Text.LastIndexOf('|')] + "|" + WokenMask }
                : line;
        })];

    private IReadOnlyList<string> NodesWithRows(IReadOnlyList<WorkflowExecutionLog> logs)
    {
        var ids = logs.Select(log => log.Id).ToHashSet();
        return [.. Engine.Suspensions.Snapshot().Where(row => ids.Contains(row.ExecutionLogId)).Select(row => row.BlockId).Distinct()];
    }

    private (IReadOnlyList<MachineHistory.HistoryLine> Steps, IReadOnlyList<MachineHistory.HistoryLine> Log) Scope(IReadOnlyList<WorkflowExecutionLog> logs, int? call)
    {
        var rows = Engine.Suspensions.Snapshot();
        var steps = new List<MachineHistory.HistoryLine>();
        var lines = new List<MachineHistory.HistoryLine>();
        foreach (var log in logs)
        {
            var own = rows.Where(row => row.ExecutionLogId == log.Id).ToList();
            var saves = Engine.Journal.DetailsOf(log.Id);
            var recorded = saves.SelectMany(save => save.Steps).ToList();
            var kept = recorded.Where((step, index) => !IsDropped(own, recorded, step, index)).ToList();
            var attempt = new MachineOneXAttempt(1, kept, [.. saves.SelectMany(save => save.Log)], null, null);
            var calls = own.Where(row => row.Kind == WorkflowSuspensionKind.SubWorkflow).Select(row => row.BlockId).ToHashSet(StringComparer.Ordinal);
            steps.AddRange(Masked(MachineHistory.StepLines(attempt).Select(line => line with { Call = call }).ToList(), [.. own.Select(row => row.BlockId).Distinct()]));
            lines.AddRange(MachineHistory.LogLines(attempt).Where(line => !(call is not null && ChildDebug.IsMatch(line.Text))
                && !(calls.Contains(line.Node) && line.Text.EndsWith("requested suspension.", StringComparison.Ordinal))).Select(line => line with { Call = call }));
        }

        return (steps, lines);
    }

    private static bool IsDropped(
        IReadOnlyList<MachineOneXSuspensions.Row> rows, IReadOnlyList<WorkflowExecutionStep> steps, WorkflowExecutionStep step, int index)
    {
        if (rows.FirstOrDefault(row => row.BlockId == step.NodeId) is not { } row)
            return false;
        var later = steps.Skip(index + 1).FirstOrDefault(candidate => candidate.NodeId == step.NodeId);
        if (later is null)
            return false;
        return row.Kind == WorkflowSuspensionKind.SubWorkflow
            ? step.Status == WorkflowExecutionStepStatus.Succeeded && ParkedOutputs(step)
            : step.Status == WorkflowExecutionStepStatus.Succeeded && ParkedOutputs(step) && later.ErrorJson is not null;
    }

    private static bool ParkedOutputs(WorkflowExecutionStep step) =>
        step.OutputsJson is { } json && System.Text.Json.Nodes.JsonNode.Parse(json)?.ToJsonString() == ParkOutputs;
}

internal static class MachineOneXEngineRunner
{
    public static bool Applies(MachineWorld world)
    {
        if (world.Deliveries.Count > 0)
            return true;
        var blocks = world.NewBlocks();
        foreach (var leaf in world.Compiled.Lower().Instructions.OfType<MachineLeaf>())
        {
            if (leaf.IsCall)
                return true;
            if (blocks.Find(leaf.BlockTypeId) is { } factory && (factory.CanSuspend || factory.Create() is IWorkflowLeafWaits))
                return true;
        }

        return false;
    }

    public static void Refuse(MachineWorld world, string scenario)
    {
        var start = world.Start;
        if (world.Cancellation.CanBeCanceled)
            throw Refused(scenario, "the world has a cancellation token that can be cancelled, which a resumed 1.x segment never sees", "give the world no cancellation token, or compare the cancel with a direct test");
        if (start.UserId != world.Compiled.OwnerId)
            throw Refused(scenario, "the run starts as a user other than the workflow's owner, and 1.x always runs as the owner", "start the run as the compiled workflow's OwnerId");
        if (start.Envelope is { Payload.Count: 0 } && start.TriggerId is null)
            throw Refused(scenario, "the start has an envelope with an empty payload and no trigger id, which 1.x turns into no envelope", "give the envelope a payload or a trigger id, or leave it out");
        if (start.TriggerId is not null && start.Envelope is null)
            throw Refused(scenario, "the start has a trigger id and no envelope, and 1.x builds an envelope with an empty payload for every trigger id", "give the envelope the start means, with its payload");
        if (world.Options.ParkSleepWhenAtLeast is not null)
            throw Refused(scenario, "the executor options park a sleep, and a parked 1.x sleep reads the wall clock", "leave ParkSleepWhenAtLeast unset");
        if (WorkflowRowSettings.TimeoutFault(start.ExecutionTimeoutSeconds) is { } timeout)
            throw Refused(scenario, $"the stored workflow would refuse the run timeout: {timeout.Message}", "set the start's ExecutionTimeoutSeconds to a positive number of seconds or leave it null");
        if (world.Compiled.Calls(world.Compiled.WorkflowId) && (start.ExecutionTimeoutSeconds is not null || start.RunRetryPolicy is not null))
            throw Refused(scenario, "the program calls its own root, directly or through a callee, and the start sets a run timeout or a run retry, which 1.x applies to the called root too and the machine does not", "leave the start's ExecutionTimeoutSeconds and RunRetryPolicy unset, or compare the self-call with a direct test");
        if (start.RunRetryPolicy is { } retry)
        {
            if (WorkflowRowSettings.RetryPolicyFault(MachineOneXEngine.RetryJsonOf(retry)) is { } fault)
                throw Refused(scenario, $"the stored workflow would refuse the run retry: {fault.Message}", "change the start's RunRetryPolicy: a MaxAttempts of 1 or more and the strategy fixed or exponential");
            var allowed = WorkflowRunAttempt.AttemptsAllowed(retry);
            for (var number = 1; number <= allowed; number++)
            {
                if (WorkflowRunAttempt.BackoffDelayMs(retry, number) > 0)
                    throw Refused(scenario, "the run retry waits between attempts, and the 1.x backoff is a real delay during which the world clock stands still", "set the policy's InitialDelayMs to 0, or compare the backoff with a direct test");
            }
        }
    }

    public static async Task<MachineOneXEngineRun> RunAsync(
        MachineWorld world, Func<IWorkflowBlocks, IWorkflowBlocks>? wrapBlocks = null, Action<MachineOneXEngine>? beforeTheFirstWake = null)
    {
        var start = world.Start;
        var awaited = world.LeafMode == MachineLeafMode.Awaited;
        var blocks = world.NewBlocks();
        var engine = MachineOneXEngine.Create(
            world.Compiled, wrapBlocks is null ? blocks : wrapBlocks(blocks), world.Tracking, helpers: world.NewHelpers(), compilation: world.Compiled.Compilation,
            runTimeoutSeconds: start.ExecutionTimeoutSeconds, runRetryJson: MachineOneXEngine.RetryJsonOf(start.RunRetryPolicy),
            wiring: new MachineOneXWiring
            {
                Services = world.NewServices, Sandbox = world.Sandbox, Options = provider => world.OptionsFor(world.Options.DurableSleepBlockTypeIds.Count == 0 ? provider : new DriftingClock(provider), "1.x engine"),
                Ledger = awaited ? null : world.Ledger, Awaited = awaited,
            });
        var fire = start.Envelope is { } envelope
            ? new WorkflowFire { TriggerId = start.TriggerId, FiredAtUtc = envelope.FiredAtUtc, Payload = envelope.Payload }
            : null;
        var first = ExecuteAsync(engine, start.Parameters, fire);
        await engine.PumpAsync(first).ConfigureAwait(false);
        var (outputs, failure) = await first.ConfigureAwait(false);

        var changed = false;
        var consumed = new HashSet<MachineDelivery>();
        while (true)
        {
            var now = engine.Clock.GetUtcNow();
            if (!changed)
            {
                beforeTheFirstWake?.Invoke(engine);
                changed = true;
            }

            foreach (var delivery in world.Deliveries.Where(delivery => delivery.At <= now && !consumed.Contains(delivery)).OrderBy(delivery => delivery.At))
            {
                consumed.Add(delivery);
                if (WakeFor(engine, delivery, now) is { } wake)
                {
                    var waking = engine.WakeAsync(wake, CancellationToken.None);
                    await engine.PumpAsync(waking).ConfigureAwait(false);
                    await waking.ConfigureAwait(false);
                }
            }

            int moved;
            do
            {
                var pass = engine.PassAsync();
                await engine.PumpAsync(pass).ConfigureAwait(false);
                moved = await pass.ConfigureAwait(false);
            }
            while (moved > 0);

            var parked = engine.Suspensions.Snapshot().Where(row => row.Status == WorkflowSuspensionStatus.Suspended).ToList();
            if (parked.Count == 0)
                break;
            if (parked.FirstOrDefault(row => row.TimeoutAtUtc <= now) is { } due)
                throw Stuck($"A row of node '{due.BlockId}' is due at {now:O} and is still parked after the waker's passes.");
            var next = NextInstant(world, parked, consumed, now);
            if (next is null)
                throw Stuck($"The run is parked at {now:O} with nothing left to wake it: no delivery, no timeout and no recheck is ahead.");
            engine.MoveTo(next.Value);
        }

        var admitted = engine.Journal.Admitted();
        var root = new List<WorkflowExecutionLog>();
        var calls = new List<WorkflowExecutionLog>();
        foreach (var log in admitted)
        {
            var ofTheRoot = log.WorkflowId == world.Compiled.WorkflowId;
            if (root.Count == 0 || (ofTheRoot && log.AttemptNumber == root.Count + 1))
                root.Add(log);
            else if (ofTheRoot && log.AttemptNumber != 1)
            {
                throw new ArgumentException(
                    $"A run of the root workflow {world.Compiled.WorkflowId} was admitted as attempt {log.AttemptNumber} when attempt {root.Count + 1} was next, so it cannot be told from an attempt of the root. Remove the retry of the called root workflow from the scenario.", nameof(world));
            }
            else
                calls.Add(log);
        }

        var rows = engine.Suspensions.Snapshot();
        var resumed = root.Count > 0 && rows.Any(row => row.ExecutionLogId == root[^1].Id);
        return new MachineOneXEngineRun(engine, outputs, failure, root, calls, resumed);
    }

    private static async Task<(IReadOnlyDictionary<string, object?>? Outputs, Exception? Failure)> ExecuteAsync(
        MachineOneXEngine engine, IReadOnlyDictionary<string, object?> parameters, WorkflowFire? fire)
    {
        try
        {
            return (await engine.Engine.ExecuteAsync(engine.WorkflowId, fire, parameters).ConfigureAwait(false), null);
        }
        catch (Exception ex)
        {
            return (null, ex);
        }
    }

    private static DateTimeOffset? NextInstant(
        MachineWorld world, IReadOnlyList<MachineOneXSuspensions.Row> parked, HashSet<MachineDelivery> consumed, DateTimeOffset now)
    {
        var candidates = new List<DateTimeOffset>();
        candidates.AddRange(world.Deliveries.Where(delivery => !consumed.Contains(delivery) && delivery.At > now).Select(delivery => delivery.At));
        foreach (var row in parked.Where(row => row.Kind != WorkflowSuspensionKind.SubWorkflow))
        {
            if (row.TimeoutAtUtc > now)
                candidates.Add(row.TimeoutAtUtc);
            if (row.Kind == WorkflowSuspensionKind.WaitTemplate && world.RecheckInterval > TimeSpan.Zero)
            {
                var elapsed = now - row.SuspendedAtUtc;
                var rounds = (long)Math.Floor(elapsed / world.RecheckInterval) + 1;
                candidates.Add(row.SuspendedAtUtc + world.RecheckInterval * rounds);
            }
        }

        return candidates.Count == 0 ? null : candidates.Min();
    }

    private static WorkflowSuspensionWake? WakeFor(MachineOneXEngine engine, MachineDelivery delivery, DateTimeOffset now)
    {
        var parked = engine.Suspensions.Snapshot()
            .Where(row => row.Status == WorkflowSuspensionStatus.Suspended && row.Kind != WorkflowSuspensionKind.SubWorkflow).ToList();
        if (parked.Count == 0)
            return null;
        if (parked.Count > 1)
        {
            throw new ArgumentException(
                $"A delivery of '{delivery.Key}' is due at {delivery.At:O} while {parked.Count} waits are parked, and it would name no row. Park one wait at a time in a scenario with deliveries, or compare parallel waits with a direct test.");
        }

        var row = parked[0];
        if (!(row.SuspendedAtUtc < delivery.At && delivery.At <= now))
            return null;
        if (row.Kind == WorkflowSuspensionKind.Sleep)
            throw new ArgumentException($"A delivery of '{delivery.Key}' is due at {delivery.At:O} while the run sleeps, and a delivery cannot wake a sleep. Remove the delivery.");
        if ((delivery.Variables is not null) != (row.Kind == WorkflowSuspensionKind.Predicate))
        {
            throw new ArgumentException(
                $"A delivery of '{delivery.Key}' at {delivery.At:O} {(delivery.Variables is null ? "has no variables, and" : "has variables, and")} the parked wait of node '{row.BlockId}' is a {row.Kind} wait. Give variables to a predicate wait only.");
        }

        if (!KeysOf(row).Contains(delivery.Key, StringComparer.Ordinal))
        {
            throw new ArgumentException(
                $"A delivery of '{delivery.Key}' at {delivery.At:O} does not name a key of the parked wait of node '{row.BlockId}'. 1.x routes keys in the host, so the harness would deliver to a row the key does not reach. Use one of the wait's keys.");
        }

        return new WorkflowSuspensionWake
        {
            ExecutionLogId = row.ExecutionLogId,
            SuspensionId = row.Id,
            Reason = row.Kind switch
            {
                WorkflowSuspensionKind.Predicate => WorkflowSuspensionWakeReasons.Poll,
                WorkflowSuspensionKind.WaitTemplate => WorkflowSuspensionWakeReasons.HelperChange,
                _ => WorkflowSuspensionWakeReasons.Trigger,
            },
            Data = row.Kind == WorkflowSuspensionKind.WaitForTrigger ? delivery.Data : null,
            Variables = row.Kind == WorkflowSuspensionKind.Predicate ? delivery.Variables : null,
        };
    }

    private static IReadOnlyCollection<string> KeysOf(MachineOneXSuspensions.Row row) => row.Kind switch
    {
        WorkflowSuspensionKind.WaitForTrigger =>
            JsonSerializer.Deserialize(row.ConfigJson, CoreJson.Info<WorkflowWaitForTriggerConfig>(WorkflowGraphHelpers.JsonOptions))?.TriggerIds ?? [],
        WorkflowSuspensionKind.Predicate =>
            JsonSerializer.Deserialize(row.ConfigJson, CoreJson.Info<WorkflowPredicateWaitConfig>(WorkflowGraphHelpers.JsonOptions))?.Keys ?? [],
        _ => WorkflowSuspensionWaker.DependencyKeysOf(row.Kind, row.ConfigJson, ExpressionDependencyWalker.Instance, WorkflowGraphHelpers.JsonOptions),
    };

    private static MachineDriverException Stuck(string message) => new(
        MachineDriverRules.OneXStuck,
        message + " A block that waits on its own cancellation token needs the world's Ledger, because without one the hang rule cannot see it.");

    private static ArgumentException Refused(string scenario, string cause, string remedy) =>
        new($"The scenario '{scenario}' cannot be compared with the 1.x engine: {cause}. {char.ToUpperInvariant(remedy[0])}{remedy[1..]}.", nameof(scenario));
}
