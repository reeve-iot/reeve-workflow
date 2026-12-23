using ReeveWorkflow.Machine.Testing;
using static ReeveWorkflow.Machine.Tests.Core.MachineAwaitedTests;

namespace ReeveWorkflow.Machine.Tests.Core;

internal static class RecordedScenarios
{
    public static readonly IReadOnlyDictionary<string, Func<EchoServer, IEnumerable<MachineScenario>>> Families =
        new Dictionary<string, Func<EchoServer, IEnumerable<MachineScenario>>>(StringComparer.Ordinal)
        {
            ["calls"] = _ => CallPrograms.Names.Select(CallPrograms.Of),
            ["programs"] = _ => M4Programs.Names.Select(M4Programs.Of),
            ["waits"] = _ => Waits(),
            ["parking"] = _ => Parking(),
            ["harness"] = _ => Harness(),
            ["awaited"] = Awaited,
        };

    private static IEnumerable<MachineScenario> Waits() =>
    [
        .. WaitProgramTests.AllNames().Select(row => WaitProgramTests.ScenarioOf(row.Data)),
        .. WaitSleepTests.Programs().Select(row => WaitSleepTests.ScenarioOf(row.Data.Item1, row.Data.Item2, row.Data.Item3)),
    ];

    private static IEnumerable<MachineScenario> Parking() =>
    [
        ParkingScenarios.WaitsBeforeItParks(),
        MachineRecheckNamespaceTests.RecheckOnAWorldNamespace([]),
        MachineRecheckNamespaceTests.RecheckOnAHelper([]),
        MachineRecheckNamespaceTests.RecheckOnAService([]),
        ParkingScenarios.TimeoutAnsweredLate(),
        ParkingScenarios.TwoWaitsInACallee(),
        ParkingScenarios.HelperTrueBetweenChecks(),
        ParkingScenarios.KeyedRecheck(),
        ParkingScenarios.KeyedRecheckThatShowsItsReason(),
        ParkingScenarios.SleepThenWait(),
        ParkingScenarios.LoopCallingACalleeThatWaits(),
        ParkingScenarios.RetriedAtOnce(),
        MachineWaitCallTests.FaultedWakeInACallee(),
        ParkingScenarios.Waiting(
            "a trigger wait", () => ParkingScenarios.TriggerWait(), [new MachineDelivery(CoreWorld.Start.AddMinutes(1), "k")]),
        ParkingScenarios.Calling([new MachineDelivery(CoreWorld.Start.AddHours(1), "k")]),
        ParkingScenarios.ReshapedEnvelope("an empty envelope"),
        ParkingScenarios.ReshapedEnvelope("a trigger id with no envelope"),
        ParkingScenarios.DroppedDeliveries(),
        ParkingScenarios.OutputUnderTheCap(),
    ];

    private static IEnumerable<MachineScenario> Harness() =>
    [
        MachineHarnessTests.Chain3(),
        MachineHarnessTests.HangUnderATimeout(),
        MachineHarnessTests.PollyBackoff(),
        MachineObservedInputsTests.LeafInputOverTheCap(),
        MachineObservedInputsTests.ContainerInputOverTheCap(),
        MachineObservedInputsTests.RefusedContainerInputOverTheCap(),
        MachineTriggerPayloadStartTests.TriggerPayloadRead(),
    ];

    private static IEnumerable<MachineScenario> Awaited(EchoServer echo) =>
    [
        TaskRunAndYield(),
        LoopbackEcho(echo),
        IoRunBackoffIo(echo, []),
        IoThenARetriedFailure(echo),
        ArmedTimeout(echo),
        GuardOnAServiceClock(echo),
        AttemptWaitPastTheOldDeadline(),
        MachineContainerTests.AwaitedLoop(),
        InAwaitedMode(ParkingScenarios.Waiting(
            "a trigger wait", () => ParkingScenarios.TriggerWait(), [new MachineDelivery(CoreWorld.Start.AddMinutes(1), "k")])),
        InAwaitedMode(ParkingScenarios.Calling([new MachineDelivery(CoreWorld.Start.AddHours(1), "k")])),
    ];

    private static MachineScenario InAwaitedMode(MachineScenario scenario) =>
        new(scenario.Name, () => scenario.Create().WithLeafMode(MachineLeafMode.Awaited));
}
