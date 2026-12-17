using AwesomeAssertions;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineHarnessM4Tests
{
    public static TheoryData<string> Names() => [.. M4Programs.Names];

    public static TheoryData<string> ComparableNames() => [.. M4Programs.Comparable];

    [Theory]
    [MemberData(nameof(Names))]
    public async Task Every_M4_program_resumes_from_every_persist_point_to_the_same_run(string name)
    {
        var report = await MachineHarness.CutAnywhereAsync(M4Programs.Of(name));

        report.Cuts.Should().BeGreaterThan(2);
        report.Events.Should().BeGreaterThan(1);
    }

    [Theory]
    [MemberData(nameof(ComparableNames))]
    public async Task Every_M4_program_agrees_with_the_1x_executor(string name)
    {
        var intended = M4Programs.IntendedDifferences(name);

        var report = await MachineHarness.DifferentialAsync(M4Programs.Of(name), intended);

        report.Attempts.Should().BeGreaterThan(0);
        report.AppliedDifferences.Should().BeEquivalentTo(intended.Select(difference => difference.Name));
    }
}
