using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;

namespace ReeveWorkflow.Machine;

internal static class BodySignatures
{
    internal static CanvasSignature WithPassthrough(CanvasSignature signature, IReadOnlyList<string> passthrough)
    {
        var names = signature.Inputs.Select(port => port.Name)
            .Concat(signature.UntypedInputs.Select(port => port.Name))
            .ToHashSet(StringComparer.Ordinal);
        var missing = passthrough.Where(names.Add).Select(name => new UntypedPort(name, false)).ToArray();
        return missing.Length == 0
            ? signature
            : new CanvasSignature(signature.Inputs, signature.Outputs)
            {
                UntypedInputs = [.. signature.UntypedInputs, .. missing],
                UntypedOutputs = signature.UntypedOutputs,
            };
    }
}
