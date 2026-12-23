using AwesomeAssertions;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineHarnessM4Tests
{
    public static TheoryData<string> Names() => [.. M4Programs.Names];

    [Theory]
    [MemberData(nameof(Names))]
    public async Task Every_M4_program_resumes_from_every_persist_point_to_the_same_run(string name)
    {
        var report = await MachineHarness.CutAnywhereAsync(M4Programs.Of(name));

        report.Cuts.Should().BeGreaterThan(2);
        report.Events.Should().BeGreaterThan(1);
    }
}
