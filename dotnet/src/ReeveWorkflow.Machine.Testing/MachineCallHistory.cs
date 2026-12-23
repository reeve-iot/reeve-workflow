namespace ReeveWorkflow.Machine.Testing;

internal sealed record MachineCallInstance(MachineNodePath Site, int Number, int EnteredIn, List<MachineEvent> Events);

internal static class MachineCallHistory
{
    public static (List<MachineEvent> Root, List<MachineCallInstance> Calls) Project(IEnumerable<MachineEvent> events, int attempt)
    {
        var root = new List<MachineEvent>();
        var calls = new List<MachineCallInstance>();
        var latest = new Dictionary<MachineNodePath, MachineCallInstance>();
        foreach (var machineEvent in events.Where(entry => entry.Attempt <= attempt))
        {
            if (machineEvent is CallEntered entered)
            {
                var instance = new MachineCallInstance(entered.Node, calls.Count, entered.Attempt, []);
                calls.Add(instance);
                latest[entered.Node] = instance;
            }
            else if (machineEvent.Attempt == attempt && NodeOf(machineEvent) is { } node)
            {
                (Owner(latest.Values, node)?.Events ?? root).Add(machineEvent);
            }
        }

        return (root, [.. calls.Where(call => call.EnteredIn == attempt || call.Events.Count > 0)]);
    }

    private static MachineNodePath? NodeOf(MachineEvent machineEvent) => machineEvent switch
    {
        NodeStarted started => started.Node,
        NodeLogged logged => logged.Node,
        NodeFinished finished => finished.Node,
        _ => null,
    };

    private static MachineCallInstance? Owner(IEnumerable<MachineCallInstance> calls, MachineNodePath node) =>
        calls.Where(call => IsInside(call.Site, node)).OrderByDescending(call => call.Site.Segments.Count).FirstOrDefault();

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
