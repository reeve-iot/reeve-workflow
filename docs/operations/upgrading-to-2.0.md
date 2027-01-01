# Upgrading to 2.0

This page takes a host from 1.10.0 to 2.0.0. A developer of the host works through it from top to bottom; the
operator who runs the upgrade needs [the upgrade itself](#the-upgrade-itself). What the release changes is listed in
[the CHANGELOG](../../CHANGELOG.md), and the general procedure is in [upgrading.md](upgrading.md).

## Before you start

2.0.0 removes the 1.x executor: `IWorkflowEngine` and everything that drove, parked, woke and recovered its runs. The
[machine core](../architecture/machine.md) is the one way to run a workflow, and the library drives no run of its own.

A host needs a driver of its own on the machine core before it upgrades: usually the
[driver kernel](../architecture/machine-drivers.md#the-driver-kernel) with the host's implementations of its five seams.
[What a driver must provide](../architecture/machine-drivers.md) lists the work.

A host that still runs workflows on the 1.x engine moves them to its driver on 1.10.0 first, where both the engine and
the machine exist, lets the 1.x runs finish if they should, and upgrades after that.

There is no way back except to restore the database backup taken before the upgrade. The migration cannot be reverted.

## Changes in the code

Work through these in order. The tables name every public type and member of 1.10.0 that 2.0.0 removes or changes.
Nothing compiles against 2.0.0 until you have done every section that applies to you.

Some of the work can be done and released on 1.10.0 first, which makes the change to 2.0.0 smaller. The wait types
and the starter are experimental there, so they need `#pragma warning disable RWMACHINE001`:

- **Waits.** Implement [`IWorkflowLeafWaits`](#blocks-of-your-own) on a block that suspends, and keep the suspend
  exception in its `ExecuteAsync`. The 1.x engine goes on calling `ExecuteAsync`; the machine calls
  `ExecuteOrWaitAsync`.
- **Leader gate.** Register an [`IWorkflowLeaderGate`](#several-replicas-and-the-leader-gate) of your own. It takes the
  place of the gate that 1.10.0 derives from the run lock.
- **Starter.** Register an [`IWorkflowExecuteStarter`](#api-clients-and-export-files). The `execute` endpoint of 1.10.0
  calls it instead of the engine.
- **Checkpoint policy.** Stop setting, sending and reading it, and stop passing its props to the editor components,
  which are optional. An update without the member clears the stored policy, and 1.x runs of that workflow then write
  their state as `WorkflowEngineOptions.RunStateWriteMode` says.

### Packages and references

Move every `ReeveWorkflow.*` and `@reeve-iot/workflow-*` package to 2.0.0 in one change.

Packages of your own that depend on `ReeveWorkflow.*`, such as an SDK or a plugin contract, come first. One that
declares an upper bound below 2.0.0 does not admit the new version: NuGet reports NU1608, and a build that treats
warnings as errors stops. Release those packages before you upgrade the host. A plugin compiled against
`ReeveWorkflow.Abstractions` 1.x that uses a removed member fails only when it runs, so rebuild every plugin against
2.0.0.

| Package | Change | What to do |
| --- | --- | --- |
| `ReeveWorkflow.Debug` | No longer published | Remove the reference. See [the debugger](#debugger). |
| `ReeveWorkflow.Redis` | No longer published | Remove the reference. See [several replicas](#several-replicas-and-the-leader-gate). |
| `ReeveWorkflow.Npgsql` | No longer published | Remove the reference. Register an [`IWorkflowLeaderGate`](#several-replicas-and-the-leader-gate) of your own if you used its gate. |
| `ReeveWorkflow.Core` | No longer depends on `Polly.Core` | Reference `Polly.Core` yourself if your code used it through this package. |
| `ReeveWorkflow.Machine` | Depends on `Polly.Core`; holds the only executor | Reference it wherever you start and drive runs. |

```xml
<ItemGroup>
  <PackageReference Include="ReeveWorkflow.EntityFrameworkCore" Version="2.0.0" />
  <PackageReference Include="ReeveWorkflow.EntityFrameworkCore.PostgreSql" Version="2.0.0" />
  <PackageReference Include="ReeveWorkflow.Machine" Version="2.0.0" />
  <PackageReference Include="ReeveWorkflow.AspNetCore" Version="2.0.0" />
  <PackageReference Include="ReeveWorkflow.Editor" Version="2.0.0" />
  <PackageReference Include="ReeveWorkflow.Blocks" Version="2.0.0" />
</ItemGroup>
```

### Registrations and host seams

`AddWorkflows`, `AddWorkflowEngine` and `GetWorkflowExecutorOptions` stay. `AddWorkflowEngine` now only registers the
settings your driver runs by. It refuses a `MaxPayloadValueBytes` of zero or less. Delete every registration and seam
of the removed executor:

```csharp
builder.Services.AddStandardWorkflowBlocks();
builder.Services.AddWorkflows(workflows => workflows.ConfigureDbContext(db => db.UseNpgsql(connectionString)))
    .AddPostgreSqlSchema()
    .AddWorkflowEditor()
    .AddWorkflowEngine();
builder.Services.AddScoped<IWorkflowExecuteStarter, MyExecuteStarter>();
builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<IWorkflowLeaderGate, MyLeaderGate>();
```

`MyExecuteStarter` is your start path, described under [the start path](#the-start-path) and
[API, clients and export files](#api-clients-and-export-files). `MyLeaderGate` is shown under
[several replicas and the leader gate](#several-replicas-and-the-leader-gate).

The library no longer applies `WorkflowEngineOptions.TraceMode` itself: the 1.x engine did. Your driver passes it in
`MachineRunColumns.TraceMode` when it admits a run, and can read the registered options from the container
(`services.GetRequiredService<WorkflowEngineOptions>().TraceMode`). A driver that passes `None` records only the steps
that carry an error.

| Removed member of a type that stays | Replaced by | What to do |
| --- | --- | --- |
| `WorkflowEngineOptions.CoordinatorIdleTimeout`, `.DurableSleep`, `.FireDedupWindow`, `.HandOverRunsOnStop`, `.MaxCheckpointBytes`, `.Recovery`, `.RunHeartbeatInterval`, `.RunStateWriteMode`, `.SleepPollInterval`, `.Waker` | none | Delete the assignment. Waking, recovery and handover belong to your driver. |
| `WorkflowEngineOptions.LoggerCategory` | none | Delete the assignment. Choose the category where your driver creates its logger. |
| `WorkflowHostDefaultsOptions.IsMultiReplica`, `.ReplicaId`, `.ReplicaIdColumnWidth`, `.AuditTransitions`, `.SignalChannels`, `.Tracing` | none | Delete the assignment. `ReplicaIdColumnWidth` is a constant: delete the code that reads it. |
| `WorkflowHostSeams.ClusterSignal`, `.ExecutionGate`, `.FireDedup`, `.NodeObserver`, `.RestartGenerations`, `.RunLockProvider`, `.RunRecoveryStore`, `.RunSlotGate`, `.RunStateStore`, `.SuspensionResumeStore`, `.SuspensionStore`, `.SuspensionWakeSource` | none | Delete the line that fills the slot, and your implementation. |

`DurableSleepBlockTypeIds`, `TimeZone`, `ResolveTimeZoneAsync`, `ExpressionNamespaces`, `Metrics` and
`GrantedCapabilities` stay.

### Cluster, admission and observation types

| Removed | Replaced by | What to do |
| --- | --- | --- |
| `IWorkflowRunSlotGate`, `SingleReplicaRunSlotGate`, `IWorkflowRunCoordinatorPool`, `WorkflowRunCoordinator`, `WorkflowRunLease`, `WorkflowRunDecision`, `IWorkflowRestartGenerations`, `InProcessRestartGenerations`, `WorkflowRestartGenerationState`, `EfWorkflowRestartGenerations`, `WorkflowRunBudgetLostException` | The [run store](../architecture/machine.md#the-run-store), which decides the budget in PostgreSQL | Act on what `MachineWorkflowKernel.ReconcileAsync` answers. |
| `IWorkflowRunLockProvider`, `IWorkflowRunLock`, `SingleReplicaRunLockProvider`, `NpgsqlWorkflowRunLockProvider`, `NpgsqlWorkflowLockOptions`, `WorkflowRunLockSeamExtensions` | none | Keep one activation of a run at a time across your replicas. |
| `IWorkflowFireDedup`, `SingleReplicaFireDedup`, `WorkflowFireKey`, `RedisWorkflowFireDedup`, `RedisFireDedupOptions`, `WorkflowFireDedupSeamExtensions` | none | Consume each trigger event once, or derive the execution id from it: a second admission of the same id is refused as `run_store_run_exists`. The library does not read `WorkflowFire.DedupKey`. |
| `IWorkflowClusterSignal`, `WorkflowClusterSignalChannels`, `WorkflowClusterIdentity`, `RedisWorkflowClusterSignal`, `WorkflowClusterSignalSeamExtensions` | none | Route deliveries, cancels and debugger commands to the replica that holds the run. |
| `RedisWorkflowRunSlotGate`, `WorkflowRunSlotGateSeamExtensions`, `RedisWorkflowOptions` | The run store | Delete the registration. |
| `IWorkflowExecutionGate`, `AlwaysRunningExecutionGate`, `DelegateExecutionGate`, `WorkflowExecutionGateSeamExtensions` | none | A host that suspends execution refuses starts in its start path and steps no run meanwhile. |
| `IWorkflowNodeObserver`, `NullWorkflowNodeObserver` | `IMachineRunObserver` and the events of a commit, such as `NodeStarted` and `NodeFinished` | Declare the methods your code needs on an interface of your own and call them from your observer. |
| `WorkflowActivitySource`, `WorkflowTracingOptions`, `WorkflowTelemetry.ActivitySourceName` | none | Remove `AddSource("ReeveWorkflow")`. Start activities in your driver if you want traces. |
| `ScopeOpeningWorkflowAuditSink` | none | Open a scope in your own sink if it needs one. |
| `LockedLeaderGate`, `WorkflowLeaderGates` | `IWorkflowLeaderGate` of your own | See [the leader gate](#several-replicas-and-the-leader-gate). |

### The start path

`IWorkflowEngine.ExecuteAsync` did several things your start path must now do itself, in the order given in
[building a program and starting a run](../architecture/machine-drivers.md#building-a-program-and-starting-a-run). Check
that yours does each of them:

- **Published version and import warnings.** Refuse a workflow that has no published version or has
  `HasImportWarnings`. Refuse the start the same way when a workflow it calls has import warnings.
- **Pin manifest and callee permission.** Build the manifest with `WorkflowVersionManifestBuilder.BuildAsync`, and leave
  out a callee that `IWorkflowAuthorization.MayReferenceWorkflowAsync` denies to the owner of the root workflow. A
  compile under a manifest asks nothing.
- **Start admission.** Ask your `IWorkflowStartAdmission`.
- **Compile.** Compile each version under the pin manifest with `WorkflowCompilationService.EnsureProgramAsync`.
- **Scripting gate.** Call `WorkflowScriptingGate.PermitsAsync` for the root and for every callee, at the start and
  again at every re-entry. Nothing in the library calls it. A host that does not runs privileged blocks unchecked.
- **Arguments.** Call `MachineStartAdmission.AdmitArgumentsAsync`, which asks your `IWorkflowStartArgumentValidator`.
- **Node validator.** Ask your `IWorkflowNodeValidator` for each version the run reaches.

`SubWorkflowBlock.AuthorizeAsync` stays, but the machine never calls it. Move a rule you put in an override into
`IWorkflowAuthorization.MayReferenceWorkflowAsync`.

| Removed or changed | Replaced by | What to do |
| --- | --- | --- |
| `WorkflowEngine.ForgetWorkflow` | none | Delete the call. The Editor refuses to delete a workflow with unfinished runs; a host that deletes workflows itself cancels their runs first. |
| `IWorkflowEngine`, `WorkflowEngine`, `WorkflowEngineSeams`, `WorkflowEngineSettings`, `WorkflowReplayOutcome` | `MachineCore.Start`, `MachineRunAdmissions.AdmitAsync` (from 3.1.0 on: `MachineRunAdmissions.Of` with `MachineWorkflowKernel.StartAsync`), `MachineRunKernel`, `MachineWorkflowKernel` | Start and drive runs with your driver. |
| `WorkflowRunAdmission` is now a static class that holds `MaxWorkflowCallDepth`: its constructor and `WorkflowRunAdmission.AdmitAsync` are gone | The start steps above | Remove the construction. |
| `WorkflowAdmissionRequest`, `WorkflowAdmissionResult`, `WorkflowAdmissionDecision`, `WorkflowAdmissionDecisionKind`, `WorkflowAdmissionOptions` | `MachineRunDecision` | Read the decision from the workflow kernel's actions. |
| `WorkflowRunPin`, `WorkflowRunPinScope`, `WorkflowVersionPinScope` | The pin manifest and `RunImage.PinnedVersions` | Pass the manifest to the compile. |
| `WorkflowCallDepthScope` | The linker, which refuses calls deeper than `WorkflowRunAdmission.MaxWorkflowCallDepth` | Delete. |
| `PinnedWorkflowVersionNotFoundException`, `WorkflowRunNotRecordedException` | `RunImageException`, `MachineLinkException`, `MachineRunStoreException` | Change the `catch`. |

### The run itself

These types belonged to the 1.x walk, its state rows, its checkpoints and its recovery. Delete code that names them;
your driver and the [run store](../architecture/machine.md#the-run-store) do the work.

`WorkflowRunCheckpoint.Read` read a 1.x checkpoint: delete the call, and read a machine run's image with
`RunImageSerializer.Deserialize`. `WorkflowRunResumer.CloseEntryAsync` ended a history entry that was left running:
delete the call, and end a machine run through your driver, which closes its history with
`MachineHistoryProjection.CloseWithFailure`. `WorkflowRunResumer.RunStateEndedReason` is gone; old rows carry the
same text, which `WorkflowAbandonmentReasons.RunStateEnded` still holds.

| Removed | Replaced by |
| --- | --- |
| `WorkflowRunner`, `WorkflowRunnerOptions`, `WorkflowGraphExecutor`, `WorkflowRunExit`, `WorkflowRunEnding`, `WorkflowRunPhase`, `WorkflowRunOutcome`, `WorkflowPreBlockState` | `MachineCore` and the driver kernel |
| `WorkflowRunCheckpoint`, `WorkflowRunRowEnding`, `WorkflowVariablesEncoder`, `WorkflowCheckpointNotWrittenException`, `WorkflowTransitionRecorder`, `WorkflowTransitionOptions`, `WorkflowContinuationFrame`, `WorkflowContinuationDivergedException`, `WorkflowCompletedSubCanvasCall`, `WorkflowCompletedSubCanvasError` | The run image, committed with `IMachineRunStore.CommitAsync` |
| `WorkflowRunHandover`, `WorkflowRunOwnershipLoss`, `WorkflowRunOwnershipLostException` | The `revision` check of `CommitAsync`, which answers `Conflict` |
| `IWorkflowRunStateStore`, `EfWorkflowRunStateStore`, `WorkflowRunStateBegin`, `WorkflowRunStateRow`, `WorkflowRunStateSummary`, `WorkflowRunStateTransition`, `WorkflowRunStatePage`, `WorkflowRunStatePageRequest` | `IMachineRunStore` |
| `IWorkflowRunRecoveryStore`, `EfWorkflowRunRecoveryStore`, `WorkflowRunRecoveryService`, `WorkflowRunRecoveryOptions`, `WorkflowRunRecoverySweep`, `WorkflowRunRecoveryClaim`, `WorkflowAbandonedTakeScan`, `WorkflowAbandonedTakeCursor`, `WorkflowRecoveryEndingReasons` | Your driver's reconcile after a restart: `IMachineRunStore.ListUnfinishedAsync` and `MachineWorkflowKernel.ReconcileAsync` |
| `WorkflowRunObservation`, `WorkflowRunObservationScope` | `MachineRunColumns.RecordLogEntries` |

### Parking, waking and sub-workflows

Delete your implementations, registrations and calls of these types. Your driver parks and wakes runs through the
kernel and its seams.

| Removed | Replaced by |
| --- | --- |
| `IWorkflowSuspensionStore`, `IWorkflowSuspensionResumeStore`, `IWorkflowSuspensionWakeSource`, `IWorkflowParkedSleepStore`, `EfWorkflowSuspensionStore`, `EfWorkflowSuspensionResumeStore` | The wait index of `IMachineRunStore` |
| `WorkflowSuspensionWaker`, `WorkflowSuspensionWakeService`, `WorkflowSuspensionOptions`, `WorkflowSuspensionWakeOptions`, `WorkflowSuspensionWake`, `WorkflowSuspensionWakeProbe`, `WorkflowSuspensionWakeOutcomes`, `WorkflowSuspensionWakeReasons`, `WorkflowSuspensionCandidate`, `WorkflowSuspensionScan`, `WorkflowSuspensionScanCursor`, `WorkflowSuspensionParkSignal`, `WorkflowSuspensionStatePayload`, `WorkflowDependencyKeys`, `WorkflowParkedWait`, `WorkflowParkedWaitScan`, `WorkflowParkedRowRead`, `WorkflowParkedSleep` | `IMachineWakeScheduler`, `IMachineRunStore.FindWaitersAsync` and `MachineRunKernel.Deliver` |
| `WorkflowSleepRunner`, `WorkflowSleepSchedule`, `WorkflowSleepOptions`, `WorkflowDurableSleepOptions` | `IMachineWakeScheduler` with a durable `MachineWake` |
| `IWorkflowRunResumer`, `WorkflowRunResumer`, `WorkflowResumeOptions`, `WorkflowResumeOutcome`, `ResumeContext` | `MachineRunKernel.StepAsync` |
| `WorkflowSubRunAnswer`, `WorkflowSubRunOutcome`, `WorkflowSubRunOutcomes`, `Wait` (the type nested in `WorkflowSubRunOutcomes`), `WorkflowSubRunOutcomeScope`, `WorkflowSubRunResumeScope` | `MachineLinker`, which links a callee into its caller's program |

### The leaf runner

The `MachineLeafRunner` constructor now requires the `sandbox` argument. Filling `Seams.BlockSandbox` alone does
nothing: resolve `IWorkflowBlockSandbox` and pass it, or pass null to run every block unsandboxed.

```csharp
var runner = new MachineLeafRunner(
    blocks, loggers, helpers, services.GetWorkflowExecutorOptions(), TimeSpan.FromSeconds(30),
    services.GetService<IWorkflowBlockSandbox>(), compilation);
```

### Blocks of your own

A block that waits implements `IWorkflowLeafWaits` and answers a `WorkflowWait`; its `ExecuteAsync` is never called.
The factory declares `CanSuspend`, and names its timeout input in `WaitBoundFrom` if it waits for a trigger or a
condition (see [declaring a wait bound](upgrading.md#declaring-a-wait-bound)). A change to a block's ports,
configuration or flags affects the runs parked at it; see
[blocks you change during the upgrade](#blocks-you-change-during-the-upgrade). A block that parks a predicate wait also implements `IWorkflowResumedOutputs`.

```csharp
public sealed class WaitForDoorPlugin : IWorkflowBlockPlugin, IWorkflowLeafWaits
{
    public Task<WorkflowLeafAnswer> ExecuteOrWaitAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
        Task.FromResult(WorkflowLeafAnswer.Wait(
            new WorkflowWaitTrigger([$"door:{inputs["Door"]}"], Timeout: TimeSpan.FromMinutes(5))));

    public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
        throw new WorkflowBlockNotExecutableException("WaitForDoor");
}
```

A block can no longer run a sub-canvas itself. A container is one of the standard containers, which the machine lowers
into the program. A block of your own that executed sub-canvases is refused when a run links it.

The container blocks and `SubWorkflowBlock` keep their ports, configuration and factories. Their `ExecuteAsync` throws
`WorkflowBlockNotExecutableException`, so a wrapper or a test that calls it must stop.

| Removed or changed | Replaced by | What to do |
| --- | --- | --- |
| `ISubCanvasExecutor`, `SubCanvasResult`, `WorkflowBlockContext.SubCanvasExecutor` | none | Delete the calls. |
| `WorkflowBlockSandbox.WrapSubCanvasExecutor`, and its place in the record's constructor and `Deconstruct` | none | Delete the override and the wrapper. |
| `WorkflowSuspendException`, `SuspendResult`, `SuspendRequest`, `SuspendPayloadTooLargeException`, `SuspendedWorkflowException` | `WorkflowLeafAnswer.Wait` with `WorkflowWaitUntil`, `WorkflowWaitTrigger` or `WorkflowWaitRecheck` | Implement `IWorkflowLeafWaits`. |
| `WorkflowWaitForTriggerConfig`, `WorkflowPredicateWaitConfig`, `WorkflowWaitTemplateConfig` | `WorkflowWait` | Build the wait instead. |
| `WorkflowResumeDecisions.ResolveResumeAuditKind`, `.ResolveResumeManifest` | none | Delete the calls. The class stays public and names the keys and values of a wait's outcome. Your driver chooses the audit kind, and the pinned versions are in `RunImage.PinnedVersions`. |
| `WorkflowWaitOutcomes.Faulted`, `.Unevaluable` | none | Delete the branches that test for them: nothing writes them. `Satisfied` and `TimedOut` stay. |
| `WorkflowDurableSleep`, `WorkflowSleepConfig` (no longer public) | `WorkflowWaitUntil`, or name the block in `DurableSleepBlockTypeIds` | The machine builds the outputs. |
| `WorkflowExecutionHelpers.ResolveSleepDurationMs` | none | Read `DurationMs`, a `long`, from the bound inputs. |
| `WorkflowExecutionHelpers.BuildResumeBlockOutput`, `.BuildVariablesSnapshot` | none | Delete. |
| `WorkflowGraphExecutorOptions.For`, `.MaxCheckpointBytes`, `.MaxSuspendPayloadBytes`, `.ParkSleepWhenAtLeast`, `.RunStateWriteMode` | `GetWorkflowExecutorOptions()` | Build the options from the container. |
| `MachineRules.BlockSuspends` | none | Delete. |

### Stored rows and reading them

Delete the code that reads these tables and sets, and read machine runs through `IMachineRunStore`.

| Removed | Replaced by |
| --- | --- |
| `WorkflowExecutionState`, `WorkflowRunStateStatus`, `WorkflowSuspension`, `WorkflowSuspensionStatus`, `WorkflowSuspensionDependencyKey`, `WorkflowRestartGeneration`, `WorkflowRestartWaiter` | `MachineRunRow`, read through `IMachineRunStore`, for machine runs only. `WorkflowSuspensionKind` stays. |
| `WorkflowDbContext.WorkflowExecutionStates`, `.WorkflowSuspensions`, `.WorkflowSuspensionDependencyKeys`, `.WorkflowRestartGenerations`, `.WorkflowRestartWaiters`, `.WorkflowDebugSessions`, `.WorkflowDebugSnapshots`, `.WorkflowDebugBlobs` | none |
| `WorkflowExecutionHistoryRetentionService.TerminalStateStatuses`, `.SelectExpiredExecutionStateIdsAsync` | none: the sweep deletes finished machine runs, whose state is `MachineRunState.Finished` |
| `WorkflowExecutionLog.NoteHandedOver` | none |
| `IWorkflowStore.LoadVersionNumberedAsync`, `EfWorkflowStore.LoadVersionNumberedAsync` | none: delete it from a store of your own |

`WorkflowExecutionLog`, its entries and its steps stay, and so does the read API. Its rows of a machine run are written
by `MachineHistoryProjection` and `WorkflowHistoryWriter`.

The history retention, the version retention and the Editor's delete check read machine runs only.

A finished 1.x run is left in `WorkflowExecutionLogs` alone, under the log's id. That is not the id its
`WorkflowExecutionState` row had, and no `MachineRunRow` exists for it. A host that stored state ids, in its own tables
or in links, maps them to log ids [before the upgrade](#the-upgrade-itself).

### Debugger

The machine's debugger is in `ReeveWorkflow.Machine`: `MachineDebugger`, `MachineDebugState` and the driver kernel's
`BeginDebug`, `SetBreakpoints` and `Command`. Its state lives in the driver's memory. Define your own API views over it
and map your own routes.

`CreateDebugSessionRequest` moves to `ReeveWorkflow.Abstractions`, in the namespace of the same name: add
`using ReeveWorkflow.Abstractions;` where you used it.

Delete your registrations, routes and implementations of the types below, and build your debugging on the machine's.

| Removed | Replaced by |
| --- | --- |
| `IWorkflowDebugHook`, `WorkflowDebugDispatcher`, `DebugPausedCounter`, `WorkflowDebugHook` | `MachineDebugger.Gate` |
| `IWorkflowDebugSessions`, `WorkflowDebugSessions`, `WorkflowOwnedDebugSessions`, `IWorkflowDebugSessionService`, `WorkflowDebugSessionService`, `WorkflowDebugSessionMapper`, `WorkflowDebugSignalPayload` | Your driver's own session handling |
| `WorkflowDebugSessionResponse`, `WorkflowDebugSnapshotResponse`, `WorkflowDebugCommandResult`, `WorkflowDebugCommandOutcome`, `SetBreakpointsRequest` | none: define your own views over `MachineDebugState` |
| `IWorkflowDebugNotifier`, `NullWorkflowDebugNotifier` | Announce the pause that a step result carries |
| `IWorkflowDebugBlobStore`, `EfWorkflowDebugBlobStore`, `WorkflowDebugSessionBlob`, `WorkflowDebugSnapshotBlob`, `WorkflowDebugSessionRetentionService` | none: nothing is persisted |
| `WorkflowDebugSession`, `WorkflowDebugSessionStatus`, `WorkflowDebugCommand`, `WorkflowDebugSnapshot`, `WorkflowDebugBlob` | `MachineDebugState`, `MachineDebugStatus`, `MachineDebugCommand`, `MachineDebugSnapshot` |
| `WorkflowDebugOptions`, `WorkflowDebugSeams`, `WorkflowDebugServiceCollectionExtensions` | `MachineDebugOptions` |

### Audit and metrics

The library itself writes one audit event, `scripting.denied`, when your start path asks the scripting gate and is
refused, and records one metric, the size of each run image. Your driver records everything else through
`IWorkflowAuditSink` and `IWorkflowMetrics`: runs started and completed, node errors (from `NodeFinished.Error`),
admissions, debug sessions, pauses and suspensions. An instrument your driver does not feed stays at zero.

Your entries from `IWorkflowRunLogContributor` are saved only when `IWorkflowRunJournal.SaveRunDetailsAsync` is called,
and the library does not call it for a machine run. Call it yourself or drop the contributor.

| Removed | What to do |
| --- | --- |
| `IWorkflowMetrics.RecordRecoveryClaim`, `.RecordRecoveryEnding`, `.RecordSuspensionWake` | Delete them from your implementation. |
| `WorkflowAuditEventKinds.ClaimedByRecovery`, `.EndedByRecovery`, `.ReenteredByRecovery`, `.ExecutionTransitioned`, `.RetakenByWaker` | Delete the references. The other kinds stay for your driver to write. |

Change log filters that name `ReeveWorkflow.Core.Execution.BlockSecrets` to `ReeveWorkflow.Machine.BlockSecrets`.
Refusal messages of the machine changed where they advised the 1.x executor; their codes did not. A test that matches
the message text must be updated.

### Error codes of failures

A failure that passes a loop, a branch, a container or a called workflow now keeps the `Code` and `Category` of its
cause. In 1.10.0 the machine named such a failure `block-failed`. The run's `MachineFailure`, the error a `TryCatch`
catches and the `_error` of the container now name the cause. A container's own timeout has the code `block-failed`,
and a run's own timeout ends the run `TimedOut` without a failure and without a code.

Find the workflows and the host code that compare with `block-failed` (`WorkflowErrorCodes.BlockFailed`) for a failure
inside a container or a called workflow, and compare with the code of the cause. You can now react to each cause.
Keep the comparison with `block-failed` where it catches the timeout of a container.

### Several replicas and the leader gate

The library has no cluster seams. The run store decides every budget in PostgreSQL, and your host keeps one activation
of a run at a time and routes its signals to it; see
[running several replicas](README.md#running-several-replicas).

The retention and compilation sweeps ask an `IWorkflowLeaderGate`. Without one of your own they now use
`SingleReplicaLeaderGate`, so every replica sweeps, even where the run lock of 1.x gave you a cluster gate before.
Two compilation sweeps that delete old verdicts at once have deadlocked in PostgreSQL. Register a gate if more than
one replica runs, for example over an advisory lock:

```csharp
public sealed class MyLeaderGate(NpgsqlDataSource dataSource) : IWorkflowLeaderGate
{
    public async Task RunUnderLeaderAsync(
        string key, Func<CancellationToken, Task> work, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var take = new NpgsqlCommand("SELECT pg_try_advisory_lock(hashtextextended($1, 0))", connection);
        take.Parameters.AddWithValue(key);
        if (await take.ExecuteScalarAsync(cancellationToken) is not true)
            return;

        try
        {
            await work(cancellationToken);
        }
        finally
        {
            await using var release = new NpgsqlCommand("SELECT pg_advisory_unlock(hashtextextended($1, 0))", connection);
            release.Parameters.AddWithValue(key);
            await release.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }
}
```

### API, clients and export files

`MapWorkflowApi` throws when no `IWorkflowExecuteStarter` is registered, so register one (scoped or singleton) before
the mapping. The `execute` endpoint writes the outputs your starter returns and answers the exceptions its doc comment
lists.

The checkpoint policy is gone. The library stored and checked it and ran nothing by it. A create or update request, or
a file given to import or validate, that still carries `checkpointPolicyJson`, even as null, is refused with 400.

| Removed | What to do |
| --- | --- |
| `WorkflowCheckpointPolicy`, `WorkflowCheckpointPolicyScope`, `RunStateWriteMode`, `RunStateWriteModeKind` | Delete. |
| `Workflow.CheckpointPolicyJson`, `Workflow.SetCheckpointPolicyJson` | Delete. |
| `CreateWorkflowRequest.CheckpointPolicyJson`, `UpdateWorkflowRequest.CheckpointPolicyJson` (constructor parameter and property of each) | Stop passing it. |
| `WorkflowResponse.CheckpointPolicyJson` (the last positional parameter), `WorkflowExportDto.CheckpointPolicyJson` | Stop reading it, and fix positional construction and deconstruction. |
| The `WorkflowEditor` constructor parameter of type `WorkflowEngineOptions` | Remove the argument. |

The npm packages keep their exports. These members are gone:

| Package | Removed | What to do |
| --- | --- | --- |
| `@reeve-iot/workflow-core`, `@reeve-iot/workflow-adapters` | nothing | Move to 2.0.0. |
| `@reeve-iot/workflow-client` | `checkpointPolicyJson` on `WorkflowResponse`, `CreateWorkflowRequest`, `UpdateWorkflowRequest` and `WorkflowExportDto`, also in `surface.json` and `surface.editor.json` | Stop sending and reading it. |
| `@reeve-iot/workflow-mui` | The props `checkpointPolicyJson` and `onCheckpointPolicyJsonChange` of `WorkflowExecutionSection` and `ParameterDeclarationDialog`, with the control | Remove the props. |

### Test harness

`MachineHarness.RecordAsync` replaces the comparison with the 1.x executor. It runs a scenario on the machine once and
answers a `MachineRunRecord` with its outcome, messages, steps and log as text, which a test compares with a record it
keeps.

Change the tests that compare the two executors into tests that keep a record.

| Removed or changed | Replaced by |
| --- | --- |
| `MachineHarness.DifferentialAsync`, `MachineDifferentialReport`, `MachineIntendedDifference`, `MachineDifferenceFacet` | `MachineHarness.RecordAsync` |
| `MachineHarnessFailure.DifferentialMismatch`, `.StaleIntendedDifference`, `.IntendedDifferenceNotShown` | none |
| `MachineDriverRules.OneXStuck`, `.OneXMoreThanOneHang`, `.OneXSecondWorldTimer`, `.AwaitedWaitCancelled` | none |
| The `clock` parameter of the `WaitBlock` constructor | Drop the argument. |
| `WaitPlan.Recheck`, `WaitPlan.Until` take an optional `hostJson` | Recompile. |
| `RunImageCatchRethrew` also holds `Code` and `Category`, optional in its constructor and part of `Deconstruct` | Recompile, and add the two to a deconstruction. |

### `RWMACHINE001`

No type is marked `[Experimental]` any more. Delete `#pragma warning disable RWMACHINE001` lines and `NoWarn` entries.

## Host migrations and data

**A host migration that names a dropped table fails on an empty database.** The library's migrations run first, so the
table is already gone when your migration runs. Guard the statement:

```csharp
migrationBuilder.Sql(
    """
    DO $$
    BEGIN
        IF to_regclass('automation.workflow_executions_state') IS NOT NULL THEN
            CREATE INDEX IF NOT EXISTS ix_host_executions_state_status
                ON automation.workflow_executions_state (status);
        END IF;
    END $$;
    """);
```

The dropped tables, all in the schema `automation`, are `workflow_executions_state`, `workflow_suspensions`,
`workflow_suspension_dependency_keys`, `workflow_restart_generations`, `workflow_restart_waiters`,
`workflow_debug_sessions`, `workflow_debug_snapshots` and `workflow_debug_blobs`. The dropped columns are
`workflow_execution_logs.result_outputs_json` and `workflows.checkpoint_policy_json`.

**Views and foreign keys of your own can block the migration.** An index, a constraint or a foreign key that is
declared on a dropped table goes with the table, and an index on a dropped column goes with the column. A view, also a
materialized one, that reads a dropped table or column, and a foreign key from another table to a dropped table, make
the migration fail, and it rolls back as a whole. A host migration cannot remove them in time, because the library's
migrations run first, so the operator removes them [before the migration](#the-upgrade-itself). Change queries of your
own that read the dropped tables and columns.

**Debug data outside the database stays.** A host that put 1.x debug data into object storage through
`IWorkflowDebugBlobStore` keeps those objects, and nothing removes them any more. Their keys are
`{sessionId}` and `{sessionId}/snapshots/{snapshotId}`, plus whatever prefix your store added. Record them
[before the upgrade](#the-upgrade-itself) and delete the objects yourself.

**Old export files.** Files written before 2.0.0 carry `checkpointPolicyJson`, often as null. A host that reads such
files keeps accepting the member, ignores it and removes it before it passes anything to the library.

**Another database provider.** `ReeveWorkflow.EntityFrameworkCore` ships no migration for your provider. Your own
migration only drops the tables and columns, so end the unfinished 1.x runs yourself first, with every 1.x replica
stopped:

```csharp
var endedAt = DateTimeOffset.UtcNow;
await db.WorkflowExecutionLogs
    .Where(log => log.Status == WorkflowExecutionStatus.Running && log.StartKind == null)
    .ExecuteUpdateAsync(
        set => set
            .SetProperty(log => log.Status, WorkflowExecutionStatus.Cancelled)
            .SetProperty(log => log.CompletedAtUtc, endedAt)
            .SetProperty(log => log.FailureReason, WorkflowFailureReasons.CancelledByUpgrade)
            .SetProperty(log => log.ErrorMessage, "The upgrade to 2.0 ended this run."),
        cancellationToken);
```

A run your driver started has a `StartKind`, so the statement leaves it alone.

## The upgrade itself

The SQL below is for PostgreSQL.

1. **See what 1.x left unfinished.** The migration cancels these runs:

   ```sql
   SELECT log.id AS execution_id, log.workflow_id, log.started_at_utc
   FROM automation.workflow_execution_logs AS log
   WHERE log.status = 0
     AND log.start_kind IS NULL
     AND NOT EXISTS (SELECT 1 FROM automation.machine_runs AS run WHERE run.execution_id = log.id)
   ORDER BY log.started_at_utc;
   ```

   What they wait for shows here:

   ```sql
   SELECT status, count(*) AS runs, min(wait_until_utc) AS next_wake
   FROM automation.workflow_executions_state
   WHERE status IN ('Pending', 'Running', 'Sleeping', 'Waiting', 'Suspended')
   GROUP BY status;

   SELECT count(*) AS parked, min(timeout_at_utc) AS first_timeout
   FROM automation.workflow_suspensions
   WHERE status = 'Suspended';
   ```

   If they should finish, first move every start to your driver: the `execute` endpoint through your
   `IWorkflowExecuteStarter`, and every trigger, schedule and other caller of `IWorkflowEngine.ExecuteAsync`. Keep the
   1.x services of 1.10.0 that wake and recover runs going until the first query returns no row. While anything still
   starts on 1.x, it need not ever return none. Otherwise go on.

2. **Stop every replica.** No 1.10.0 replica may run from here on. Nothing checks this.

3. **Save what the migration deletes and you still want.** Stored checkpoint policies, and the keys of debug data you
   keep outside the database:

   ```sql
   SELECT id, name, checkpoint_policy_json
   FROM automation.workflows
   WHERE checkpoint_policy_json IS NOT NULL;

   SELECT id::text AS blob_key FROM automation.workflow_debug_sessions
   UNION ALL
   SELECT debug_session_id::text || '/snapshots/' || id::text FROM automation.workflow_debug_snapshots;
   ```

   The ids of 1.x state rows with the ids of their logs, if you stored state ids:

   ```sql
   SELECT execution_id AS state_id, variables_json ->> 'JournalExecutionId' AS log_id
   FROM automation.workflow_executions_state
   WHERE variables_json ->> 'JournalExecutionId' IS NOT NULL;
   ```

   Also note the machine runs you have, to compare afterwards:

   ```sql
   SELECT state, count(*) FROM automation.machine_runs GROUP BY state;
   ```

4. **Back up the database.** The backup is the only way back.

5. **Remove your views and foreign keys that block the migration.** This query lists them:

   ```sql
   WITH dropped AS (
       SELECT c.oid
       FROM pg_class AS c
       WHERE c.relnamespace = 'automation'::regnamespace
         AND c.relname IN ('workflow_executions_state', 'workflow_suspensions', 'workflow_suspension_dependency_keys',
             'workflow_restart_generations', 'workflow_restart_waiters', 'workflow_debug_sessions',
             'workflow_debug_snapshots', 'workflow_debug_blobs'))
   SELECT DISTINCT 'view' AS kind, r.ev_class::regclass::text AS object, d.refobjid::regclass::text AS depends_on
   FROM pg_depend AS d
   JOIN pg_rewrite AS r ON d.classid = 'pg_rewrite'::regclass AND r.oid = d.objid
   LEFT JOIN pg_attribute AS a ON a.attrelid = d.refobjid AND a.attnum = d.refobjsubid
   WHERE d.refclassid = 'pg_class'::regclass
     AND (d.refobjid IN (SELECT oid FROM dropped)
       OR (d.refobjid = 'automation.workflow_execution_logs'::regclass AND a.attname = 'result_outputs_json')
       OR (d.refobjid = 'automation.workflows'::regclass AND a.attname = 'checkpoint_policy_json'))
   UNION ALL
   SELECT 'foreign key ' || conname, conrelid::regclass::text, confrelid::regclass::text
   FROM pg_constraint
   WHERE contype = 'f'
     AND confrelid IN (SELECT oid FROM dropped)
     AND conrelid NOT IN (SELECT oid FROM dropped);
   ```

   Drop each one it returns. Create again, after the migration, those that you still need in another form.

6. **Apply the migration `WorkflowRemoveOneXRuns`** from one process on 2.0.0: a migration job, or one replica that
   calls `EnsureWorkflowsDatabaseAsync(WorkflowDatabaseMode.MigrateThenVerify)` (see
   [applying migrations](upgrading.md#applying-migrations)). In one transaction it:

   - sets every unfinished 1.x run to `Cancelled`, completed now, with the failure reason `cancelled-by-upgrade`;
   - writes one `Warning` log entry for each of them, which names the state the run was in where a state or
     suspension row says so;
   - drops the 1.x tables and the two columns.

   It takes `ACCESS EXCLUSIVE` locks on `workflows` first, with `workflow_execution_logs`,
   `workflow_executions_state` and `workflow_suspensions`, then on every other table it drops, and holds them until
   it commits. Reads of workflows and of run history wait. Its duration follows the number of execution logs, which
   it scans without an index on the status, and the number of state and suspension rows.

   The migration runs under your command timeout, 30 seconds by default with Npgsql. For a large database raise it in
   the context options, for example `db.UseNpgsql(connectionString, npgsql => npgsql.CommandTimeout(600))`. A
   migration that fails rolls back completely, and you can run it again.

   No audit event is written. A host that wants `run.cancelled_by_upgrade` events writes them from the runs whose
   failure reason is `cancelled-by-upgrade`.

7. **Start the replicas on 2.0.0.**

8. **Check the result.**

   ```sql
   SELECT "MigrationId" FROM automation."__WorkflowMigrationsHistory" ORDER BY "MigrationId" DESC LIMIT 1;

   SELECT id AS execution_id, workflow_id, completed_at_utc
   FROM automation.workflow_execution_logs
   WHERE failure_reason = 'cancelled-by-upgrade'
   ORDER BY completed_at_utc;

   SELECT state, count(*) FROM automation.machine_runs GROUP BY state;
   ```

   The first answers `20261223121912_WorkflowRemoveOneXRuns` or a later migration. The second lists the runs that step 1
   showed and that had not finished when you stopped the replicas. The third matches the count of step 3 until the
   replicas take up runs again.

To go back, stop every replica, restore the backup of step 4 and deploy 1.10.0. What happened after the backup is lost.
The backup holds the database as it was before step 5, so your views and foreign keys come back with it.

## What stays

- **Workflows and versions.** Stored definitions are not rewritten, and the compiler is the same: a version that
  compiled on 1.10.0 compiles on 2.0.0.
- **Finished history.** Execution logs, their entries and their steps, of 1.x runs and of machine runs. The state
  rows of 1.x are dropped, so a finished 1.x run is left in `workflow_execution_logs` alone, under the log's id.
- **Machine runs.** A run that is unfinished or parked on 1.10.0 continues on 2.0.0. The run image format, the program
  format and the compiler version are the same, so a run links to the same program fingerprint. There are two
  exceptions. A run whose program holds a map value ends, see
  [below](#runs-that-hold-a-map-value). A run parked on 1.10.0 in a recheck wait whose host data is not valid JSON ends
  too: 2.0.0 refuses its run image as `run_image_format_unknown`.

### Blocks you change during the upgrade

A run also needs your own blocks to keep their shape. A block whose ports, configuration fields or flags
you change in the same upgrade, such as `CanSuspend` on a block you rewrite, gives a new fingerprint, and a parked run
that holds it ends with `run_image_program_mismatch`. So does a changed expression namespace, type vocabulary or
helper type. Make such changes while the runs are still on 1.10.0, or after they have finished.

### Runs that hold a map value

The program fingerprint names the type of a fixed value in a program. 1.10.0 wrote the name of a map's entry type, and
of a generic type, with the versions of the assemblies in it. 2.0.0 writes the names without assemblies, so that a
later release of the library, of .NET or of your own types does not end a parked run. The price is paid once: a run
parked on 1.10.0 ends with `run_image_program_mismatch` when its program holds a map value, or a value of a generic
type of yours. 2.0.0 does not read the old form.

A program holds such a value when a node of the workflow, or of a workflow it calls, fixes it: an input of a
`Map<String,…>` type set in the node's configuration or by a literal mapping, or a map in the default outputs of an
error policy. A map that a node receives from another node or computes with an expression does not count.

Let these runs finish on 1.10.0 before you upgrade, or cancel them. No query finds them, because the run store does not
hold the program. Take the unfinished runs, and look in their workflows and called workflows for such values.
