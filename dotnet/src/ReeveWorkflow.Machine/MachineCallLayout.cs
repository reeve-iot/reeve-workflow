namespace ReeveWorkflow.Machine;

internal static class MachineCallLayout
{
    public static IReadOnlyList<(Guid? Workflow, int Start, int End)> Of(
        IReadOnlyList<MachineInstruction> instructions, Dictionary<MachineNodePath, int> callIndexes)
    {
        var end = -1;
        for (var index = 0; index < instructions.Count; index++)
        {
            if (instructions[index] is MachineEnd)
            {
                end = index;
                break;
            }
        }

        var blocks = new List<(Guid? Workflow, int Start, int End)> { (null, 0, end < 0 ? instructions.Count - 1 : end) };
        var start = end + 1;
        var returns = new HashSet<Guid>();
        for (var index = start; index < instructions.Count; index++)
        {
            if (instructions[index] is not MachineReturn ret)
                continue;
            if (!returns.Add(ret.Callee.Target.WorkflowId))
                throw Malformed(ret.Node, $"The program holds two returns for workflow {ret.Callee.Target.WorkflowId}.");
            blocks.Add((ret.Callee.Target.WorkflowId, start, index));
            start = index + 1;
        }

        if (start != instructions.Count && end >= 0)
            throw Malformed(null, "The program holds instructions after its last return that belong to no callee.");
        for (var index = 0; index < instructions.Count; index++)
        {
            if (instructions[index] is MachineReturn ret && end >= 0 && index < end)
                throw Malformed(ret.Node, $"A return at instruction {index} lies inside the root workflow.");
            if (instructions[index] is not MachineCall call)
                continue;
            if (callIndexes.ContainsKey(call.Node))
                throw Malformed(call.Node, $"The program holds two calls for '{call.Node}'.");
            if (index == 0 || instructions[index - 1] is not MachineRegionEnter before || before.Node != call.Node
                || index + 1 >= instructions.Count || instructions[index + 1] is not MachineRegionExit after || after.Node != call.Node)
                throw Malformed(call.Node, $"The call at instruction {index} is not between the region enter and exit of '{call.Node}'.");
            if (!returns.Contains(call.Target.WorkflowId) || call.Entry != blocks.First(block => block.Workflow == call.Target.WorkflowId).Start)
                throw Malformed(call.Node, $"The call at instruction {index} does not jump to the entry of workflow {call.Target.WorkflowId}.");
            if (!((MachineReturn)instructions[blocks.First(block => block.Workflow == call.Target.WorkflowId).End]).ReturnSites.Contains(index + 1))
                throw Malformed(call.Node, $"The return of workflow {call.Target.WorkflowId} does not name the return site of the call at instruction {index}.");
            callIndexes[call.Node] = index;
        }

        return blocks;
    }

    private static MachineLoweringException Malformed(MachineNodePath? node, string message) =>
        new(MachineLoweringRules.CallLayoutMalformed, node, message + " Lower the workflow again with this release.");
}
