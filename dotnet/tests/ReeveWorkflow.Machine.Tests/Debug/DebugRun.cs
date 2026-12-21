using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Tests.Core;

namespace ReeveWorkflow.Machine.Tests.Debug;

internal sealed class DebugRun
{
    private readonly CoreWorld world;
    private readonly MachineDebugOptions options;
    private readonly List<MachineDebugPause> pauses = [];
    private readonly CancellationTokenSource runToken = new();

    public DebugRun(CoreWorld world, IEnumerable<string> breakpoints, int? timeoutSeconds = null, MachineDebugOptions? options = null, WorkflowRetryPolicy? retry = null)
    {
        this.world = world;
        this.options = options ?? new MachineDebugOptions();
        var step = MachineCore.Start(world.Linked, world.Policy, world.Begin(timeoutSeconds: timeoutSeconds, retry: retry), world.Clock.GetUtcNow());
        Image = step.Image;
        State = MachineDebugger.Begin(breakpoints);
        State = MachineDebugger.Observe(State, world.Program, step.Events);
    }

    public RunImage Image { get; private set; }

    public MachineDebugState State { get; private set; }

    public MachineOutcome? Outcome { get; private set; }

    public MachineDebugPause? Pause => State.Pause;

    public IReadOnlyList<MachineDebugPause> Pauses => pauses;

    public DateTimeOffset Now => world.Clock.GetUtcNow();

    public void Advance(TimeSpan by) => world.Clock.Advance(by);

    public MachineDebugCommandResult Command(MachineDebugCommand command)
    {
        var result = MachineDebugger.Command(State, command, Now);
        switch (result)
        {
            case MachineDebugCommandResult.Applied applied:
                State = applied.State;
                break;
            case MachineDebugCommandResult.CancelRun cancel:
                State = cancel.State;
                runToken.Cancel();
                break;
        }

        return result;
    }

    public void SetBreakpoints(params string[] nodeIds) => State = MachineDebugger.SetBreakpoints(State, nodeIds);

    public async Task RunUntilHeldOrEndedAsync()
    {
        for (var guard = 0; guard < 500; guard++)
        {
            if (runToken.IsCancellationRequested)
                CancelImage();
            var action = MachineCore.Decide(world.Program, world.Policy, Image, Now);
            switch (MachineDebugger.Gate(world.Program, Image, action, State, options, Now))
            {
                case MachineDebugGate.Paused paused:
                    State = paused.State;
                    if (paused.IsNew)
                        pauses.Add(paused.Pause);
                    return;
                case MachineDebugGate.Abandoned abandoned:
                    State = abandoned.State;
                    CancelImage();
                    break;
                case MachineDebugGate.Proceed proceed:
                    State = proceed.State;
                    if (await ActAsync(action).ConfigureAwait(false))
                        return;
                    break;
            }
        }

        throw new InvalidOperationException("The run did not end or pause.");
    }

    private async Task<bool> ActAsync(MachineAction action)
    {
        switch (action)
        {
            case Finished finished:
                Outcome = finished.Outcome;
                return true;
            case Advance advance:
                Apply(advance.Input);
                return false;
            case Wait { Kind: MachineWaitKind.Leaf }:
                return true;
            case Wait wait:
                world.Clock.SetUtcNow(wait.WakeAt!.Value);
                return false;
            case InvokeLeaf invoke:
                if (runToken.IsCancellationRequested)
                {
                    CancelImage();
                    return false;
                }

                Apply(new LeafStarted(invoke.Node));
                MachineInput? answer = null;
                using (var leafToken = CancellationTokenSource.CreateLinkedTokenSource(runToken.Token))
                {
                    try
                    {
                        answer = await world.Runner.RunAsync(world.Program, Image, invoke, world.NewServices(), leafToken.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (runToken.IsCancellationRequested)
                    {
                    }
                }

                if (runToken.IsCancellationRequested || answer is null)
                    CancelImage();
                else
                    Apply(answer);
                return false;
            default:
                throw new InvalidOperationException($"A {action.GetType().Name} is not expected.");
        }
    }

    private void CancelImage()
    {
        if (Image.Ending is null)
            Apply(new Cancel());
    }

    private void Apply(MachineInput input)
    {
        var step = MachineCore.Apply(world.Program, world.Policy, Image, input, Now);
        Image = step.Image;
        State = MachineDebugger.Observe(State, world.Program, step.Events);
    }
}
