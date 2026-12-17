using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests.Core;

internal sealed record DriveResult(MachineOutcome Outcome, IReadOnlyList<MachineEvent> Events, RunImage Image);

internal static class CoreDrive
{
    public static async Task<DriveResult> RunAsync(CoreWorld world, MachineRunStart start, bool freshPerStep = false)
    {
        var driver = new MachineReferenceDriver(world.World, new MachineDriverOptions { RebootEveryStep = freshPerStep });
        var result = await driver.RunAsync(start);
        return new DriveResult(result.Outcome, result.Events, result.Image);
    }

    public static Task<MachineInput> RunLeafAsync(CoreWorld world, RunImage image, InvokeLeaf invoke) =>
        MachineReferenceDriver.RunLeafAsync(world.World, world.Process, image, invoke);

    public static string Canonical(IEnumerable<MachineEvent> events) => string.Join("\n", MachineCanonical.Events(events));

    public static string Describe(MachineOutcome outcome) => MachineCanonical.Outcome(outcome);
}

internal sealed record OneXResult(MachineOneXRun Run)
{
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>>? Outputs => Run.NodeOutputs;

    public Exception? Failure => Run.Last.Failure;

    public IReadOnlyList<WorkflowExecutionStep> Steps => Run.Attempts[0].Steps;

    public IReadOnlyList<WorkflowExecutionLogEntry> Log => Run.Attempts[0].Log;
}

internal static class OneX
{
    public static async Task<OneXResult> RunAsync(CoreWorld world, ReeveWorkflow.Core.Execution.IWorkflowBlocks? blocks = null) =>
        new(await MachineOneXRunner.RunAsync(world.World, blocks));
}
