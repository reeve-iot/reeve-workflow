using ReeveWorkflow.Core.Execution;

namespace ReeveWorkflow.Machine;

internal sealed record MachineTrySpan(MachineNodePath Node, int Enter, int Catch, int Finally, int Exit)
{
    public MachineTryPart PartAt(int ip) => ip < Catch ? MachineTryPart.Try : ip < Finally ? MachineTryPart.Catch : MachineTryPart.Finally;

    public bool Contains(int ip) => ip > Enter && ip <= Exit;
}

internal static class MachineTryLayout
{
    public static IReadOnlyList<MachineTrySpan> Of(IReadOnlyList<MachineInstruction> instructions)
    {
        var spans = new List<MachineTrySpan>();
        var claimed = new HashSet<int>();
        for (var index = 0; index < instructions.Count; index++)
        {
            if (instructions[index] is not MachineTryEnter { Part: MachineTryPart.Try } enter)
                continue;
            var node = enter.Node;
            if (!(index < enter.CatchTarget && enter.CatchTarget < enter.FinallyTarget && enter.FinallyTarget < enter.ExitIndex && enter.ExitIndex < instructions.Count)
                || instructions[enter.CatchTarget] is not MachineTryEnter { Part: MachineTryPart.Catch } catchEnter || catchEnter.Node != node
                || instructions[enter.FinallyTarget] is not MachineTryEnter { Part: MachineTryPart.Finally } finallyEnter || finallyEnter.Node != node
                || instructions[enter.ExitIndex] is not MachineTryExit { Part: MachineTryPart.Finally } exit || exit.Node != node)
                throw Malformed(node, $"The try of '{node}' at instruction {index} does not have its catch, finally and exit parts in order.");
            var tryExit = Find(instructions, node, MachineTryPart.Try, index, enter.CatchTarget);
            var catchExit = Find(instructions, node, MachineTryPart.Catch, enter.CatchTarget, enter.FinallyTarget);
            claimed.UnionWith([index, enter.CatchTarget, enter.FinallyTarget, enter.ExitIndex, tryExit, catchExit]);
            spans.Add(new MachineTrySpan(node, index, enter.CatchTarget, enter.FinallyTarget, enter.ExitIndex));
        }

        for (var index = 0; index < instructions.Count; index++)
        {
            if (instructions[index] is (MachineTryEnter or MachineTryExit) && !claimed.Contains(index))
                throw Malformed(instructions[index].Node, $"Instruction {index} ({instructions[index].Kind}) belongs to no try that starts before it.");
        }

        return spans;
    }

    private static int Find(IReadOnlyList<MachineInstruction> instructions, MachineNodePath node, MachineTryPart part, int after, int before)
    {
        var found = Enumerable.Range(after + 1, before - after - 1)
            .Where(index => instructions[index] is MachineTryExit exit && exit.Node == node && exit.Part == part).ToList();
        return found.Count == 1 ? found[0] : throw Malformed(node, $"The try of '{node}' has {found.Count} {part} exits between instructions {after} and {before}, and needs one.");
    }

    private static MachineLoweringException Malformed(MachineNodePath? node, string message) =>
        new(MachineLoweringRules.TryLayoutMalformed, node, message + " Lower the workflow again with this release.");
}
