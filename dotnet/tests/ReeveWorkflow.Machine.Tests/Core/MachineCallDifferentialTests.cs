using AwesomeAssertions;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineCallDifferentialTests
{
    public static TheoryData<string> Names() => [.. CallPrograms.Comparable];

    [Theory]
    [MemberData(nameof(Names))]
    public async Task A_call_program_agrees_with_the_real_1x_engine(string name)
    {
        var scenario = CallPrograms.ScenarioOf(name);
        var machineWorld = scenario.World();
        var start = scenario.Begin(machineWorld);
        var driven = await new MachineReferenceDriver(machineWorld.World.WithStart(start)).RunAsync();
        var oneXWorld = scenario.World();
        var oneX = await RealEngineWorld.RunAsync(oneXWorld.Root, oneXWorld.Blocks, start.Parameters);

        var (root, calls) = MachineCallHistory.Project(driven.Events, 1);
        calls.Count.Should().Be(oneX.Runs.Count - 1, "one child run of 1.x per call");
        var intended = CallPrograms.IntendedOf(name);
        var scopes = new List<(string Scope, IReadOnlyList<string> Machine, IReadOnlyList<string> OneX)>
        {
            ("root", Describe(MachineHistory.Steps(root, 1), MachineHistory.Log(root, 1)), Describe(MachineHistory.Steps(oneX.Runs[0]), Quiet(MachineHistory.Log(oneX.Runs[0])))),
        };
        for (var index = 0; index < calls.Count; index++)
        {
            scopes.Add(($"call {index}", Describe(MachineHistory.Steps(calls[index].Events, 1), MachineHistory.Log(calls[index].Events, 1)),
                Describe(MachineHistory.Steps(oneX.Runs[index + 1]), Quiet(MachineHistory.Log(oneX.Runs[index + 1])))));
        }

        foreach (var (scope, machine, one) in scopes)
        {
            if (intended.FirstOrDefault(entry => entry.Scope == scope) is { } named)
            {
                machine.Should().Equal(named.Machine, $"{CallPrograms.ExecutionId} in {scope}, the machine's lines");
                one.Should().Equal(named.OneX, $"{CallPrograms.ExecutionId} in {scope}, the 1.x lines");
                machine.Should().NotEqual(one, "an intended difference shows a difference");
            }
            else
            {
                machine.Should().Equal(one, scope);
            }
        }

        intended.Select(entry => entry.Scope).Should().BeSubsetOf(scopes.Select(scope => scope.Scope));
        if (oneX.Failure is null)
            driven.Outcome.Should().BeOfType<Completed>();
        else
            driven.Outcome.Should().BeOfType<Failed>();
    }

    private static IReadOnlyList<string> Quiet(IReadOnlyList<string> log) => [.. log.Where(line => !line.Contains("|Debug|", StringComparison.Ordinal))];

    private static IReadOnlyList<string> Describe(IReadOnlyList<string> steps, IReadOnlyList<string> log) =>
        [.. steps.Select(step => "step " + step), .. log.Select(line => "log " + line)];
}
