using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests.Core;

internal static class CoreComparison
{
    public static string? Result(MachineOutcome outcome) =>
        outcome is MachineOutcome.Completed completed && completed.Outputs.TryGetValue("Result", out var value) ? value.GetString() : null;
}
