using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests.Core;

internal sealed record WaitScenario(
    string Name, Func<WaitWorld> Create, IReadOnlyList<MachineDelivery> Deliveries, IReadOnlyCollection<string>? DurableSleeps = null, ReeveWorkflow.Core.Model.WorkflowRetryPolicy? Retry = null);

internal sealed record WaitRuns(MachineDriveResult Machine, MachineOneXEngine OneX, WaitWorld MachineWorld);

internal static class WaitDifferential
{
    public static async Task<WaitRuns> RunAsync(
        WaitScenario scenario, Func<IWorkflowBlocks, IWorkflowBlocks>? wrapBlocks = null, Action<MachineOneXEngine>? beforeTheFirstWake = null)
    {
        var machineWorld = scenario.Create();
        var driven = await new MachineReferenceDriver(
            machineWorld.World.World.WithStart(Started(machineWorld, scenario)).WithDeliveries(scenario.Deliveries)).RunAsync();
        var oneXWorld = scenario.Create();
        var oneX = await MachineOneXEngineRunner.RunAsync(
            oneXWorld.World.World.WithStart(Started(oneXWorld, scenario)).WithDeliveries(scenario.Deliveries), wrapBlocks, beforeTheFirstWake);
        return new WaitRuns(driven, oneX.Engine, machineWorld);
    }

    private static MachineRunStart Started(WaitWorld world, WaitScenario scenario) =>
        world.World.Begin(retry: scenario.Retry) with { UserId = world.World.Root.OwnerId };

    public static (IReadOnlyList<string> Steps, IReadOnlyList<string> Log) OneXLines(WaitRuns runs) =>
        OneXLines(runs, [.. runs.OneX.Journal.Opened.Where(log => log.WorkflowId == runs.MachineWorld.World.Root.WorkflowId).Select(log => log.Id)]);

    public static (IReadOnlyList<string> Steps, IReadOnlyList<string> Log) OneXLines(WaitRuns runs, Guid runId) => OneXLines(runs, [runId]);

    private static (IReadOnlyList<string> Steps, IReadOnlyList<string> Log) OneXLines(WaitRuns runs, IReadOnlyList<Guid> runIds)
    {
        var segments = runIds.SelectMany(runs.OneX.Journal.DetailsOf).ToList();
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
