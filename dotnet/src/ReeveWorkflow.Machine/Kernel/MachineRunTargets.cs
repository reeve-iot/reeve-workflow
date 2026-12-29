using ReeveWorkflow.Core.Hosting;

namespace ReeveWorkflow.Machine.Kernel;

internal static class MachineRunTargets
{
    public static MachineRunTarget Of(RunImage image) => image switch
    {
        { Ending: { } ending } => new MachineRunTarget.Finished(OutcomeOf(ending.Kind)),
        { Pending: RunImageWaiting waiting } => ParkedOn(waiting.Spec),
        _ => new MachineRunTarget.Running(),
    };

    public static bool HoldsBackstop(MachineRunTarget target, bool hasParked) => target switch
    {
        MachineRunTarget.Running => hasParked,
        MachineRunTarget.Parked { Kind: MachineRunParkedKind.Trigger } => false,
        MachineRunTarget.Parked => true,
        _ => false,
    };

    public static bool IsDurable(MachineRunTarget target) => target is MachineRunTarget.Parked { Kind: MachineRunParkedKind.Trigger };

    private static MachineRunTarget ParkedOn(RunImageWaitSpec spec) => spec switch
    {
        RunImageWaitSleep or RunImageWaitUntil => new MachineRunTarget.Parked(MachineRunParkedKind.Sleep, []),
        RunImageWaitTrigger trigger => new MachineRunTarget.Parked(MachineRunParkedKind.Trigger, trigger.Keys),
        RunImageWaitRecheck recheck => new MachineRunTarget.Parked(MachineRunParkedKind.Recheck, recheck.Keys),
        _ => throw new ArgumentOutOfRangeException(nameof(spec), spec, "The machine knows no other wait."),
    };

    private static MachineRunOutcome OutcomeOf(RunImageEndingKind kind) => kind switch
    {
        RunImageEndingKind.Completed => MachineRunOutcome.Completed,
        RunImageEndingKind.Failed => MachineRunOutcome.Failed,
        RunImageEndingKind.Cancelled => MachineRunOutcome.Cancelled,
        RunImageEndingKind.TimedOut => MachineRunOutcome.TimedOut,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "The machine knows no other ending."),
    };
}
