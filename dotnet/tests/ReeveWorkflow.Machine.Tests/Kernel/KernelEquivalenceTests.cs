using AwesomeAssertions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Machine.Testing;
using ReeveWorkflow.Machine.Tests.Core;

namespace ReeveWorkflow.Machine.Tests.Kernel;

public sealed class KernelEquivalenceTests
{
    public static TheoryData<string> M4() => [.. M4Programs.Names];

    public static TheoryData<string> Calls() => [.. CallPrograms.Names];

    public static TheoryData<string> Waits() => WaitProgramTests.AllNames();

    [Theory]
    [MemberData(nameof(M4))]
    public async Task A_kernel_run_of_an_M4_program_ends_as_the_reference_driver_does(string name) =>
        await AssertSameAsync(M4Programs.Of(name));

    [Theory]
    [MemberData(nameof(Calls))]
    public async Task A_kernel_run_of_a_call_program_ends_as_the_reference_driver_does(string name) =>
        await AssertSameAsync(CallPrograms.Of(name));

    [Theory]
    [MemberData(nameof(Waits))]
    public async Task A_kernel_run_of_a_wait_program_ends_as_the_reference_driver_does(string name) =>
        await AssertSameAsync(WaitProgramTests.ScenarioOf(name));

    [Theory]
    [MemberData(nameof(M4))]
    public async Task A_kernel_handed_the_grant_of_an_M4_program_ends_as_the_reference_driver_does(string name) =>
        await AssertSameAsync(M4Programs.Of(name), handed: true);

    [Theory]
    [MemberData(nameof(Calls))]
    public async Task A_kernel_handed_the_grant_of_a_call_program_ends_as_the_reference_driver_does(string name) =>
        await AssertSameAsync(CallPrograms.Of(name), handed: true);

    [Theory]
    [MemberData(nameof(Waits))]
    public async Task A_kernel_handed_the_grant_of_a_wait_program_ends_as_the_reference_driver_does(string name) =>
        await AssertSameAsync(WaitProgramTests.ScenarioOf(name), handed: true);

    private static async Task AssertSameAsync(MachineScenario scenario, bool handed = false)
    {
        var referenceWorld = scenario.Create();
        var reference = await new MachineReferenceDriver(referenceWorld).RunAsync();

        using var rig = await (handed ? KernelRig.HandedAsync(scenario.Create()) : KernelRig.GrantedAsync(scenario.Create()));
        var run = await rig.RunToEndAsync();

        run.End.Should().Be(KernelEnd.Ended);
        var events = rig.Started.Events.Concat(rig.Observer.Events);
        MachineCanonical.Events(events).Should().Equal(MachineCanonical.Events(reference.Events));
        MachineCanonical.Image(rig.Store.ImageOf(rig.ExecutionId)).Should().Be(MachineCanonical.Image(reference.Image));
        if (referenceWorld.Ledger is { } expectedLedger)
        {
            rig.World.Ledger!.EffectCounts().Should().BeEquivalentTo(expectedLedger.EffectCounts());
            rig.World.Ledger.CallLog().Should().Equal(expectedLedger.CallLog());
        }

        run.Row!.State.Should().Be(MachineRunState.Finished);
        run.Row.Outcome.Should().Be(reference.Image.Ending!.Kind switch
        {
            RunImageEndingKind.Completed => MachineRunOutcome.Completed,
            RunImageEndingKind.Failed => MachineRunOutcome.Failed,
            RunImageEndingKind.Cancelled => MachineRunOutcome.Cancelled,
            _ => MachineRunOutcome.TimedOut,
        });
    }
}
