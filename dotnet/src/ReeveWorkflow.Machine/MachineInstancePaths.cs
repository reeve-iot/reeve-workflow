namespace ReeveWorkflow.Machine;

internal static class MachineInstancePaths
{
    public static MachineNodePath Of(IReadOnlyList<RunImageFrame> frames, MachineNodePath path)
    {
        var calls = frames.OfType<RunImageCallFrame>().ToList();
        return Of(path, calls, calls.Count);
    }

    public static MachineNodePath Of(MachineNodePath path, List<RunImageCallFrame> calls, int below)
    {
        if (path.CalleeId is not { } id)
            return path;
        var index = calls.FindIndex(0, below, frame => frame.Callee == id);
        return index < 0 ? path : path.WithSite(Of(calls[index].Node.ToMachine(), calls, index));
    }
}
