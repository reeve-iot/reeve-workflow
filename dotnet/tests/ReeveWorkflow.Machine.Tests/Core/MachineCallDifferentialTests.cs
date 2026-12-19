using System.Text.RegularExpressions;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed partial class MachineCallDifferentialTests
{
    public static TheoryData<string> Names() => [.. CallPrograms.Comparable];

    [GeneratedRegex(@"^[^|]+\|Debug\|(Executing block '.*'|Block '.*' completed with \d+ outputs\.)$")]
    private static partial Regex ChildDebugLine();

    [Theory]
    [MemberData(nameof(Names))]
    public async Task A_call_program_agrees_with_the_real_1x_engine(string name)
    {
        var scenario = CallPrograms.ScenarioOf(name);
        var machineWorld = scenario.World();
        var start = scenario.Begin(machineWorld);
        var driven = await new MachineReferenceDriver(machineWorld.World.WithStart(start)).RunAsync();
        var oneXWorld = scenario.World();
        var oneX = await RealEngineWorld.RunAsync(
            oneXWorld.Root, oneXWorld.Blocks, start.Parameters, new RealEngineOptions { Clock = new FakeTimeProvider(CoreWorld.Start) });

        var (root, calls) = MachineCallHistory.Project(driven.Events, 1);
        var intended = CallPrograms.IntendedOf(name);
        var oneXRun = new MachineOneXRun([new MachineOneXAttempt(1, [], [], oneX.Failure, null)], oneX.Outputs);
        var (oneXOutcome, namesNode) = MachineCanonical.OneXOutcome(oneXRun);
        var scopes = new List<(string Scope, IReadOnlyList<string> Machine, IReadOnlyList<string> OneX)>
        {
            ("outcome", [MachineCanonical.Outcome(driven.Outcome, namesNode)], [oneXOutcome]),
            ("root", Describe(MachineHistory.Steps(root, 1), MachineHistory.Log(root, 1)), Describe(MachineHistory.Steps(oneX.Runs[0]), MachineHistory.Log(oneX.Runs[0]))),
        };
        for (var index = 0; index < Math.Max(calls.Count, oneX.Runs.Count - 1); index++)
        {
            scopes.Add(($"call {index}",
                index < calls.Count ? Describe(MachineHistory.Steps(calls[index].Events, 1), MachineHistory.Log(calls[index].Events, 1)) : [],
                index + 1 < oneX.Runs.Count ? Describe(MachineHistory.Steps(oneX.Runs[index + 1]), Quiet(MachineHistory.Log(oneX.Runs[index + 1]))) : []));
        }

        if (Environment.GetEnvironmentVariable("DUMP_CALLS") is { } dump)
        {
            foreach (var (scope, machine, one) in scopes)
                System.IO.File.AppendAllText(dump, $"\n## {name} / {scope}\nM: {string.Join(" ;; ", machine)}\nO: {string.Join(" ;; ", one)}");
        }

        foreach (var (scope, machine, one) in scopes)
        {
            if (intended.FirstOrDefault(entry => entry.Scope == scope) is { } named)
            {
                machine.Should().Equal(named.Machine, $"{named.Name} in {scope}, the machine's lines");
                one.Should().Equal(named.OneX, $"{named.Name} in {scope}, the 1.x lines");
                machine.Should().NotEqual(one, "an intended difference shows a difference");
            }
            else
            {
                machine.Should().Equal(one, scope);
            }
        }

        intended.Select(entry => entry.Scope).Should().BeSubsetOf(scopes.Select(scope => scope.Scope));
    }

    [Fact]
    public void Only_the_two_debug_forms_of_the_child_are_dropped_from_the_1x_side()
    {
        IReadOnlyList<string> log =
        [
            "c|Debug|Executing block 'Count'", "c|Debug|Block 'Count' completed with 3 outputs.", "c|Debug|Something else", "c|Warning|Executing block 'Count'",
            "c|Info|Block 'Count' completed with 3 outputs.",
        ];

        Quiet(log).Should().Equal("c|Debug|Something else", "c|Warning|Executing block 'Count'", "c|Info|Block 'Count' completed with 3 outputs.");
    }

    private static IReadOnlyList<string> Quiet(IReadOnlyList<string> log) => [.. log.Where(line => !ChildDebugLine().IsMatch(line))];

    private static IReadOnlyList<string> Describe(IReadOnlyList<string> steps, IReadOnlyList<string> log) =>
        [.. steps.Select(step => "step " + step), .. log.Select(line => "log " + line)];
}
