using AwesomeAssertions;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class WaitSleepTests
{
    public static TheoryData<string, int, int> Programs() => new()
    {
        { "a durable sleep", 5000, 0 },
        { "a durable sleep in a loop", 2000, 3 },
        { "a durable sleep of zero length", 0, 0 },
    };

    internal static MachineScenario ScenarioOf(string name, int milliseconds, int iterations) =>
        new(name, () => WaitPrograms.Sleep(milliseconds, iterations).World.World);

    [Theory]
    [MemberData(nameof(Programs))]
    public async Task A_durable_sleep_resumes_from_every_cut_in_both_modes(string name, int milliseconds, int iterations)
    {
        var scenario = ScenarioOf(name, milliseconds, iterations);

        var pumped = await MachineHarness.CutAnywhereAsync(scenario);
        var awaited = await MachineHarness.CutAnywhereAsync(new MachineScenario(name, () => scenario.Create().WithLeafMode(MachineLeafMode.Awaited)));

        pumped.Cuts.Should().BeGreaterThan(3);
        awaited.Cuts.Should().Be(pumped.Cuts);
    }

    [Theory]
    [MemberData(nameof(Programs))]
    public async Task A_durable_sleep_agrees_with_the_1x_executor_sleeping_in_process(string name, int milliseconds, int iterations)
    {
        var report = await MachineHarness.DifferentialAsync(ScenarioOf(name, milliseconds, iterations));

        report.Steps.Should().BeGreaterThan(2);
    }
}
