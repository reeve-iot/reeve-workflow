using System.Text.RegularExpressions;
using AwesomeAssertions;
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
        var intended = CallPrograms.IntendedOf(name);

        var report = await MachineHarness.DifferentialAsync(CallPrograms.Of(name), intended);

        report.OneXCalls.Should().BePositive("a child run of the 1.x engine was compared");
        report.AppliedDifferences.Should().BeEquivalentTo(intended.Select(difference => difference.Name));
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task The_real_1x_engine_clock_moves_to_the_instants_of_the_call_program(string name)
    {
        var scenario = CallPrograms.ScenarioOf(name);
        var oneXWorld = scenario.World();
        var start = scenario.Begin(oneXWorld);

        var oneX = await MachineOneXEngine.RunAsync(
            oneXWorld.Root, oneXWorld.Blocks, start.Parameters, new MachineOneXEngineOptions { Clock = oneXWorld.World.Tracking, Ledger = oneXWorld.State });

        oneX.Advances.Should().Equal(CallPrograms.ClockMovesOf(name), "the instants the driver moved the clock of the real engine to");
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
}
