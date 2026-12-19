using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;

namespace ReeveWorkflow.Machine;

internal sealed class MachineValueSchema
{
    private readonly IReadOnlyDictionary<string, ClosedPortType?> types;

    private MachineValueSchema(bool open, IReadOnlyDictionary<string, ClosedPortType?> types)
    {
        Open = open;
        this.types = types;
    }

    public bool Open { get; }

    public IEnumerable<string> Names => types.Keys;

    public bool Admits(string name) => Open || types.ContainsKey(name);

    public static MachineValueSchema OutputsOf(CompiledNode node) =>
        new(false, node.OutputNames.ToDictionary(name => name, name => node.OutputTypes.GetValueOrDefault(name), StringComparer.Ordinal));

    public static MachineValueSchema OpenInputsOf(CompiledNode node) =>
        new(true, node.InputTypes.ToDictionary(entry => entry.Key, entry => (ClosedPortType?)entry.Value, StringComparer.Ordinal));

    public static MachineValueSchema OfCall(MachineBody body) =>
        new(false, PersistedValueCodec.CallTypes(body.ContainerNode, body.Branch, body.Canvas));

    public static MachineValueSchema OfCanvasInputs(CompiledCanvas canvas) =>
        new(false, new Dictionary<string, ClosedPortType?>(canvas.InputTypes, StringComparer.Ordinal));

    public IReadOnlyDictionary<string, ClosedPortType?> TypesFor(IEnumerable<string> names) =>
        names.ToDictionary(name => name, name => types.GetValueOrDefault(name), StringComparer.Ordinal);
}
