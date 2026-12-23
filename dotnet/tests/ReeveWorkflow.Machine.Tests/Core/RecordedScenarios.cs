using ReeveWorkflow.Machine.Testing;
using static ReeveWorkflow.Machine.Tests.Core.MachineAwaitedTests;

namespace ReeveWorkflow.Machine.Tests.Core;

internal static class RecordedScenarios
{
    public static readonly IReadOnlyDictionary<string, Func<EchoServer, IEnumerable<MachineScenario>>> Families =
        new Dictionary<string, Func<EchoServer, IEnumerable<MachineScenario>>>(StringComparer.Ordinal)
        {
            ["calls"] = _ => CallPrograms.Comparable.Select(CallPrograms.Of),
            ["programs"] = _ => M4Programs.Comparable.Select(M4Programs.Of),
            ["waits"] = _ => Waits(),
            ["engine"] = _ => Engine(),
            ["harness"] = _ => Harness(),
            ["awaited"] = Awaited,
        };

    private static IEnumerable<MachineScenario> Waits() =>
    [
        .. WaitDifferentialTests.AllNames().Select(row => WaitDifferentialTests.ScenarioOf(row.Data)),
        .. WaitSleepTests.Programs().Select(row => WaitSleepTests.ScenarioOf(row.Data.Item1, row.Data.Item2, row.Data.Item3)),
    ];

    private static IEnumerable<MachineScenario> Engine() =>
    [
        MachineHarnessEngineClockTests.WaitsBeforeItParks(),
        MachineHarnessEngineNamespaceTests.RecheckOnAWorldNamespace([]),
        MachineHarnessEngineNamespaceTests.RecheckOnAHelper([]),
        MachineHarnessEngineNamespaceTests.RecheckOnAService([]),
        MachineHarnessEngineScheduleTests.TimeoutAnsweredLate(),
        MachineHarnessEngineScheduleTests.TwoWaitsInACallee(),
        MachineHarnessEngineScheduleTests.HelperTrueBetweenChecks(),
        MachineHarnessEngineScheduleTests.KeyedRecheck(),
        MachineHarnessEngineScheduleTests.KeyedRecheckThatShowsItsReason(),
        MachineHarnessEngineScheduleTests.SleepThenWait(),
        MachineHarnessEnginePathTests.LoopCallingACalleeThatWaits(),
        MachineHarnessEnginePathTests.RetriedAtOnce(),
        MachineHarnessEnginePathTests.Waiting(
            "a trigger wait", () => MachineHarnessEnginePathTests.TriggerWait(), [new MachineDelivery(CoreWorld.Start.AddMinutes(1), "k")]),
        MachineHarnessEnginePathTests.Calling([new MachineDelivery(CoreWorld.Start.AddHours(1), "k")]),
        MachineHarnessEnginePathTests.ReshapedEnvelope("an empty envelope"),
        MachineHarnessEnginePathTests.ReshapedEnvelope("a trigger id with no envelope"),
        MachineHarnessEnginePathTests.DroppedDeliveries(),
        MachineHarnessEnginePathTests.OutputUnderTheCap(),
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
        InAwaitedMode(MachineHarnessEnginePathTests.Waiting(
            "a trigger wait", () => MachineHarnessEnginePathTests.TriggerWait(), [new MachineDelivery(CoreWorld.Start.AddMinutes(1), "k")])),
        InAwaitedMode(MachineHarnessEnginePathTests.Calling([new MachineDelivery(CoreWorld.Start.AddHours(1), "k")])),
    ];

    private static MachineScenario InAwaitedMode(MachineScenario scenario) =>
        new(scenario.Name, () => scenario.Create().WithLeafMode(MachineLeafMode.Awaited));
}
