namespace ReeveWorkflow.Machine;

internal static class MachineLivenessAnalysis
{
    public static IReadOnlyList<MachineLiveness> Compute(IReadOnlyList<MachineInstruction> instructions)
    {
        var count = instructions.Count;
        foreach (var instruction in instructions)
        {
            if (instruction is MachineTryEnter or MachineTryExit or MachineRegionEnter or MachineRegionExit or MachineLoopEnter or MachineLoopNext)
            {
                throw new MachineLoweringException(MachineLoweringRules.LivenessNotModelled, instruction.Node,
                    $"Liveness does not model the handler and retry edges of '{instruction.Kind}' yet, so a program holding it cannot be analysed. "
                    + "Run this workflow with the 1.x executor.");
            }
        }

        var successors = new int[count][];
        for (var index = 0; index < count; index++)
            successors[index] = SuccessorsOf(instructions, index);

        var liveIn = new SortedSet<MachineValueKey>[count];
        var liveOut = new SortedSet<MachineValueKey>[count];
        for (var index = 0; index < count; index++)
        {
            liveIn[index] = [];
            liveOut[index] = [];
        }

        var changed = true;
        while (changed)
        {
            changed = false;
            for (var index = count - 1; index >= 0; index--)
            {
                var instruction = instructions[index];
                var after = new SortedSet<MachineValueKey>();
                foreach (var successor in successors[index])
                    after.UnionWith(liveIn[successor]);

                var before = new SortedSet<MachineValueKey>(after.Where(key => !instruction.Writes.Contains(key.Node)));
                before.UnionWith(instruction.Reads);

                if (!after.SetEquals(liveOut[index]))
                {
                    liveOut[index] = after;
                    changed = true;
                }

                if (!before.SetEquals(liveIn[index]))
                {
                    liveIn[index] = before;
                    changed = true;
                }
            }
        }

        var result = new MachineLiveness[count];
        for (var index = 0; index < count; index++)
            result[index] = new MachineLiveness([.. liveIn[index]], [.. liveOut[index]]);
        return result;
    }

    private static int[] SuccessorsOf(IReadOnlyList<MachineInstruction> instructions, int index)
    {
        var instruction = instructions[index];
        var successors = new SortedSet<int>();
        foreach (var target in instruction.Targets)
        {
            if (target < 0 || target >= instructions.Count)
                throw new InvalidOperationException(
                    $"Instruction {index} ({instruction.Kind}) jumps to {target}, outside the program of {instructions.Count} instructions.");
            successors.Add(target);
        }

        if (instruction.FallsThrough && index + 1 < instructions.Count)
            successors.Add(index + 1);
        return [.. successors];
    }
}
