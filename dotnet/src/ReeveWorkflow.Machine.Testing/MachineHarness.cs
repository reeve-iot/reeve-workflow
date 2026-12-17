using System.Diagnostics.CodeAnalysis;
using System.Text;
using ReeveWorkflow.Core.Execution;
using static ReeveWorkflow.Machine.Testing.MachineReferenceDriver;

namespace ReeveWorkflow.Machine.Testing;

/// <summary>The checks every program shape of the machine core has to pass. They take no test framework: a check returns a report or throws <see cref="MachineHarnessException"/>
/// whose message names the scenario, the cut and the step and shows the first difference.</summary>
[Experimental("RWMACHINE001")]
public static class MachineHarness
{
    /// <summary>Runs the scenario once without a break, and then once more for every persist point of that run: after every applied input, which includes the point after a leaf is
    /// started and before its block runs, where a process can crash in the middle of a leaf. Each time the run is driven to the cut, its image written to JSON, everything else dropped,
    /// a fresh process booted (the program lowered again, a new runner and policy, a new service provider, a new core) and the run driven to its end from the image alone.
    /// The resumed run must end as the continuous run did: the same outcome, the same events as canonical JSON, the same final image, and every block's effects counted exactly as often.
    /// At a crash in the middle of a leaf, an idempotent block runs again and the events differ in exactly one way: one NodeStarted with Recovered set follows the NodeStarted the crashed
    /// process emitted. A block that is not idempotent must not run again: the run ends Failed with block_not_idempotent_during_recovery and its effects stay as they were at the cut.</summary>
    /// <exception cref="MachineHarnessException">A resumed run differs from the continuous one.</exception>
    /// <exception cref="MachineDriverException">The run does not end within <see cref="MachineDriverOptions.MaxSteps"/> decisions.</exception>
    public static Task<MachineCutReport> CutAnywhereAsync(MachineScenario scenario, MachineDriverOptions? options = null) =>
        CutAnywhereAsync(scenario, MachineCoreAdapter.Factory, options);

    /// <summary>Runs the scenario on the machine and on the 1.x executor and compares how the run ended, its result outputs, and its node-level history per attempt: the steps (node, block type, status,
    /// inputs, outputs, error message, error JSON) and the log entries, in order. A difference the caller knows to be intended is named in <paramref name="intended"/>.</summary>
    /// <exception cref="MachineHarnessException">The machine differs from 1.x in a way no intended difference names, or an intended difference shows none.</exception>
    public static Task<MachineDifferentialReport> DifferentialAsync(MachineScenario scenario, IReadOnlyList<MachineIntendedDifference>? intended = null) =>
        DifferentialAsync(scenario, MachineCoreAdapter.Factory, intended);

    internal static async Task<MachineCutReport> CutAnywhereAsync(MachineScenario scenario, Func<IMachineCore> core, MachineDriverOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        options ??= new MachineDriverOptions();
        var world = scenario.Create();
        var first = Begin(world, options, core, null, 0);
        first.Start(world.Start);
        var continuous = await first.ContinueAsync(null, CancellationToken.None).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The continuous run was not asked to stop.");
        var events = MachineCanonical.Events(continuous.Events);
        var finalImage = MachineCanonical.Image(continuous.Image);
        var outcome = MachineCanonical.Outcome(continuous.Outcome);
        var effects = Effects(world);
        var crashCuts = 0;

        for (var cut = 0; cut < continuous.Steps.Count; cut++)
        {
            var step = continuous.Steps[cut];
            var where = $"scenario '{scenario.Name}', cut {cut} of {continuous.Steps.Count - 1}, after {Describe(step)}";
            var cutWorld = scenario.Create();
            var prefix = Begin(cutWorld, options, core, null, 0);
            prefix.Start(cutWorld.Start);
            MachineDriveResult? early;
            try
            {
                early = await prefix.ContinueAsync(cut, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not MachineHarnessException)
            {
                throw Fail(scenario, cut, $"{where}: running to the cut threw {ex.GetType().Name}: {ex.Message}", ex);
            }

            if (early is not null)
                throw Fail(scenario, cut, $"{where}: the run ended before this cut, which the continuous run reached.", null);
            var cumulative = continuous.Steps.Take(cut + 1).Sum(applied => applied.Events.Count);
            var prefixEvents = MachineCanonical.Events(prefix.Events);
            if (!prefixEvents.SequenceEqual(events.Take(cumulative)))
                throw Fail(scenario, cut, $"{where}: the events up to the cut differ from the continuous run's.\n{Diff(events.Take(cumulative).ToList(), prefixEvents)}", null);

            var json = RunImageSerializer.Serialize(prefix.Image).Utf8Json;
            var image = RunImageSerializer.Deserialize(json);
            if (!RunImageSerializer.Serialize(image).Utf8Json.AsSpan().SequenceEqual(json))
                throw Fail(scenario, cut, $"{where}: the image does not write the same JSON after it is read back.", null);

            var effectsAtCut = Effects(cutWorld);
            var resumeAt = cutWorld.Clock.GetUtcNow();
            var crashed = prefix.Image.Pending is RunImageStarted;
            var resumed = Begin(cutWorld, options, core, image, cut + 1);
            MachineDriveResult? result;
            try
            {
                result = await resumed.ContinueAsync(null, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not MachineHarnessException and not MachineDriverException)
            {
                throw Fail(scenario, cut, $"{where}: resuming threw {ex.GetType().Name}: {ex.Message}", ex);
            }

            var actualEvents = MachineCanonical.Events(prefix.Events.Concat(resumed.Events));
            var actualEffects = Effects(cutWorld);
            if (!crashed)
            {
                Same(scenario, cut, where, "outcome", [outcome], [MachineCanonical.Outcome(result!.Outcome)]);
                Same(scenario, cut, where, "events", events, actualEvents);
                Same(scenario, cut, where, "final image", [finalImage], [MachineCanonical.Image(result.Image)]);
                Same(scenario, cut, where, "effects", [effects], [actualEffects]);
                continue;
            }

            crashCuts++;
            var pending = ((RunImageStarted)prefix.Image.Pending).Node.ToMachine();
            var leaf = resumed.Process.Program.LeafOf(pending)
                ?? throw Fail(scenario, cut, $"{where}: the image says '{pending}' is running, and the program has no such leaf.", null);
            var idempotent = resumed.Process.Policy.Blocks.TryGetValue(leaf.BlockTypeId, out var facts) && facts.IsIdempotent;
            if (idempotent)
            {
                var started = step.Events.OfType<NodeStarted>().Last();
                var expected = events.Take(cumulative).Append(MachineCanonical.Json(started with { Recovered = true }))
                    .Concat(continuous.Events.Skip(cumulative).Select(later => MachineCanonical.Json(RecoveredVisit(later, pending, resumeAt)))).ToList();
                Same(scenario, cut, where + $" (crash in the middle of idempotent leaf '{pending}')", "outcome", [outcome], [MachineCanonical.Outcome(result!.Outcome)]);
                Same(scenario, cut, where + $" (crash in the middle of idempotent leaf '{pending}')", "events", expected, actualEvents);
                Same(scenario, cut, where + $" (crash in the middle of idempotent leaf '{pending}')", "final image", [finalImage], [MachineCanonical.Image(result.Image)]);
                Same(scenario, cut, where + $" (crash in the middle of idempotent leaf '{pending}')", "effects", [effects], [actualEffects]);
                continue;
            }

            var crashWhere = where + $" (crash in the middle of leaf '{pending}', which is not idempotent)";
            if (result!.Outcome is not Failed { Failure: { } failure } || failure.Code != WorkflowRunRecoverySweep.NotIdempotentReason || failure.NodeId != pending.NodeId)
                throw Fail(scenario, cut, $"{crashWhere}: the run must end Failed with {WorkflowRunRecoverySweep.NotIdempotentReason} at '{pending.NodeId}', and it ended {MachineCanonical.Outcome(result.Outcome)}.", null);
            if (resumed.Events.OfType<NodeStarted>().Any())
                throw Fail(scenario, cut, $"{crashWhere}: the resumed run started a leaf, and a block that is not idempotent must not run again.", null);
            Same(scenario, cut, crashWhere, "effects", [effectsAtCut], [actualEffects]);
        }

        return new MachineCutReport(scenario.Name, continuous.Steps.Count, crashCuts, continuous.Events.Count);
    }

    internal static async Task<MachineDifferentialReport> DifferentialAsync(
        MachineScenario scenario, Func<IMachineCore> core, IReadOnlyList<MachineIntendedDifference>? intended)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        intended ??= [];
        var machineWorld = scenario.Create();
        var run = Begin(machineWorld, new MachineDriverOptions(), core, null, 0);
        run.Start(machineWorld.Start);
        var machine = await run.ContinueAsync(null, CancellationToken.None).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The machine run was not asked to stop.");
        var oneXWorld = scenario.Create();
        var oneX = await MachineOneXRunner.RunAsync(oneXWorld).ConfigureAwait(false);
        var maxBytes = machineWorld.Options.MaxPayloadValueBytes;
        var attempts = machine.Events.Select(machineEvent => machineEvent.Attempt).Distinct().Order().ToList();
        var applied = new List<string>();
        var compared = 0;

        var oneXOutcome = MachineCanonical.OneXOutcome(oneX);
        Facet(scenario, MachineDifferenceFacet.Outcome, intended, applied,
            [new MachineHistory.HistoryLine("", $"{oneXOutcome.Text} in {oneX.Attempts.Count} attempt(s)")],
            [new MachineHistory.HistoryLine("", $"{MachineCanonical.Outcome(machine.Outcome, oneXOutcome.NamesNode)} in {attempts.Count} attempt(s)")]);

        var count = Math.Min(attempts.Count, oneX.Attempts.Count);
        var expectedSteps = new List<MachineHistory.HistoryLine>();
        var actualSteps = new List<MachineHistory.HistoryLine>();
        var expectedLog = new List<MachineHistory.HistoryLine>();
        var actualLog = new List<MachineHistory.HistoryLine>();
        for (var index = 0; index < count; index++)
        {
            var label = $"attempt {oneX.Attempts[index].Number}: ";
            expectedSteps.AddRange(MachineHistory.StepLines(oneX.Attempts[index]).Select(line => line with { Text = label + line.Text }));
            actualSteps.AddRange(MachineHistory.StepLines(machine.Events, attempts[index], maxBytes).Select(line => line with { Text = label + line.Text }));
            expectedLog.AddRange(MachineHistory.LogLines(oneX.Attempts[index]).Select(line => line with { Text = label + line.Text }));
            actualLog.AddRange(MachineHistory.LogLines(machine.Events, attempts[index]).Select(line => line with { Text = label + line.Text }));
            compared++;
        }

        Facet(scenario, MachineDifferenceFacet.Steps, intended, applied, expectedSteps, actualSteps);
        Facet(scenario, MachineDifferenceFacet.Log, intended, applied, expectedLog, actualLog);
        return new MachineDifferentialReport(scenario.Name, compared, actualSteps.Count, applied);
    }

    private static void Facet(
        MachineScenario scenario, MachineDifferenceFacet facet, IReadOnlyList<MachineIntendedDifference> intended, List<string> applied,
        IReadOnlyList<MachineHistory.HistoryLine> oneX, IReadOnlyList<MachineHistory.HistoryLine> machine)
    {
        var named = intended.Where(difference => difference.Facet == facet).ToList();
        var raw = oneX.Select(line => line.Text).SequenceEqual(machine.Select(line => line.Text));
        if (named.Count == 0)
        {
            if (!raw)
                throw new MachineHarnessException(
                    MachineHarnessFailure.DifferentialMismatch, scenario.Name, null,
                    $"scenario '{scenario.Name}': the {facet} of the machine differ from 1.x. If the difference is intended, name it in MachineIntendedDifference.\n{Diff(oneX.Select(line => line.Text).ToList(), machine.Select(line => line.Text).ToList(), "1.x", "machine")}");
            return;
        }

        if (raw)
            throw new MachineHarnessException(
                MachineHarnessFailure.StaleIntendedDifference, scenario.Name, null,
                $"scenario '{scenario.Name}': the intended difference '{named[0].Name}' says the {facet} differ from 1.x, and they do not. Remove it.");
        var wholeFacet = named.Any(difference => difference.Nodes.Length == 0);
        var nodes = named.SelectMany(difference => difference.Nodes).ToHashSet(StringComparer.Ordinal);
        var left = wholeFacet ? [] : oneX.Where(line => !nodes.Contains(line.Node)).Select(line => line.Text).ToList();
        var right = wholeFacet ? [] : machine.Where(line => !nodes.Contains(line.Node)).Select(line => line.Text).ToList();
        if (!left.SequenceEqual(right))
            throw new MachineHarnessException(
                MachineHarnessFailure.DifferentialMismatch, scenario.Name, null,
                $"scenario '{scenario.Name}': the {facet} of the machine differ from 1.x beyond what {string.Join(", ", named.Select(difference => $"'{difference.Name}'"))} name.\n{Diff(left, right, "1.x", "machine")}");
        applied.AddRange(named.Select(difference => difference.Name));
    }

    private static MachineEvent RecoveredVisit(MachineEvent later, MachineNodePath pending, DateTimeOffset resumeAt) =>
        later is NodeFinished finished && finished.Node == pending && finished.StartedAt < resumeAt
            ? finished with { StartedAt = resumeAt, DurationMs = (long)(finished.EndedAt - resumeAt).TotalMilliseconds }
            : later;

    private static string Effects(MachineWorld world) => world.Ledger is null ? "-" : MachineCanonical.Json(world.Ledger.Effects);

    private static string Describe(MachineDriveStep step) => step.Input switch
    {
        null => "the start",
        LeafStarted started => $"LeafStarted({started.Node})",
        var input => input.GetType().Name,
    };

    private static void Same(MachineScenario scenario, int cut, string where, string what, IReadOnlyList<string> expected, IReadOnlyList<string> actual)
    {
        if (!expected.SequenceEqual(actual))
            throw Fail(scenario, cut, $"{where}: the resumed run's {what} differ from the continuous run's.\n{Diff(expected, actual)}", null);
    }

    private static MachineHarnessException Fail(MachineScenario scenario, int cut, string message, Exception? inner) =>
        new(MachineHarnessFailure.CutMismatch, scenario.Name, cut, message, inner);

    private static string Diff(IReadOnlyList<string> expected, IReadOnlyList<string> actual, string left = "continuous", string right = "resumed")
    {
        var common = 0;
        while (common < expected.Count && common < actual.Count && expected[common] == actual[common])
            common++;
        var text = new StringBuilder();
        text.Append($"first difference at line {common} ({left} has {expected.Count} lines, {right} has {actual.Count}):");
        text.Append($"\n  {left}: {(common < expected.Count ? expected[common] : "<end>")}");
        text.Append($"\n  {right}: {(common < actual.Count ? actual[common] : "<end>")}");
        return text.ToString();
    }
}
