#pragma warning disable RWMACHINE001

using ReeveWorkflow.Core.Hosting;

namespace ReeveWorkflow.EntityFrameworkCore;

internal static class MachineRunTransitions
{
    public static bool Allows(MachineRunState state, MachineRunParkedKind? parkedKind, MachineRunTarget target) => (state, target) switch
    {
        (MachineRunState.Running, _) => true,
        (MachineRunState.Parked, MachineRunTarget.Running or MachineRunTarget.Finished) => true,
        (MachineRunState.Parked, MachineRunTarget.Parked parked) => parked.Kind == parkedKind,
        _ => false,
    };

    public static bool ReleasesPlace(MachineRunState state, MachineRunParkedKind? parkedKind, MachineRunTarget target) => (state, parkedKind, target) switch
    {
        (MachineRunState.Running, _, MachineRunTarget.Finished) => true,
        (MachineRunState.Running, _, MachineRunTarget.Parked parked) => parked.Kind != MachineRunParkedKind.Sleep,
        (MachineRunState.Parked, MachineRunParkedKind.Sleep, MachineRunTarget.Finished) => true,
        _ => false,
    };

    public static bool IsWake(MachineRunState state, MachineRunParkedKind? parkedKind, MachineRunTarget target) =>
        state == MachineRunState.Parked && parkedKind != MachineRunParkedKind.Sleep && target is MachineRunTarget.Running;

    public static bool KeysAreValid(MachineRunTarget target) => target switch
    {
        MachineRunTarget.Parked { Kind: MachineRunParkedKind.Sleep } parked => parked.Keys.Count == 0,
        MachineRunTarget.Parked { Kind: MachineRunParkedKind.Trigger } parked => parked.Keys.Count > 0 && DistinctNonBlank(parked.Keys),
        MachineRunTarget.Parked parked => DistinctNonBlank(parked.Keys),
        _ => true,
    };

    private static bool DistinctNonBlank(IReadOnlyList<string> keys) =>
        keys.All(key => !string.IsNullOrWhiteSpace(key)) && keys.Distinct(StringComparer.Ordinal).Count() == keys.Count;
}
