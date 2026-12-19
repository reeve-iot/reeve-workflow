using AwesomeAssertions;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineHarnessCallTests
{
    public static TheoryData<string> Names() => [.. CallPrograms.Names];

    [Theory]
    [MemberData(nameof(Names))]
    public async Task Every_call_program_resumes_from_every_persist_point_to_the_same_run(string name)
    {
        var report = await MachineHarness.CutAnywhereAsync(CallPrograms.Of(name));

        report.Cuts.Should().BeGreaterThan(2);
        report.Events.Should().BeGreaterThan(1);
    }
}
