using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting.Defaults;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine.Tests.Core;

internal sealed record DriveResult(MachineOutcome Outcome, IReadOnlyList<MachineEvent> Events, RunImage Image);

internal static class CoreDrive
{
    public static async Task<DriveResult> RunAsync(
        CoreWorld world, MachineRunStart start, bool freshPerStep = false, Func<MachineStep, bool>? stopAfter = null)
    {
        var events = new List<MachineEvent>();
        var step = MachineCore.Start(world.Program, world.Policy, start, world.Clock.GetUtcNow());
        var image = Carry(ref world, step, events, freshPerStep);
        for (var guard = 0; guard < 500; guard++)
        {
            var now = world.Clock.GetUtcNow();
            switch (MachineCore.Decide(world.Program, world.Policy, image, now))
            {
                case Finished finished:
                    return new DriveResult(finished.Outcome, events, image);
                case Advance advance:
                    step = MachineCore.Apply(world.Program, world.Policy, image, advance.Input, now);
                    image = Carry(ref world, step, events, freshPerStep);
                    break;
                case Wait wait:
                    world.Clock.SetUtcNow(wait.WakeAt ?? throw new InvalidOperationException("A leaf wait has no wake time."));
                    break;
                case InvokeLeaf invoke:
                    step = MachineCore.Apply(world.Program, world.Policy, image, new LeafStarted(invoke.Node), now);
                    image = Carry(ref world, step, events, freshPerStep);
                    var input = await RunLeafAsync(world, image, invoke);
                    step = MachineCore.Apply(world.Program, world.Policy, image, input, world.Clock.GetUtcNow());
                    image = Carry(ref world, step, events, freshPerStep);
                    break;
            }
        }

        throw new InvalidOperationException("The run did not end.");
    }

    public static async Task<MachineInput> RunLeafAsync(CoreWorld world, RunImage image, InvokeLeaf invoke)
    {
        var task = world.Runner.RunAsync(world.Program, image, invoke, world.NewServices(), CancellationToken.None);
        if (world.State.Hangs.Contains(invoke.Node.NodeId))
        {
            await world.State.Entered(invoke.Node.NodeId).WaitAsync();
            world.Clock.Advance(invoke.Timeout);
        }

        return await task;
    }

    private static RunImage Carry(ref CoreWorld world, MachineStep step, List<MachineEvent> events, bool fresh)
    {
        events.AddRange(step.Events);
        if (!fresh)
            return step.Image;
        world = world.Fresh();
        return RunImageSerializer.Deserialize(RunImageSerializer.Serialize(step.Image).Utf8Json);
    }

    public static string Canonical(IEnumerable<MachineEvent> events) =>
        string.Join("\n", events.Select(Describe));

    private static string Describe(MachineEvent machineEvent) => machineEvent switch
    {
        NodeFinished finished => $"{finished.GetType().Name}|{finished.At:O}|{finished.Attempt}|{finished.Node}|{finished.Status}|{finished.StartedAt:O}|{finished.DurationMs}"
            + $"|{Json(finished.Inputs)}|{Json(finished.Outputs)}|{finished.Error}",
        RunFinished runFinished => $"{runFinished.GetType().Name}|{runFinished.At:O}|{runFinished.Attempt}|{runFinished.Status}|{runFinished.Message}|{runFinished.Failure}"
            + $"|{Json(runFinished.Outputs)}|{runFinished.WillRetry}|{runFinished.NextAttemptNotBefore:O}",
        _ => machineEvent.ToString()!,
    };

    private static string Json(object? value) => value is null ? "-" : JsonSerializer.Serialize(
        value is IReadOnlyDictionary<string, object?> map ? map.ToDictionary(entry => entry.Key, entry => entry.Value is JsonElement ? entry.Value : entry.Value?.ToString()) : value);

    public static string Describe(MachineOutcome outcome) => outcome switch
    {
        Completed completed => "completed:" + JsonSerializer.Serialize(completed.Outputs.OrderBy(entry => entry.Key).ToDictionary(entry => entry.Key, entry => entry.Value?.ToString())),
        _ => outcome.ToString()!,
    };
}

internal sealed record OneXResult(
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>>? Outputs, Exception? Failure,
    IReadOnlyList<WorkflowExecutionStep> Steps, IReadOnlyList<WorkflowExecutionLogEntry> Log);

internal static class OneX
{
    public static async Task<OneXResult> RunAsync(
        CoreWorld world, TimeSpan advance = default, string name = "n", ReeveWorkflow.Core.Execution.IWorkflowBlocks? blocks = null)
    {
        var steps = new List<WorkflowExecutionStep>();
        var log = new List<WorkflowExecutionLogEntry>();
        var executor = new WorkflowGraphExecutor(
            blocks ?? world.Blocks, NullLoggerFactory.Instance, NullWorkflowMetrics.Instance, NullWorkflowNodeObserver.Instance,
            NullHelperResolver.Instance, world.Options);
        var parameters = new Dictionary<string, object?> { ["Name"] = name };
        var task = executor.ExecuteGraphAsync(
            new Dictionary<string, IReadOnlyDictionary<string, object?>> { ["start"] = parameters },
            world.Compiled.WorkflowId, CoreWorld.ExecutionId, CoreWorld.UserId, world.NewServices(), log, steps, WorkflowTraceMode.Full,
            debugMode: false, iterationIndex: null, callStackJson: null, depth: 0, visitedNodeIds: [], isInsideTryCatch: false,
            inputParametersForRun: parameters, triggerIdForRun: null, triggerEnvelopeForRun: null,
            cancellationToken: CancellationToken.None, compiled: CompiledWalk.Root(world.Compiled.Program), parameterSignature: ReeveWorkflow.Machine.Tests.Support.MachineFixtures.ChainSignature);
        var waits = world.State.Hangs.ToDictionary(node => node, node => world.State.Entered(node).WaitAsync());
        while (waits.Count > 0 && !task.IsCompleted)
        {
            var finished = await Task.WhenAny([task, .. waits.Values]);
            if (finished == task)
                break;
            var node = waits.First(wait => wait.Value == finished).Key;
            waits[node] = world.State.Entered(node).WaitAsync();
            world.Clock.Advance(advance);
        }

        try
        {
            return new OneXResult(await task, null, steps, log);
        }
        catch (Exception ex)
        {
            return new OneXResult(null, ex, steps, log);
        }
    }
}
