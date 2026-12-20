using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests.Core;

internal sealed record WaitScenario(
    string Name, Func<WaitWorld> Create, IReadOnlyList<MachineDelivery> Deliveries, IReadOnlyCollection<string>? DurableSleeps = null, ReeveWorkflow.Core.Model.WorkflowRetryPolicy? Retry = null);

internal sealed record WaitRuns(MachineDriveResult Machine, ParkEngineWorld OneX, WaitWorld MachineWorld);

internal static class WaitDifferential
{
    private static readonly IReadOnlyDictionary<string, object?> Parameters = new Dictionary<string, object?> { ["Name"] = "n" };

    public static async Task<WaitRuns> RunAsync(
        WaitScenario scenario, Func<IWorkflowBlocks, IWorkflowBlocks>? wrapBlocks = null, Action<ParkEngineWorld>? beforeTheFirstWake = null)
    {
        var machineWorld = scenario.Create();
        var driven = await new MachineReferenceDriver(machineWorld.World.World.WithStart(machineWorld.World.Begin(retry: scenario.Retry)).WithDeliveries(scenario.Deliveries)).RunAsync();
        var oneXWorld = scenario.Create();
        var engine = ParkEngineWorld.Create(
            oneXWorld.World.Root, wrapBlocks is null ? oneXWorld.World.World.NewBlocks() : wrapBlocks(oneXWorld.World.World.NewBlocks()), oneXWorld.Clock, scenario.DurableSleeps,
            runRetryJson: scenario.Retry is null ? null : System.Text.Json.JsonSerializer.Serialize(scenario.Retry, ReeveWorkflow.Core.Model.CoreJson.Info<ReeveWorkflow.Core.Model.WorkflowRetryPolicy>(ReeveWorkflow.Core.Model.WorkflowGraphHelpers.JsonOptions)));
        var started = engine.StartAsync(Parameters);
        await engine.PumpAsync(started);
        await started;
        var instants = scenario.Deliveries.Select(delivery => delivery.At)
            .Concat(driven.Events.OfType<NodeWoke>().Select(woke => woke.At))
            .Distinct().Order().ToList();
        var changed = beforeTheFirstWake is null;
        foreach (var instant in instants)
        {
            if (!changed)
            {
                beforeTheFirstWake!(engine);
                changed = true;
            }

            if (instant > oneXWorld.Clock.GetUtcNow())
                oneXWorld.Clock.Advance(instant - oneXWorld.Clock.GetUtcNow());
            if (engine.Journal.Opened.SingleOrDefault() is not { } run)
                break;
            foreach (var delivery in scenario.Deliveries.Where(delivery => delivery.At == instant))
                await WakeAsync(engine, run.Id, delivery);
            var passes = driven.Events.OfType<NodeWoke>().Any(woke => woke.At == instant
                && woke.Cause is MachineWakeCause.Timeout or MachineWakeCause.Until
                || woke.At == instant && woke.Cause == MachineWakeCause.Poll && !scenario.Deliveries.Any(delivery => delivery.At == instant));
            if (passes)
            {
                var pass = engine.PassAsync();
                await engine.PumpAsync(pass);
                await pass;
            }
        }

        return new WaitRuns(driven, engine, machineWorld);
    }

    private static async Task WakeAsync(ParkEngineWorld engine, Guid run, MachineDelivery delivery)
    {
        var wake = new WorkflowSuspensionWake
        {
            ExecutionLogId = run,
            Reason = delivery.Variables is not null ? WorkflowSuspensionWakeReasons.Poll : WorkflowSuspensionWakeReasons.Trigger,
            Data = delivery.Data,
            Variables = delivery.Variables,
        };
        var waking = engine.WakeAsync(wake);
        await engine.PumpAsync(waking);
        await waking;
    }

    public static (IReadOnlyList<string> Steps, IReadOnlyList<string> Log) OneXLines(WaitRuns runs) => OneXLines(runs, runs.OneX.Journal.Opened.Single().Id);

    public static (IReadOnlyList<string> Steps, IReadOnlyList<string> Log) OneXLines(WaitRuns runs, Guid runId)
    {
        var segments = runs.OneX.Journal.DetailsOf(runId);
        var attempt = new MachineOneXAttempt(
            1, [.. segments.SelectMany(segment => segment.Steps)], [.. segments.SelectMany(segment => segment.Log)], null, null);
        var steps = MachineHistory.Steps(attempt).ToList();
        return (Woken([.. steps.Where((step, index) => !IsParkOfAFaultedWake(steps, index))]), MachineHistory.Log(attempt));
    }

    private static bool IsParkOfAFaultedWake(IReadOnlyList<string> steps, int index)
    {
        var fields = steps[index].Split('|');
        if (fields[1] != WaitBlock.DefaultTypeId || fields[2] != nameof(WorkflowExecutionStepStatus.Succeeded) || fields[^1] != ParkOutputs)
            return false;
        var next = steps.Skip(index + 1).Select(step => step.Split('|')).FirstOrDefault(later => later[0] == fields[0]);
        return next is not null && next[4] != "-";
    }

    private const string ParkOutputs = """{"outcome":"suspended"}""";

    public static (IReadOnlyList<string> Steps, IReadOnlyList<string> Log) MachineLines(WaitRuns runs) =>
        (Woken([.. Attempts(runs).SelectMany(attempt => MachineHistory.Steps(runs.Machine.Events, attempt))]), [.. Attempts(runs).SelectMany(attempt => MachineHistory.Log(runs.Machine.Events, attempt))]);

    private static IEnumerable<int> Attempts(WaitRuns runs) => runs.Machine.Events.Select(machineEvent => machineEvent.Attempt).Distinct().Order();

    private static IReadOnlyList<string> Woken(IEnumerable<string> steps) =>
        [.. steps.Select(step =>
        {
            var fields = step.Split('|');
            return fields.Length > 4 && fields[1] == WaitBlock.DefaultTypeId && fields[2] == nameof(WorkflowExecutionStepStatus.Succeeded) && fields[4] == "-"
                ? step[..step.LastIndexOf('|')] + "|<woken>"
                : step;
        })];
}
