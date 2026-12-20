namespace ReeveWorkflow.Machine.Testing;

internal sealed record MachineCallInstance(MachineNodePath Site, List<MachineEvent> Events);

internal static class MachineCallHistory
{
    public static (List<MachineEvent> Root, List<MachineCallInstance> Calls) Project(IEnumerable<MachineEvent> events, int attempt)
    {
        var root = new List<MachineEvent>();
        var calls = new List<MachineCallInstance>();
        var open = new Dictionary<MachineNodePath, MachineCallInstance>();
        foreach (var machineEvent in events.Where(entry => entry.Attempt == attempt))
        {
            if (machineEvent is CallEntered entered)
            {
                var instance = new MachineCallInstance(entered.Node, []);
                calls.Add(instance);
                open[entered.Node] = instance;
                continue;
            }

            var node = machineEvent switch
            {
                NodeStarted started => started.Node,
                NodeLogged logged => logged.Node,
                NodeFinished finished => finished.Node,
                _ => null,
            };
            if (node is null)
                continue;
            var owner = open.Where(entry => IsInside(entry.Key, node)).OrderByDescending(entry => entry.Key.Segments.Count).Select(entry => entry.Value).FirstOrDefault();
            (owner?.Events ?? root).Add(machineEvent);
            if (machineEvent is NodeFinished done && open.ContainsKey(done.Node))
                open.Remove(done.Node);
        }

        return (root, calls);
    }

    private static bool IsInside(MachineNodePath site, MachineNodePath node)
    {
        var length = site.Segments.Count;
        if (node.Segments.Count <= length || node.Segments[length].Branch != MachineNodePath.CalleeBranch)
            return false;
        for (var index = 0; index < length; index++)
        {
            if (node.Segments[index] != site.Segments[index])
                return false;
        }

        return true;
    }
}
