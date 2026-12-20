using System.Diagnostics.CodeAnalysis;

namespace ReeveWorkflow.Machine.Testing;

/// <summary>Link gates a test world can run with.</summary>
[Experimental("RWMACHINE001")]
public static class MachineLinkGates
{
    /// <summary>A gate that allows every callee, which is what a world asks at start unless it sets its own.</summary>
    public static ILinkGate AllowAll { get; } = new AllowAllGate();

    private sealed class AllowAllGate : ILinkGate
    {
        public ValueTask<MachineLinkVerdict> DecideAsync(MachineLinkGateRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult(MachineLinkVerdict.Allowed);
    }
}
