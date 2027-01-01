# Changelog

All notable changes to Reeve Workflow are documented here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and the project uses
[Semantic Versioning](https://semver.org/spec/v2.0.0.html). Four npm packages and eleven NuGet packages carry one
version number. Removing or renaming a public member is a major change.

## [Unreleased]

## [4.0.0] - 2027-01-01

This version is a major one: a host has to act on the changes under Upgrading.

### Changed

- A recheck that finds its condition false stores nothing: no row write, no history and no observer call.
  The time of the next check is no longer part of the run, and a run is checked at once when it is activated.
- The run image is written as `reeve.run-image/2`. An image tagged `reeve.run-image/1` is still read.
- `MachineLeafRunner.ResumeAsync` and `IMachineLeafHost.ResumeAsync` answer `null` for `MachineDue.RecheckDue` when the
  wait stays as it is.
- A start is always one transaction. `IMachineRunStore.StartAsync` is one member with an optional
  `MachineWorkflowBook`, and every store implements it.
- `MachineWorkflowAudit.Granted.From` is `MachineRunState?`, and null for a new start.
- A start in Restart mode is no longer refused as `restart_mode_superseded_by_a_newer_trigger`; older restarts that
  wait are stood aside, as before.

### Removed

- `RunImageWaiting.NextCheck` and the machine input `WaitRechecked`.
- `IMachineRunStore.AdmitAsync` and `IMachineRunStore.DecideAsync`, and `MachineRunAdmissions.AdmitAsync`.
- `MachineRunState.Admitted`, `MachineRunDecision.AlreadyDecided` and `MachineRunDecision.Missing`.
- `Workflow.WaitPollIntervalSeconds`, `Workflow.SetWaitPollIntervalSeconds` and the column
  `wait_poll_interval_seconds` of `automation.workflows`.

### Added

- `IWorkflowBlockExpressions.ReadsOf`, what an expression input reads: its helper paths, whether it reads the clock and
  which of the host's namespaces it reads, as `WorkflowExpressionReads`. The default refuses.
- `MachineCore.Decide` takes `checkedAt`, when the recheck wait of the image was last asked.

### Upgrading

- **The versions must not overlap: stop every replica first, then start the new version.** An older version does not
  read `reeve.run-image/2`: a run stored by this version ends failed (`run_image_format_unknown`) on it.
- To go back to 3.2.0: drain the unfinished runs, stop every replica, migrate down to `WorkflowMachineRunBook` with
  this version's migrations, then start 3.2.0. The poll intervals come back empty. Without the downgrade 3.2.0 fails on
  every load of a workflow, because it still maps the dropped column.
- A wrapper of `IWorkflowBlockExpressions` forwards `ReadsOf`.
- A driver of its own keeps the instant its last recheck began, passes it to `Decide`, forgets it when it commits, and
  commits nothing when a recheck answers `null`. A code that builds `RunImageWaiting` or handles `WaitRechecked` changes.
- A store of its own implements the one `StartAsync` and drops `AdmitAsync` and `DecideAsync`; a store that wraps
  another forwards that one. Any exception of it other than `run_store_start_unconfirmed` means that nothing was
  stored, so the store throws that one once its commit may have been stored, a cancellation included. Such a store also
  turns its stored `Admitted` runs into `Queued`, and, if it saved the state as a number, lowers the other numbers by
  one. A host that stored and decided in two steps calls `MachineWorkflowKernel.StartAsync`.
- Remove the cases for `Admitted`, `AlreadyDecided` and `Missing` from switches over the state and the decision, and
  handle a null `Granted.From`. The numbers behind the values of `MachineRunState` moved; the library's database stores names.
- This version has a migration: back up the database, stop every replica, migrate, then start the new version. The
  migration turns every run stored as `Admitted` into `Queued` and drops the poll-interval column with its values.
  A converted run starts at the next tick that finds a free place, whatever the workflow's mode; in Restart mode it
  waits for the running one instead of cancelling it, and only the newest of several is kept. Converted runs can
  exceed the queue limit until they are started.

## [3.2.0] - 2026-12-30

### Added

- `MachineWorkflowBook` and its `MachineRunBudgetSettings`, what a store last knew about a workflow's places, on `MachineRunDecision.Book` and
  `MachineRunPromotion.Book`, and an overload of `IMachineRunStore.StartAsync` that takes it: a start that finds a place
  free reads nothing. The overload has a default that ignores the book; a store that wraps another forwards it.
- `MachineWorkflowKernel.ReleasedAsync` for a place that was given back and `TickAsync` for the workflow's backstop, and
  `ReleasedRevision` on `MachineRunStep` and `MachineRunActivation`.
- `MachineWorkflowActions.Snapshots` and an overload of `MachineRunKernel.ActivateAsync` that takes one, so that the
  activation after a grant does not read the run.
- An overload of `MachineRunAdmissions.Of` that takes the program and the policy. The start then stores a first block that
  may run again after a crash as started, and the kernel runs it without a commit before it.
- `WorkflowExecutionHistoryRetentionOptions.ValueRetentionDays` (default 1) is how many days a finished run keeps the
  values in its image. It is clamped to at least 1 and at most `RetentionDays`.

### Changed

- A run of one block sends 5 statements in 2 commits, and none of them reads, when the host does what Upgrading says.
- The versions a run pins are in its row and the table `automation.machine_run_pins` is gone.
- `MachineWorkflowKernel.ReconcileAsync` promotes first and lists the runs only when one of them is not
  decided, so every call of it writes; `TickAsync` does not unless a run waits, nor does
  `ReleasedAsync` when the kernel also knows the run from its last answer. A start that has to
  wait no longer promotes; a release or a tick does. In `Restart`, a run that waited may now start and be cancelled when
  a newer one was stored by `AdmitAsync` and not decided yet; it used to stand aside.
- `IMachineRunObserver.CommittedAsync` is also called for a first block that the start stored as started, with the row of
  the grant. It happens only for a run whose snapshot was handed over.
- A wake that takes a place back locks the workflow's budget row in every mode.
- The execution-history sweep removes the values from a finished run's image at the first sweep after
  `ValueRetentionDays` have passed since it ended, so up to `SweepIntervalHours` later, and later still while a backlog
  is worked off. It removes the parameters, the trigger, the values the nodes wrote and the rest of the run state. The ids, pinned versions,
  fingerprint, times and ending stay, and a failure message longer than 2000 characters is cut to 2000. The revision
  and `updated_at` of the run do not change. The history tables are not touched.
- `ReeveWorkflow.History` depends on `ReeveWorkflow.Machine`.
- `automation.workflow_execution_logs` is indexed on `workflow_id` and `started_at_utc` descending, so a page of one
  workflow's runs is read in start order from the index. The index replaces the one on `workflow_id` alone. The index on
  `trigger_id`, which nothing in the library reads by, is removed.
- `automation.execution_node_log` is a plain table with the primary key `Id`, no longer a TimescaleDB hypertable keyed
  on `StartedAt` and `Id`. The old primary key and the index on `StartedAt` are gone, so no index of the table starts
  with `StartedAt`. The PostgreSQL package still requires TimescaleDB.

### Upgrading

- **Stop every replica, apply the four migrations and start the new version.** A replica on 3.1.0 does not work against
  the migrated schema.
- **Where `AddWorkflowRetention` is registered, the first sweep removes the values of every run that finished more
  than `ValueRetentionDays` ago, within the sweep's limits, and this cannot be undone.** Once an image is cleared, the
  run's
  outputs, parameters and trigger cannot be read from its image, nor from `MachineCore.Decide` over it, which for a
  completed run answers outputs that are empty or partial, or fails; read them from the history, which holds what it
  recorded. To keep them longer, set `ValueRetentionDays` before the upgraded replica starts; there is no switch that
  turns the removal off, though `ValueRetentionDays` equal to `RetentionDays` keeps the values until the run is
  deleted.
- A finished image that does not read is left as it is and marked, so no later sweep tries it again, and a warning
  names the run.
- `WorkflowMachineRunImageScrub` adds the column
  `image_scrubbed` to `automation.machine_runs` and the partial index `ix_machine_runs_unscrubbed`. Adding the column
  rewrites no rows but takes an `ACCESS EXCLUSIVE` lock, which is held while the index is built, not concurrently:
  from the moment the migration asks for the lock until it commits, reads and writes of the table wait, for a time
  that grows with the number of rows.
- `WorkflowMachineRunBook` moves the pins of unfinished runs into their rows. SQL of your own that reads `machine_run_pins` reads
  `pinned_workflow_ids` and `pinned_version_ids` of `machine_runs` instead, for runs whose state is not `Finished`.
- `WorkflowExecutionLogIndexes` locks `automation.workflow_execution_logs`. It first builds the new index, not concurrently, under a
  `SHARE` lock: reads go on and writes wait, for a time that grows with the number of rows. It then drops the two old
  indexes, which takes an `ACCESS EXCLUSIVE` lock: the drop waits for the transactions already using the table, and
  reads wait as well until the migration commits.
- A host on a provider other than PostgreSQL scaffolds a migration for these changes from its own provider; see
  [Schema ownership](docs/operations/upgrading.md#schema-ownership).
- A query of your own that filters `WorkflowExecutionLogs` by `TriggerId` no longer has an index. If you need one,
  create it in your own migrations.
- **The migration `WorkflowExecutionNodeLogPlainTable` deletes the recorded steps of all earlier runs.** It drops
  `automation.execution_node_log` and creates it empty. The runs and their log entries stay; an earlier run shows no
  steps, and a run still in progress shows only those recorded afterwards. Back up the database, or copy the table
  aside, if you need the old steps.
- `WorkflowExecutionNodeLogPlainTable` takes an `ACCESS EXCLUSIVE` lock on `automation.workflow_execution_logs`, then
  drops and creates `automation.execution_node_log`. From the moment it asks for the lock until it commits, new reads
  and writes of the run table wait (run lists and details, starts, history commits, deletes of runs); the step table is
  blocked from the drop on. It copies no rows: it takes as long as the longest transaction already open on those
  tables, then a moment. A statement that waits past its command timeout fails, the migration's own included.
- A step write that races this migration can deadlock (`40P01`) with it: one that inserts a step in a transaction that
  has not yet read or written the run table, as `IWorkflowRunJournal.SaveRunDetailsAsync` or a write of your own can.
  Either the write or the migration fails. The library does not retry the write: it is rolled back and the exception
  reaches the caller. A failed migration changes nothing; run it again. Machine run commits read the run table first.
- A query of your own that filters the step table by `StartedAt` no longer has an index. If you need one, create it in
  your own migrations.
- Indexes, grants and TimescaleDB policies you added to the step table are dropped with it; grant your application
  role access to the new table if your default privileges do not. A view or foreign key of your own that depends on
  the table makes the migration fail: drop it first and create it again.
- `WorkflowExecutionNodeLogPlainTable` cannot be reverted. To go back to 3.1.0, stop every replica and migrate down to
  `WorkflowMachineRunImageScrub`, which brings `machine_run_pins` back; 3.1.0 runs against what the other three left.
- What follows is optional and brings the counts under Changed. Keep one `MachineWorkflowKernel` for the life of a workflow's
  activation. Call `ReleasedAsync` with the run's id and `ReleasedRevision` for a result that says `PromoteWorkflow`, and
  `TickAsync` from the backstop. Hand each of `Snapshots` to the activation of its run, and only then build admissions with
  the program and the policy. Forward the new `StartAsync` from a store that wraps another.

## [3.1.0] - 2026-12-30

### Added

- `MachineWorkflowKernel.StartAsync` and `IMachineRunStore.StartAsync` store a run and decide its place in one
  transaction. The member of the interface has a default that calls `AdmitAsync` and `DecideAsync`, so a store of a
  host's own keeps working; a store that wraps another forwards it. `MachineRunAdmissions.AdmitAsync` followed by
  `ReconcileAsync` works as before.
- `MachineRunAdmissions.Of` builds the plain data that `StartAsync` takes from a started run.
- `MachineRunStoreRules.StartUnconfirmed` (`run_store_start_unconfirmed`), the one failure of a start after which the run
  may be stored.
- `MachineRunCommit.Current` and a constructor that takes the row the writer holds.

### Changed

- The PostgreSQL store reads less: the lock of a workflow's budget returns its settings, and a commit is one conditional
  update that reads neither the run nor its history row. A run of one block sends 12 statements in 3 commits.
- A commit that carries the writer's row and asks for a move that row does not allow is refused as
  `run_store_transition_invalid` even when the row is stale.

## [3.0.0] - 2026-12-29

This version is a major one: a host has to act on the changes under Upgrading.

### Changed

- The machine driver sends fewer statements and commits for the start and the run of a workflow. The PostgreSQL store
  takes no savepoints, locks the budget row before it inserts one, and reads a run ahead of its lock only for a commit
  that may be a wake. `ReconcileAsync` promotes and lists the runs again only when a run waits for a place or another
  activation acted. The result of a leaf and the start of the next one are committed together, so one `StepAsync` can
  run a chain of leaves.
- A run holds a backstop of its own from its first park on. A pending delivery or cancel no longer arms it.
- `ReconcileAsync` answers a failure to decide a run or to promote in `MachineWorkflowActions.Failures` and no longer
  throws it.

### Added

- `MachineRunCommit.MayWake`, true unless set. A store of a host's own may ignore it.
- `MachineWorkflowActions.Failures`, what deciding or promoting threw during a reconcile.

### Upgrading

- The workflow backstop now covers a run before its first park. Keep it armed from before a run is stored and while
  `MachineWorkflowActions.Backstop` is true, and at each tick send Run to every row in `Run`.
- Repeat a step that threw: keep the activation, and after `RetryInterval`, by a timer of the host's own, call
  `MachineRunKernel.Wake` and step again. No reminder is armed for it.
- Log `MachineWorkflowActions.Failures`.
- A reminder the previous release armed for a run that never parked goes away with the run.

## [2.1.1] - 2026-12-28

### Fixed

- `readDraftAnalysis` reads the answer for a block that forwards a passthrough variable while one of its branches has
  never been opened. It refused the whole answer, so the editor reported no findings and no types for the draft.

## [2.1.0] - 2026-12-28

### Added

- A node may carry a name of the author's own: `displayName` in a stored node, `WorkflowNodeDefinition.DisplayName` and
  `WorkflowNode.displayName`. It is optional and never empty. Node ids, expressions and runs are unchanged.
- The editor store action `updateNodeDisplayName`, where a blank name removes it, and the core helper
  `visibleNodeName`.
- A **Block name** field in `NodeConfigPanel`. A named block shows its name on the canvas, in the sub-canvas breadcrumb
  and in the mapping dialog, and its tooltip also names the block type.
- `StoredDocumentFault.canvasNodeNames`, the container names on the path to a duplicate node id.

### Changed

- Findings and compiler diagnostics name a node by its own name where it has one.
- `WorkflowDiffNode.Name` holds an added or removed node's `displayName`, or an empty string when it has none. A rename
  alone is no difference between versions.

### Upgrading

An earlier version refuses a stored document that holds `displayName` on a node as an unknown key. Upgrade every
reader of the stored documents before anyone names a block.

## [2.0.0] - 2026-12-23

The 1.x executor is gone, and the machine core with its driver kernel is the one way to run a workflow. A host that
runs its workflows on the 1.x engine moves to a driver of its own on 1.10.0, where both exist, and then upgrades. A
database migration cancels the runs the 1.x executor left unfinished and drops their tables, and only a restore of a
backup goes back.

### Removed

- **The 1.x executor.** `IWorkflowEngine`, `WorkflowEngine` and the graph walk, the run coordinator, the waker, the
  sleep runner, the resumer and the recovery sweep, with their stores, host seams and settings. `AddWorkflowEngine` now
  registers the settings a host's driver runs by and starts no service.
- **The packages `ReeveWorkflow.Debug`, `ReeveWorkflow.Redis` and `ReeveWorkflow.Npgsql`.** `CreateDebugSessionRequest`
  moves to `ReeveWorkflow.Abstractions`, in the namespace of that name.
- **The cluster seams**: the run lock, the run slot gate, fire de-duplication and the cluster signal, with the settings
  of a replica. The run store decides every workflow's concurrency budget in PostgreSQL.
- **The 1.x hooks**: the node observer, the execution gate, the debug hook, the sub-canvas executor and the activity
  source, the audit kinds and the metrics only the 1.x executor wrote.
- **The checkpoint policy**: the .NET types, the API, export and client members, the editor control and the column. The
  library stored and checked the policy and ran nothing by it.
- **The 1.x tables** (run state, suspensions, restart generations and debug data), the column
  `result_outputs_json`, their entities and their `DbSet` properties.
- **The comparison with the 1.x executor** in `ReeveWorkflow.Machine.Testing`: `MachineHarness.DifferentialAsync` and
  the types only it used.

### Changed

- `MapWorkflowApi` refuses to map when no `IWorkflowExecuteStarter` is registered. The `execute` endpoint has no other
  way to start a run.
- The container blocks and `SubWorkflow` describe their ports and configuration only. Their `ExecuteAsync` throws
  `WorkflowBlockNotExecutableException`.
- The `MachineLeafRunner` constructor requires the block sandbox argument. Pass null to run blocks unsandboxed.
- Without a registered `IWorkflowLeaderGate` the retention and compilation sweeps use `SingleReplicaLeaderGate`, so
  every replica runs every pass.
- History retention, version retention and the Editor's delete check read machine runs only.
- The library no longer applies `WorkflowEngineOptions.TraceMode`. The host's driver passes it in
  `MachineRunColumns.TraceMode`.
- No type is marked `[Experimental]`; the diagnostic `RWMACHINE001` no longer exists.
- A failure that passes a loop, a branch, a container or a called workflow keeps the code and category of its cause.
  `MachineFailure`, the error a `TryCatch` catches and the container's `_error` name the cause instead of
  `block-failed`. Change workflows and host code that compare with `block-failed` there. A container's own timeout
  still has `block-failed`.
- Helpers only the machine used are no longer public (`WorkflowDurableSleep`, `WorkflowSleepConfig`,
  `WorkflowExecutionHelpers.ResolveSleepDurationMs`).
- `WorkflowResumeDecisions` no longer has `ResolveResumeAuditKind` and `ResolveResumeManifest`, and
  `WorkflowWaitOutcomes` no longer has `Faulted` and `Unevaluable`. Nothing writes these outcomes any more.
- `RunImageCatchRethrew` holds the code and category of the failure it passes on.
- `ReeveWorkflow.Core` no longer depends on `Polly.Core`; `ReeveWorkflow.Machine` does.
- Refusal messages of the machine no longer advise the 1.x executor. Their codes are unchanged.
- The warnings about unresolved secrets are logged under `ReeveWorkflow.Machine.BlockSecrets`.

### Fixed

- The program fingerprint named the type of a map value, and of a value of a generic type, with assembly versions, so
  a new release of the library, of .NET or of the type's assembly ended every parked run whose program holds one. It
  names types without assemblies.
- `AddWorkflowEngine` and the `MachineLeafRunner` constructor refuse a `MaxPayloadValueBytes` below 1. Such a value
  passed startup and then failed every run.
- A repeated member name in a wait's host data now fails the node with `suspend-config-invalid` instead of
  `block-failed`.
- A recheck wait whose host data is not JSON is refused as `suspend-config-invalid` instead of parked. A run parked in
  such a wait on 1.10.0 is refused as `run_image_format_unknown` and ends.
- The machine writes a node's error note and a sleep's outcome, and fingerprints a map in a node's configuration,
  without reflection, so a NativeAOT process can.
- A wake that fired a fraction early was not set again when its instant passed while the step ran, so a run slept until
  the next firing, one `RetryInterval` later.

### Added

- The migration `WorkflowRemoveOneXRuns`. It sets every unfinished 1.x run to `Cancelled` with the failure reason
  `cancelled-by-upgrade`, writes one log entry for it and drops the 1.x tables.
- `WorkflowBlockNotExecutableException`.
- `MachineHarness.RecordAsync` and `MachineRunRecord`: what the machine showed in one run of a scenario, as text a
  test can compare.
- `WorkflowCanvas` takes `onToggleBreakpoint`, called with the id of a right-clicked block, also on a read-only canvas.

### Upgrading

Follow [Upgrading to 2.0](docs/operations/upgrading-to-2.0.md). It lists every removed and changed public name. In
short:

1. On 1.10.0, move every start and every run to a driver of your own on the machine core.
2. Move every package to 2.0.0, drop the three removed packages and fix what no longer compiles. Register an
   `IWorkflowExecuteStarter` before `MapWorkflowApi`, and an `IWorkflowLeaderGate` if more than one replica runs.
3. Guard your own migrations that name a dropped table. Accept and drop `checkpointPolicyJson` in export files written
   before 2.0.0.
4. Stop every replica, back up the database, apply the migration `WorkflowRemoveOneXRuns`, and start the replicas on
   2.0.0. A host on another provider ends its unfinished 1.x runs itself before its own migration drops the tables.

One kind of machine run does not continue. A run parked on 1.10.0 whose program holds a fixed map value, in a node's
configuration, a literal mapping or the default outputs of an error policy, or a value of a generic type of the host,
ends with `run_image_program_mismatch`. Let such runs finish on 1.10.0 first.

## [1.10.0] - 2026-12-22

The 1.x executor's behaviour is unchanged. The additions give a host of machine runs a paged run list and more of each
run's history.

### Added

- `IMachineLeafHost.BeforeSleepEndsAsync`: `MachineRunKernel` calls it when a durable sleep ends, because its time came or
  because the deadline of a region around it did, before it commits the end, so a host can refuse the run there. The
  run's own deadline and a cancel do not call it. The default does nothing (experimental).
- The read API answers the attempt number of each step and log entry (`AttemptNumber`), the call stack of each step
  (`CallStackJson`) and, on the execution detail, when a machine run was granted its place (`GrantedAtUtc`).
- A step of a machine run keeps the call stack of its node (`WorkflowExecutionStep.CallStackJson`), and `NodeStarted` and
  `NodeFinished` carry it as `NodeLogged` does (experimental).
- `IMachineRunStore.ListAsync` lists runs a page at a time, filtered by workflow, status, execution id and start, and
  `MachineRunRow` carries `UpdatedAt` and `RootVersionId` (experimental). The default of `ListAsync` throws
  `NotSupportedException`.

### Changed

- The Editor refuses to delete a workflow that has an unfinished machine run, as it does for an unfinished 1.x run. On
  PostgreSQL the delete locks the workflow's row first: a machine admission in flight, or a 1.x start whose state row is
  being written, commits first and is counted, and a later machine admission waits and is refused as
  `run_store_workflow_missing`. A 1.x start that meets the delete earlier or later than that still fails on the database
  (a foreign key, or a deadlock PostgreSQL resolves by ending one side), and no run is lost.

### Upgrading

- Apply the migration `WorkflowMachineRunHistoryReads` before a replica on this version serves. It adds a nullable
  `CallStackJson` column to `automation.execution_node_log`, a nullable `root_version_id` column to
  `automation.machine_runs` and two indexes on `automation.machine_runs`. A replica on 1.9.0 keeps working against the
  migrated schema. Nothing is backfilled.
- A host on a provider other than PostgreSQL scaffolds a migration for these columns and indexes from its own provider; see
  [Schema ownership](docs/operations/upgrading.md#schema-ownership).
- A deployment that turned TimescaleDB compression on for `automation.execution_node_log` may have the new column
  refused on the compressed hypertable; see the [TimescaleDB notes](docs/operations/upgrading.md#timescaledb) before
  applying the migration.
- A host with its own `IMachineRunStore`, or a decorator of one, implements or forwards `ListAsync`, and fills
  `MachineRunRow.UpdatedAt` and `RootVersionId`.
- A host that asks the scripting gate in `ResumeAsync` and `DeliverAsync` asks it in `BeforeSleepEndsAsync` too, and a
  host that wraps another `IMachineLeafHost` forwards the new method.

## [1.9.0] - 2026-12-22

The 1.x executor's behaviour is unchanged. The additions let a host outside the library drive machine runs itself.

### Added

- `WorkflowCompilationService.EnsureProgramAsync` answers a `CompiledWorkflowVersion`: the verdict and, exactly when it
  is valid, the compiled `WorkflowProgram` (experimental, `RWMACHINE001`).
- `WorkflowNodeValidationRequest.For` builds the request a host's node validator is asked with from a compiled version
  (experimental).
- `WorkflowStartRefusalEntries.For` builds the log entry of a validator finding, of a compilation diagnostic or of a
  compile that could not be answered, for a refused start (experimental).
- `WorkflowScriptingGate` and its two reasons are public (experimental), so a host that drives runs asks the gate the
  engine asks.
- `GetWorkflowExecutorOptions` on a service provider answers the `WorkflowGraphExecutorOptions` the engine composed by
  `AddWorkflowEngine` walks with, their `TimeProvider` the registered one or the system clock (experimental).
- `MachineWorkflowAudit.Granted` names each run a reconcile gave a place and the state it waited in (experimental).

### Changed

- `WorkflowExecutionLog.EndRefused` cuts its message to the 2000 characters the column holds.
- `MachineWorkflowAudit.StoodAside` carries a `Reason` (experimental).
- `MachineRunPromotion.Granted` is a list of `MachineRunGranted`, the row and the state it was granted from
  (experimental). An `IMachineRunStore` of a host's own reads that state under the lock it grants under.

### Upgrading

- Code that constructs `MachineWorkflowAudit.StoodAside`, reads `MachineRunPromotion.Granted` or switches over every
  `MachineWorkflowAudit` case is changed for the new shapes.

## [1.8.0] - 2026-12-21

The 1.x executor's behaviour is unchanged. A host that declares no `WaitBoundFrom`, and does not reference the machine
packages or the `RWMACHINE001` members, sees no difference beyond its stored verdicts being compiled again (see Changed).

### Added

- `MachineRunKernel` is `IDisposable`: the host disposes a kernel it discards, once its last `ActivateAsync` or `StepAsync`
  call has returned.
- `ReeveWorkflow.Machine.Kernel` (experimental, `RWMACHINE001`) is a host-neutral driver kernel for the machine. A
  `MachineRunKernel` runs one activation of one run over `IMachineRunStore`: `ActivateAsync` rebuilds it from the row,
  `StepAsync` decides, runs leaves and wakes, applies and commits, and every result tells the host what to do next; `Wake`,
  `Deliver`, `Cancel`, `BeginDebug`, `SetBreakpoints` and `Command` are signals that await nothing. A
  `MachineWorkflowKernel` reconciles one workflow's admitted and queued runs, lists the running ones each time so that a
  run whose activation was lost comes back, names the runs a restart supersedes for the host to cancel, and cancels a run
  that holds no place. A step that leaves a run (`Migrate`, `Stopped`, `Lost`) hands back the deliveries it did not apply, also the
  delivery for a park whose commit answer was lost, which makes the next step answer `Lost`, and
  an idle step says whether to keep the activation (also while a block is unavailable, so a collection never restarts the give-up); a pause is announced through `Announce` of the step that found it, and a pause abandoned at its orphan
  deadline is kept as a run cancel until a commit applies it, so a failed commit never lets the held node run. A wake
  armed through `IMachineWakeScheduler` is level-triggered: it stays armed and fires again every `RetryInterval` until the
  kernel replaces or clears it. The backstop is held while a delivery is queued or a cancel is pending, and a failure of the observer, the
  release or the disarm after a commit never interrupts the run: every result carries it in `Failures`, and `Lost` and
  `Stopped` also carry `CancelPending`, except that an `OperationCanceledException` from a post-commit duty while the host is stopping skips the remaining duties and answers `Stopped`, also after a commit that finished the run (the next activation answers `Ended`). `MachineRunAdmissions.AdmitAsync` stores a start, and the run's execution timeout counts from that admission, queued time
  included, unlike 1.x (`queued-time-counts-toward-the-run-deadline` in
  [machine.md](https://github.com/reeve-iot/reeve-workflow/blob/v1.10.0/docs/architecture/machine.md#intended-differences-from-the-1x-executor)). A host supplies five seams (`IMachineLeafHost`,
  `IMachineWakeScheduler`, `IMachineRunEligibility`, `IMachineProgramSource`, `IMachineRunObserver`). A run the kernel
  cannot go on with is ended by name, and a start that ends while it starts is refused as `machine_run_ends_at_start`. See
  [the driver kernel](docs/architecture/machine-drivers.md#the-driver-kernel).
- `MachineHistoryProjection.CloseWithFailure` (experimental, `RWMACHINE001`) closes the history of a run that a driver ends
  by name: the row ends failed with the failure's message, cut to 2000 characters. It refuses a run whose history is closed already as
  `machine_history_run_ended`.
- `MachineStartAdmission.AdmitArgumentsAsync` (experimental, `RWMACHINE001`) asks the host's
  `IWorkflowStartArgumentValidator` for a machine root start as the 1.x admission does: after the parameters and the
  trigger payload read without findings, once, about the host-typed arguments. The compilation options come from the
  leaf runner and the validator from the services the driver gives the runner. A driver calls it before
  `MachineLinker.LinkStartAsync` with the `WorkflowStartRequest` it gave `IWorkflowStartAdmission`; the validator's
  findings refuse as `WorkflowStartFindingsException`, a validator that throws or answers nothing as
  `WorkflowStartRefusedException` with `start-admission-faulted`, and a request that names another workflow, version or
  trigger as `ArgumentException`. `MachineCore.Start` is unchanged and asks no validator.
- The execute endpoint of `MapWorkflowApi` calls a host's `IWorkflowExecuteStarter` when one is registered, with the
  workflow, the authenticated caller, the input parameters and the request's `debugMode`, after the library's own body
  and catalog checks. It answers the exceptions the starter throws as it answers the engine's, and any other reaches
  the host's exception handling. When none is registered the endpoint runs on `IWorkflowEngine` as before. The seam is
  experimental (`RWMACHINE001`).
- `ReeveWorkflow.Machine` has a debugger API on `Decide` and `Apply`: `MachineDebugger` (`Begin`, `SetBreakpoints`,
  `Gate`, `Observe`, `Command`), `MachineDebugState`, `MachineDebugStatus`, `MachineDebugCommand`, `MachineDebugPause`,
  `MachineDebugSnapshot`, `MachineDebugOptions` and the closed results `MachineDebugGate` and `MachineDebugCommandResult`. The driver asks `Gate` about every action; a node that is a breakpoint, or that follows a
  `Step`, is held once per visit before it runs, not again for its own retries, and a node inside a called workflow is
  never held, as in 1.x. A container is held once; the nodes of its body are held again when its region restarts. Only
  the first attempt of a run is debugged. A held run keeps the run's and the regions' deadlines, and ends `Cancelled` on
  a `Kill`, which is the run's own cancel and answers `CancelRun`, or when no command comes within `OrphanTimeout` (300 seconds; a value outside 30 to 3600 seconds is refused
  where 1.x clamps it). A snapshot holds the outputs of the finished nodes, masked and cut as 1.x cuts a debug payload.
  The state lives in the driver's memory and is not persisted. There is no step into, no step over and no command that
  changes a value.
- `IWorkflowBlockFactory.WaitBoundFrom`, a default member that is null, and the compile rule `wait-bound-required`
  (`CompilationRules.WaitBoundRequired`). A host declares `WaitBoundFrom` on each wait block that waits for a trigger,
  a condition or a property, naming the `Int` or `Number` input that holds its timeout. A node of such a block is then
  refused with `wait-bound-required` when that input is fed by nothing, or by a configured or mapped number of zero or
  less. Set a timeout on the node; there is no upper limit. A save keeps the draft with the finding, and a publish, a
  rollback and a start refuse it. A bound fed by a wire or an expression is not checked at compile time; a run-time
  value of zero or less is the block's to refuse. A value that is not a literal of the input's type is left to
  `literal-port-value-invalid` alone. A block that declares no `WaitBoundFrom`, `WaitForDuration` included, is not
  checked.
- A `WaitBoundFrom` that names no input of the block, an input that is neither `Int` nor `Number`, or a name no
  configuration value can feed (`timeoutSeconds`, `retryCount`, `retryEnabled`, `retryBackoffSeconds`, or a name that
  starts with `__`) is refused when the catalogue is read, as `block-port-declaration-invalid`.
- The same declaration on the other surfaces: `BlockShape.WaitBoundFrom`, `WorkflowBlockTypeResponse.WaitBoundFrom`,
  `BlockTypeDescriptor.waitBoundFrom` in `@reeve-iot/workflow-core`, and `waitBoundFrom` on the generated client's block
  type. The editor shows the same finding. TypeScript code that builds catalogue responses by hand adds
  `waitBoundFrom: null` to each block.
- `MachineCalleeRunPolicies` (experimental, `RWMACHINE001`): `Find` and `Refuse` answer the callee run-policy refusal
  (`subworkflow-callee-run-policy`) from a stored definition without linking, with the new `MachineCalleeRunPolicyRefusal`.
  A host calls `Find` at save, as a finding, and `Refuse` at admission over the root definition and each pinned callee
  definition, before `MachineLinker.LinkStartAsync`, which refuses the same calls with the same message. `Refuse` names
  the first refusing site in definition order, which can differ from the node `LinkStartAsync` names when several calls
  refuse.
- `MachineHistoryProjection` (experimental, `RWMACHINE001`, like every history item below), `MachineHistoryResult`, `MachineHistoryCursor`, `MachineHistoryEnding`,
  `MachineHistoryOptions`, `MachineHistoryRules` and `MachineHistoryException` in `ReeveWorkflow.Machine`: the events of
  a commit become the rows of the 1.x history tables, one run row for every attempt, with the recording rules of the
  1.x executor. See [the history](docs/architecture/machine.md#the-history).
- `WorkflowHistoryWriter`, `WorkflowHistoryWriteRules` and `WorkflowHistoryWriteException` in
  `ReeveWorkflow.EntityFrameworkCore`: the writer stages a `WorkflowHistoryBatch` on the caller's context inside the
  caller's transaction, and refuses a batch whose rows belong to another run than the batch names
  (`history_writer_batch_inconsistent`), a context with no transaction (`history_writer_transaction_required`), a batch for a run that
  has no row (`history_writer_run_missing`) and a batch for a row that is no longer running
  (`history_writer_run_not_running`).
- `WorkflowHistoryBatch` and `WorkflowHistoryEnding` in `ReeveWorkflow.Core`, and these additive members of the history
  entities, each marked on the member: `WorkflowExecutionLog.OwnerUserId`, `StartChainJson`, `StartKind`,
  `MoveToAttempt` and an 11-argument constructor that takes the owner, the start chain and the start kind;
  `WorkflowExecutionStep.AttemptNumber` and a 15-argument constructor that takes it;
  `WorkflowExecutionLogEntry.AttemptNumber` and an 11-argument constructor that takes it. Every existing constructor and
  signature is kept.
- `IMachineRunStore` and `EfMachineRunStore` (experimental, `RWMACHINE001`, like every item below): the row each machine run
  keeps as its single source of truth and state machine. It admits a run, decides it against the workflow's budget (Single,
  Restart, Parallel and Queued, with their refusal reasons), promotes queued runs, commits every lifecycle change with
  the image, the history batch and the wait index in one transaction under an ETag (`revision`), cancels a run that holds
  no place, finds the runs waiting on a key and finds the unfinished runs that pin a workflow version. A transaction that changes places locks the workflow's budget row before
  its run rows, so the database serialises the budget across processes. Closed results `MachineRunDecision`,
  `MachineRunCommitResult` and `MachineRunCancellation`, `MachineRunPromotion`, and the contracts `MachineRunAdmission`,
  `MachineRunRow`, `MachineRunSnapshot`, `MachineRunHistory`, `MachineRunTarget`, `MachineRunCommit`,
  `MachineRunWaiter`, `MachineRunPin`, `MachineRunPinned`, `MachineRunState`, `MachineRunParkedKind`, `MachineRunOutcome` and `MachineRunRefusal` in
  `ReeveWorkflow.Core`. A refusal throws `MachineRunStoreException` with a code from `MachineRunStoreRules`
  (`run_store_run_exists`, `run_store_workflow_missing`, `run_store_transition_invalid`, `run_store_wait_keys_invalid`,
  `run_store_history_run_mismatch`, `run_store_opening_not_opened`, `run_store_pins_invalid`). `MachineRunAdmission` carries
  the versions the image pins as `PinnedVersions`; the store keeps them as rows while the run is unfinished, and
  `FindPinnedAsync` answers which unfinished runs pin given versions or any version of given workflows, and
  `WorkflowVersionRetentionService` keeps every candidate version it names. `AddWorkflows` registers the
  store with `TryAddSingleton`. See [the run store](docs/architecture/machine.md#the-run-store).
- The tables `automation.machine_runs`, `automation.machine_run_budgets`, `automation.machine_run_waits` and
  `automation.machine_run_pins`, from the migrations `WorkflowMachineRunStore` and `WorkflowMachineRunPins`.
- The execution-history retention sweep also deletes finished rows of `automation.machine_runs` older than
  `ExecutionHistory.RetentionDays`, never an unfinished one. The migration `WorkflowMachineRunRetention` adds the partial
  index it reads.
- `IWorkflowMetrics.RecordRunImageSize(long bytes)` (experimental), a default member that does nothing, so a host's own
  implementation keeps working without a change; `MeterWorkflowMetrics` records it as the histogram
  `workflow.run.image.size` in unit `By`, named by the new `WorkflowMetricsOptions.RunImageSize`. The store calls it for
  every image it writes.

### Changed

- Adding `wait-bound-required` moves `DependencyFingerprint.CompilerVersion`. Every stored verdict is compiled again when
  it is next read, and every dependency hash differs from the earlier release's, including for blocks that declare
  nothing new. `MachineFingerprint` includes the compiler version, so a machine run image parked before this release is
  refused with `run_image_program_mismatch` when it resumes.

### Upgrading

- The version retention sweep reads `automation.machine_run_pins` on every sweep, so a host on any provider needs the machine
  tables from its migrations even when it does not use the run store, and `AddWorkflowRetention` requires `AddWorkflows`. Move
  the retention leader to this version before machine runs are admitted: an older leader does not look at the pins.
- Before the serving replicas run a build that declares `WaitBoundFrom` on a block, check the workflows that use it with a
  build of the host that already declares it (a separate process or staging): nothing reports the rule without the
  declaration. Check the current versions and the versions parked runs pin separately, and set a timeout on each node
  that waits without one. A 1.x resume compiles only the run's own pinned version, so a parked run whose pinned version
  holds an unbounded wait of that block is abandoned at its next wake with `pinned_version_uncompilable`, whichever wait
  it is parked in. A root whose pinned callee version holds one does not fail at the resume: it fails later at the
  SubWorkflow node, when the child's start is refused because the child does not compile, and the node's error policy
  or a Try can catch that.
- Let parked machine runs finish, or accept that they are refused with `run_image_program_mismatch`, before moving
  to this release. See [Upgrading](docs/operations/upgrading.md#declaring-a-wait-bound).
- Apply the migration `WorkflowMachineRunHistory` before a replica on this version serves. It adds three nullable
  columns (`owner_user_id`, `start_chain`, `start_kind`) to `automation.workflow_execution_logs`, and an `AttemptNumber`
  column, not null and defaulting to 1, to `automation.execution_node_log` and
  `automation.workflow_execution_log_entries`. An older replica keeps writing against the migrated schema, and the new
  columns read as null and 1 for every row it wrote. The read API is unchanged.
- Apply the migrations `WorkflowMachineRunStore` and `WorkflowMachineRunPins` before a replica on this version serves. They
  only create the four new tables and their indexes; no existing table changes, and an older replica never reads them. A
  host that does not use the run store has four empty tables.
- Apply the migration `WorkflowMachineRunRetention` with them. The execution-history retention sweep now reads
  `automation.machine_runs` too, so a host on any provider that registers `AddWorkflowRetention` needs that table.
- A host on a provider other than PostgreSQL scaffolds a migration for these columns from its own provider; see
  [Schema ownership](docs/operations/upgrading.md#schema-ownership).
- A deployment that turned TimescaleDB compression on for `automation.execution_node_log` may have the new column
  refused on the compressed hypertable; see the [TimescaleDB notes](docs/operations/upgrading.md#timescaledb) before
  applying the migration.

## [1.7.2] - 2026-12-21

The 1.x executor's behaviour is unchanged. A host that does not reference the machine packages or the `RWMACHINE001`
members sees no difference.

### Fixed

- The engine path of `ReeveWorkflow.Machine.Testing` gives each run scope its own view of the run journal, as the
  Entity Framework journal gives each scope its own context: a scope reads the run as it was last saved, and a scope's
  change to a run it loaded or opened is visible to the others when that scope saves. A differential could end with the
  1.x side failed and the machine side succeeded when a waker pass read a called run after its status was set and before
  its answer was recorded; no host journal can show that state.

## [1.7.1] - 2026-12-21

The 1.x executor's behaviour is unchanged. A host that does not reference the machine packages or the `RWMACHINE001`
members sees no difference.

### Fixed

- `MachineCore.Start` admits a start through the `CompilationOptions` of the leaf runner that built the policy, as the
  1.x start does, and within `Start` before it applies the resilience refusals. A trigger payload key is read as the term the `trigger`
  namespace gives it (`id` and `firedAt` always have one when the host registers a one-segment `trigger` namespace), a
  key with no term is dropped, and the terms are stored with the image. A parameter that is missing, unknown or does not
  read as its type, and a payload value that does not read as its term, refuse the start with one
  `WorkflowStartFindingsException` holding the parameter findings first and the texts 1.x gives; the machine stores the
  values the check admitted. A namespace check that throws is a `WorkflowStartRefusedException` with
  `start-admission-faulted`. An empty payload with no trigger id gives no envelope, and a trigger id with no envelope
  gives one at the start instant. A host using only the public API could not start a machine run whose trigger carried
  a payload; it was refused as having no term. A leaf runner built without compilation options can read neither
  parameters nor a payload: a start of a workflow that declares parameters, or that carries arguments or a payload, is
  refused with `run_image_constant_not_canonical`, naming the remedy. A mismatched parameter, which was a
  `RunImageException`, is now the `WorkflowStartFindingsException` 1.x throws.
- The differential's engine path in `ReeveWorkflow.Machine.Testing` no longer refuses a start with an empty envelope and no
  trigger id, or a trigger id with no envelope; both are compared with the 1.x engine.

### Upgrading

- Build the leaf runner with the `CompilationOptions` the workflow is compiled with, as a program that calls another
  workflow already requires, and catch `WorkflowStartFindingsException` and `WorkflowStartRefusedException` from
  `MachineCore.Start`. Set `MachineCompiledWorkflow.Compilation`, and take the policy only from `PolicyFor`, not from the public `MachineBlockPolicy` constructor. A machine root start does not ask the host's `IWorkflowStartArgumentValidator`, which 1.x asks; the public API gives a driver no way to read the host-typed arguments, so this is a known gap.

## [1.7.0] - 2026-12-20

The 1.x executor's behaviour is unchanged. A host that does not reference the machine packages or the `RWMACHINE001`
members sees no difference.

### Added

- `MachineCompiledWorkflow.CompileAsync` and `CompileCallingAsync`, experimental (`RWMACHINE001`): they compile a workflow
  whose expressions read helper paths, checking them with `CompilationOptions.HelperResolver`. The synchronous `Compile`
  and `CompileCalling` still refuse such a graph.

### Fixed

- The 1.x waker of the differential's engine path in `ReeveWorkflow.Machine.Testing` reads the expression namespaces of the
  world's executor options, resolved over a scope of the world's services, as a host's waker does. A parked wait that reads
  a namespace used to be compared against a waker that could not see it.

### Upgrading

- Nothing to do.

## [1.6.0] - 2026-12-20

The 1.x executor's behaviour is unchanged. A host that does not reference the machine packages or the `RWMACHINE001`
members sees no difference.

### Added

- `ReeveWorkflow.Machine`, an experimental package (`RWMACHINE001`) that is not wired into execution: a compiled workflow
  as a flat program with a fingerprint, a run as a plain-JSON image (`reeve.run-image/1`), and the pure `Decide` and
  `Apply` functions with a leaf runner. It lowers conditionals, loops, `TryCatch` and calls to other workflows, and holds
  waits as data. See [the machine core](docs/architecture/machine.md).
- `IWorkflowLeafWaits` and the wait types of `ReeveWorkflow.Abstractions`, and `WorkflowBlockContext.StartChain`, all
  experimental (`RWMACHINE001`): the additive contract with which a block asks the run to wait for a trigger, a time or a
  recheck, without the suspension rows of the executor.
- [What a driver must provide](docs/architecture/machine-drivers.md): the responsibilities of whatever loops the core, with
  what the machine gives it for each.
- `ReeveWorkflow.Machine.Testing`, an experimental package (`RWMACHINE001`) for tests of the machine core, with no test
  framework: an in-memory reference driver, the cut-anywhere harness that resumes a run from every persisted boundary in a
  fresh process, and a recording block. See [testing the machine](docs/architecture/machine-testing.md).
- `MachineHarness.DifferentialAsync` compares a run with the 1.x executor, and since it runs the 1.x engine with its waker
  and resumer for a program that parks, calls another workflow or has deliveries, it compares parked and called runs as well.
  `MachineIntendedDifference` can name a call, and `MachineDifferentialReport` counts the child runs and the parks it
  compared.
- The differences of the machine from the 1.x executor are named and listed in
  [the machine core](https://github.com/reeve-iot/reeve-workflow/blob/v1.10.0/docs/architecture/machine.md#intended-differences-from-the-1x-executor).

### Changed

- StackExchange.Redis and CmdScale.EntityFrameworkCore.TimescaleDB take their latest patch versions.

### Upgrading

- A 1.x host has nothing to do.
- To use the machine, reference the machine packages and suppress `RWMACHINE001` in the files that use them.

## [1.5.0] - 2026-12-17

### Added

- `WorkflowRunCancelledException`, an `OperationCanceledException` that a run throws to its caller when something other
  than the caller cancelled it: its run-state row was cancelled in the store, or its workflow was torn down. It carries
  the workflow id and the run's state row id.
- `WorkflowRunTimedOutException`, an `OperationCanceledException` that a run throws to its caller when the workflow's
  own timeout stopped it. It carries the workflow id and the timeout in seconds.
- `WorkflowRunOwnershipLoss.Cancelled`, the reason a row read back as `Cancelled`. Such a row used to read as
  `StatusMoved`, which now means a row completed or failed by something else, or in another live status than the
  write required.

### Fixed

- `POST /api/workflows/{id}/execute` answered 500, and the host logged an error, for a run that was cancelled while a
  block ran and for a run the workflow's own timeout stopped. A run whose row is cancelled in the store now stops
  within one `RunHeartbeatInterval` (with the heartbeat on), ends cancelled with its row left as the canceller wrote
  it, and answers 499 while the request is still open. A run that timed out answers 200 with empty outputs, like a run
  whose node failed. The run's journal entry is no longer closed with `run_ownership_lost` for a cancelled row: the entry is left to
  whoever cancelled the row where the row names it, and closed as cancelled otherwise.
- A sleeping run whose row was cancelled in the store, and a run whose workflow was torn down, now throw
  `WorkflowRunCancelledException` instead of a plain `OperationCanceledException`.
- The workflow's own timeout, for a run and for a run resumed after a suspension, now follows the `TimeProvider` the host
  registers, as node timeouts and the run heartbeat already did. A host with a fake clock now drives it; without one
  it still counts real time.

### Upgrading

- A run whose own state row someone else cancelled now reaches its caller as `WorkflowRunCancelledException`, an
  `OperationCanceledException`, and no longer as `WorkflowRunOwnershipLostException`. A host that caught
  `WorkflowRunOwnershipLostException` to detect a cancel must catch the new type. A host that catches
  `OperationCanceledException` without a token filter and treats it as its own shutdown now also sees runs cancelled in
  the store, torn down, or timed out.
- `WorkflowRunOwnershipLoss.Cancelled` is a new enum member: a row read back as `Cancelled` no longer reads
  `StatusMoved`. A `switch` over the enum that is exhaustive must handle it, and a host that read `StatusMoved` for a
  cancelled row now reads `Cancelled`.
- A host that checks the exception types a run may throw against a fixed list must add
  `WorkflowRunCancelledException` and `WorkflowRunTimedOutException`.
- Whoever writes a run's row `Cancelled` closes the journal entry that row names
  (`WorkflowRunResumer.CloseEntryAsync`); the run leaves that entry open.
- A sub-workflow run that timed out or was cancelled elsewhere is a failure of the parent's `SubWorkflow` node: the
  parent's error policy for that node applies, and the parent fails like any run whose node failed unless the parent
  itself was cancelled.

## [1.4.0] - 2026-12-16

### Added

- An `ExpressionPreviewService` constructor that takes the `TimeProvider` a preview's `${now}` is read from, beside
  the time zone and its lookup.

### Changed

- `WorkflowRunner` runs an admitted workflow in internal steps instead of one method: the attempt loop, the graph walk,
  parking and the ending of each attempt. Nothing a run stores or does changes. A stored step stack trace names the
  new internal methods below `RunCoreAsync`.
- `WorkflowRunResumer` re-enters a run in internal steps instead of one method: reading the run back, checking the
  pinned version, taking the state row, and walking and ending the segment. Nothing a resume stores or does changes. A
  stored step stack trace names the new internal methods instead of `ResumeCoreAsync`.
- `WorkflowRunCoordinator` admits a Restart trigger, a resumed run and a queued trigger in internal steps: waiting for
  the permit and the cluster lock, checking the generations against the store and the local state, starting the run,
  and the watch that stops a Restart run for a newer trigger. Nothing a caller sees changes.
- `WorkflowSuspensionWaker` runs a pass, a retake of an abandoned take and the check of a parked condition in internal
  steps instead of single long methods. Nothing a pass reads, takes, resumes or logs changes.
- The ending decision (`WorkflowRunEnding.Decide`), the run-state row ending (`WorkflowRunEndings.EndRowAsync`), the
  checkpoint builder (`WorkflowRunCheckpoint.BuildCached`), the continuation frame writer, the trigger envelope
  reader, the wait outcome reader, the output size measure and the payload sanitiser run in smaller internal steps
  instead of one method each. Nothing a run stores or a caller sees changes.
- The sleep poll loop (`WorkflowSleepRunner`), the parking of a sleeping run's state row (`WorkflowDurableSleep`) and the
  recovery sweep's resume of a claimed run and its re-entry decision (`WorkflowRunRecoverySweep`) run in smaller
  internal steps instead of one method each. Nothing a run stores or a caller sees changes.
- Run admission (`WorkflowRunAdmission.AdmitAsync`), the inline sub-canvas call (`InlineSubCanvasExecutor`), the start
  argument check, the input mapping, the resumed wait output and the version data cache run in smaller internal steps
  instead of one method each. Nothing a run stores or a caller sees changes.
- `ReeveWorkflow.Abstractions` runs its longest methods in smaller internal steps: the port type parser reads a name
  with a scanner of its own (heads, the key of a `Map`, the nullable marks, the closing brackets), the registration
  records validate their name, CLR type, literal form, aliases, widening rows and allowed arguments one rule group at a
  time, capability claims are checked one claim at a time, and the closed-type JSON read and write, the literal grading,
  the repeated-member search and term equality each run per kind of value. Nothing a caller sees changes: the parse
  results, error positions and messages, canonical names, refusal messages and their order, and the public API are the
  same.
- `ReeveWorkflow.Core` runs its longest JSONPath and expression methods in smaller internal steps: the wildcard and
  slice selectors by direction and kind of value, the string literal of a JSONPath query character by character, the
  expression lexer's punctuation through a table of single characters and two helpers for the two-character operators,
  the path splitter of a variable reference by piece, index and separator, `ExpressionPreviewService.PreviewAsync` as
  one step per phase (host namespaces, syntax, local time zone, helper values, typing and evaluation), the read lookup
  per namespace kind, and the conversion of collections and maps. Nothing a caller sees changes: the same values, errors,
  positions and messages, and the same public API.
- The compiler's bind and node-check phases and the port type registry build their results in internal steps instead of
  one long method each: the reports on a node's port type sites, type arguments and resolved port names, the checks of
  its ports, required and typed configuration values, declared outputs and sub-canvases, and the registry's
  validation, name claims, declarations, argument checks and widening rows. Nothing a compilation or a registration
  produces changes: the diagnostics with their rule ids, messages and order, the refusals and the public API are the
  same.
- The port type lattice runs in internal steps instead of one long method each: the assignability check, the least
  upper bound of a set of terms, the conversion chosen for an accepted assignment, the binding of type parameters from
  evidence and literals, the canonical form of a term, the closed type of a term and the block declaration rules. Nothing
  a compilation produces changes: the types, conversions, diagnostics with their rule ids, messages and order, and the
  public API are the same.
- `ReeveWorkflow.Core` reads a stored document in smaller internal steps: the walk over the kind table checks one
  member, one value kind and one configuration entry at a time instead of in three long methods, the lexer scans one
  token and one escaped string through separate steps, and the number check reads the exponent and the digits
  separately. Nothing a read refuses, accepts or reports changes.
- `ReeveWorkflow.Core` compares two stored versions and rewrites stored workflow text in internal steps instead of long
  methods: the comparison reads each canvas's nodes and edges, orders dependent entries and describes the field table
  in separate steps, and the text splice keeps its reading and its edits in small collaborators. Nothing a comparison
  reports, and no byte a rewrite produces, changes.
- The lowering of a node's configuration values and edges, the draft analysis of a node, the helper-path reading of
  stored texts, the conversion error of a wired input, the compile service's memoised answer and the root-canvas start and
  reachability check and the sub-workflow reference check run in internal steps instead of one long method each. Nothing
  a compilation, an analysis or a run produces changes: the program, the diagnostics, the error messages and the public
  API are the same.
- The secret walk, the secret admission of a save, the debug session delete and state update, the editor's update, the
  TryCatch block and the HttpRequest block do their work in internal steps instead of one method each. Nothing a caller
  sees changes: the same entries are masked and protected, the same refusals carry the same messages, and the same rows
  are written in the same order. A stored step stack trace of a failed HttpRequest block names the new internal helper
  that raises the failure.
- The EF Core package validates the engine options, scans a canvas for import validation, scans the parked suspensions,
  issues a Restart generation and maps its JSON functions in internal steps instead of one method each. The same options
  are refused with the same messages, the same SQL is sent and the same rows are stored. A stored step stack trace
  names the new internal methods instead of the old ones.
- The grammar contract check in `tools/grammar` (`checkCoverage`), the `read-only-e2e` lint rule (client factory and import
  judging) and the Python port-type name generator (`parse`, `check`) are split into smaller named steps. Nothing a
  caller sees changes: same findings, same messages and same generated `contracts/port-type-names.tsv`.
- The port-type grammar reader (`parsePortTerm`), `portTermsEqual`, `termImplements`, `isLiteralOfTerm`, the registry's
  registration and canonical-term steps and the repeated-member scan (`findRepeatedMember`) are split into smaller named
  steps. Nothing a caller sees changes: same terms, same faults and positions, same answers and the same error messages.
- The stored-document reader in `@reeve-iot/workflow-core` reads in smaller named steps: the number digits, the string
  escapes, the value holder, and the object, key and port-list steps of the walk. Nothing a caller sees changes: same
  faults, locations and details, and the same port type sites in the same order.
- The editor's enum field check (`enumFieldFault`), node labels (`documentNodeLabels`), incoming variable listing
  (`computeIncomingVariables`), typed literal rewrite (`retypeNodeLiterals`), the loaded-document findings of
  `validateWorkflowFindings` and the edge mapping canonicalisation in the store are split into smaller named steps.
  Nothing a caller sees changes: same findings, labels, variables, rewrites and error messages.
- The editor's node validation (`validateNodes`) and branch output warnings (`validateBranchOutputs`) run as one named
  step per kind of finding and per wire instead of one long function each. Nothing a caller sees changes: the same
  findings, in the same order, with the same messages.
- `BlockNode` in `@reeve-iot/workflow-mui` derives the ports it draws in internal steps (the entry and exit anchors of
  the workflow and of a sub-canvas, a catalogued block type, a placeholder for an unknown one) and draws its ports,
  clip paths, header, flash ring, markers and sub-canvas buttons in internal components instead of one function. The
  rendered output and the props are unchanged.
- `NodeConfigPanel` in `@reeve-iot/workflow-mui` draws a configuration field with the control type of the shared
  `editorFieldType` rule and reads an expression body in a helper, instead of repeating both inline in its field
  renderer. What the panel draws and its props are unchanged.
- `MappingDialog` in `@reeve-iot/workflow-mui` draws each target input in internal row components (the label, the
  mapping type, the source selector with its projection control, and one editor per kind of literal) instead of one
  callback, and picks the literal editor kind from a form and from a port type in two steps. What the dialog draws and
  its props are unchanged.
- `PortValueEditor` in `@reeve-iot/workflow-mui` picks its control in internal steps (the connection note, the host's
  expression editor, the refused literal, the host's type editor, then a map, enum, boolean, number, no-literal or text
  control) instead of one conditional chain, and works out the text an expression mode writes in a helper instead of
  inside the mode handler. What the editor draws, writes and its props are unchanged.

### Fixed

- The mapping dialog shows a stored object literal of a port with no declared type as its JSON text instead of
  `[object Object]`, and saving without an edit keeps the object.
- The literal field in the mapping dialog keeps its focus and caret when the port's type changes from a text type to
  a JSON type while the user is typing.
- `${now}` and its fields read the walk's `TimeProvider` (`WorkflowEngineSettings.TimeProvider`,
  `WorkflowGraphExecutorOptions.TimeProvider`, the container's `TimeProvider` under `AddWorkflowEngine`) instead of the
  system clock, in a node's expression inputs and in the outputs of a resumed wait. A host whose clock is not the system
  clock, such as a test clock, used to see the clock it set in node deadlines and retry backoff but the real time in
  `${now}`.
- The library's expression preview service reads `${now}` from the container's `TimeProvider` too, through the new
  constructor. A context pinned with `SetContext` that was built without a `Now` reads the clock on each preview
  instead of the instant it was built at.

### Upgrading

No code changes for a host that registers the system clock or none. A host that registers another `TimeProvider` sees
that clock in `${now}` from this version on. A host that builds its own `ExpressionPreviewService` passes its clock to
the constructor that takes one; the other constructors keep the system clock.

## [1.3.5] - 2026-12-11

### Fixed

- An expression whose variable reference holds only spaces, such as `${ }`, is refused as `expression-syntax` with the
  message "empty variable reference", the way `${}` already was. The compiler used to accept it without a type or a
  diagnostic and then failed in its lowering phase with a `compilation-fault`, whatever the node or configuration key
  that held the expression.
- `ExpressionPreviewService` answers such an expression with the same `expression-syntax` error instead of "a value the
  expression reads has no term in this preview" without a rule id.

### Upgrading

No code changes. A saved workflow holding such an expression did not compile before and now reports the syntax error
on its node.

## [1.3.4] - 2026-12-10

`ReeveWorkflow.Core` binds a node's port types in a set of internal steps instead of one method of the compiler's
binding pass: input declarations, wires and projections, expressions, type parameters, passthrough, container bodies,
outputs and the checks on each site. Nothing a compilation produces changes: the bindings, the diagnostics with their
codes, messages, locations and order, the compiled program and the public API are the same.

### Upgrading

No code changes.

## [1.3.3] - 2026-12-10

`ReeveWorkflow.Core` runs the graph walk of `WorkflowGraphExecutor` as a set of internal steps: entering a node,
binding its inputs, the run-state write before the block, running the block, the error policies and parking. Nothing
a run does or records changes: the order of nodes, log entries, steps and observer notifications, the stored run state
and checkpoints, the error and cancellation behaviour and the public API are the same. The stack trace a failed or
skipped step stores names the new internal methods where it named `WalkAsync`.

### Upgrading

No code changes.

## [1.3.2] - 2026-12-10

Static-analysis clean-up of the TypeScript, Python and C# code against the SonarQube Cloud **Sonar way comprehensive**
profile. No stored data or wire format changes, and no public member is added, removed or renamed. The visible
differences are listed below.

### Fixed

- `@reeve-iot/workflow-client` refuses a path or query argument that is not a string, a number, a boolean or a bigint
  with a `TypeError` naming the operation and the argument, instead of sending `[object Object]`. The generated
  argument types never allowed one.
- `@reeve-iot/workflow-mui` writes a stored object or array into a literal field, a mapping field and an expression
  prefix as its JSON text, where it wrote `[object Object]`. The workflow canvas `svg` carries the accessible name
  "Workflow canvas".
- `@reeve-iot/workflow-adapters` throws a `TypeError`, not a bare `Error`, for a workflow whose draft has no draft
  version number.
- `ReeveWorkflow.Core`: `WorkflowStartFindingsException.Diagnostics`, `PortTypeWideningTable.Constructors` and
  `PortTypeWideningTable.KnownTypes` are computed once instead of on every read. A failure to close the journal entry
  of a run whose resume was refused is logged as a warning instead of being dropped.

### Upgrading

No code changes.

## [1.3.1] - 2026-12-09

Uses Reeve.EntityFrameworkCore.AdvisoryLocks 1.1.1.

The static-analysis clean-up against the SonarQube Cloud **Sonar way comprehensive** profile changes neither behaviour
nor public API, with one exception in a refusal message's parameter name, listed below.

### Fixed

- The `ArgumentOutOfRangeException` that the `WorkflowEngine` constructor throws for a `CoordinatorIdleTimeout` under
  one second names the parameter `settings`, which it is, instead of the setting.

### Upgrading

No code changes.

## [1.3.0] - 2026-12-09

NativeAOT readiness for the NuGet packages. Public API changes are additive; nothing stored or sent over the wire
changes. The behaviour changes below matter to a host that publishes trimmed or with NativeAOT, or that relies on the
two narrower rules listed.

### Added

- **NativeAOT.** Every NuGet package sets `IsAotCompatible`. The engine, the compiler, the standard blocks, the
  ASP.NET Core endpoints, `ReeveWorkflow.Npgsql` and `ReeveWorkflow.Redis` run in a NativeAOT process; the EF Core
  persistence, and with it the Editor, History and Debug packages, still needs dynamic code. See
  [docs/operations/native-aot.md](docs/operations/native-aot.md).
- `WorkflowTypeRecord.For<T>(name)` and `WorkflowTypeConstructorRecord.For<TErasure>(name)` build the record for a
  value type so that its collection, map and nullable forms need no code generated at run time.
- The library's own types are serialized through source-generated `System.Text.Json` contexts. Stored documents are
  written byte for byte as before.
- The ASP.NET Core and Editor endpoints are compiled by the Request Delegate Generator.

### Behaviour changes

- `AddWorkflows`, the `WorkflowDbContext` constructor and `WorkflowDesignTimeDbContextFactory` carry
  `[RequiresUnreferencedCode]` and `[RequiresDynamicCode]`. A host that publishes trimmed or with NativeAOT gets a
  warning at those calls; a JIT host sees nothing.
- `EnsureWorkflowsDatabaseAsync` (any mode but `None`), `IWorkflowSchemaMigrator.MigrateAsync` and the compilation
  sweep's schema check throw `WorkflowDatabaseNotReadyException` in a process without dynamic code. Apply the
  migrations from a JIT process.
- In a NativeAOT process a value-type port-type record built with the constructor is refused as
  `port-type-registration-invalid`; build it with `For<T>`. A JIT process accepts both.
- The endpoints read and write JSON with the host's `Microsoft.AspNetCore.Http.Json.JsonOptions` plus the library's
  own metadata, so they answer when the host's resolver knows none of the library's types. They used to require
  reflection for those types.
- `WorkflowGraphHelpers.JsonOptions` is read-only. Configure a copy (`new JsonSerializerOptions(JsonOptions)`)
  instead of changing it.
- Where the library does not know a value's port type, it recognises a map only as a map it built, an
  `IReadOnlyDictionary<string, object?>`, an `IDictionary<string, object?>` or a non-generic `IDictionary` with
  string keys. `Dictionary<,>`, `ReadOnlyDictionary<,>` and the immutable and frozen dictionaries all qualify; a host
  class that implements only `IReadOnlyDictionary<string, T>` is no longer read as a map in those places. Where the
  port type is known, nothing changes.
- `StandardWorkflowBlockOptions.Override<TFactory>` declares that it needs the factory's public constructors
  (`DynamicallyAccessedMembers`). A caller with a concrete type argument is unaffected.

### Changed

- The warning the waker logs for a parked kind its `Kinds` leave out no longer repeats the kind name: "A parked Sleep
  is waiting, and this waker's Kinds leave it out ...".
- `WorkflowRunCoordinator` throws the `ArgumentOutOfRangeException` for a non-positive `maxConcurrentRuns` or a
  negative `maxQueuedRuns` through the framework's `ThrowIf` helpers; the parameter name is unchanged and the message
  now carries the rejected value.
- Added the missing `<param>` documentation on `IWorkflowEngine.ExecuteAsync`, `BlockShape.FromPlugin`,
  `WorkflowTypeVocabulary.Implements`, `WorkflowRunRecoverySweep`, `WorkflowSuspensionWaker` and
  `WorkflowVersionManifestBuilder.BuildAsync`, and qualified the ambiguous `cref` attributes.

### Upgrading

- A JIT host: no code changes. If it changes `WorkflowGraphHelpers.JsonOptions`, configure a copy instead. If it hands
  the library a map class that implements only `IReadOnlyDictionary<string, T>`, hand over a `Dictionary<string, T>`
  (or another dictionary listed above) instead.
- A host published with NativeAOT or trimming: build value-type port-type records with `For<T>`, give every host port
  type a `JsonTypeInfo`, add the host's own source-generated context to the HTTP JSON options, and keep the EF Core
  persistence (`AddWorkflows`, migrations, the Editor, History and Debug) in a JIT process. See
  [docs/operations/native-aot.md](docs/operations/native-aot.md).

## [1.2.0] - 2026-11-30

Uses Reeve.EntityFrameworkCore.AdvisoryLocks 1.1.0.

Security fixes from an audit of the .NET packages. Public API changes are additive and source-compatible (new
overloads, new types and default interface methods); several defaults are stricter, listed under **Behaviour changes**.

### Security

- **Scripting gate on resume.** The `workflow.scripting` capability was checked only when a run was admitted. A run
  parked on a wait or sleep, or re-entered by the recovery sweep, ran its script blocks even after its owner lost the
  capability. `WorkflowRunResumer` (`ResumeFromSuspensionAsync` and `ReenterFromCheckpointAsync`) now asks the same
  gate before any block of the pinned version runs again. A refused run ends `Failed` with the new abandonment reason
  `scripting_denied` (`WorkflowAbandonmentReasons.ScriptingDenied`) and a `scripting.denied` audit. A sub-workflow
  run that parks is its own run, so it is judged for its own workflow's owner when it wakes.
- **Unbounded values (DoS).** A user who may edit workflows could chain Expression nodes or a loop to build a value
  until the host ran out of memory.
  - `+` on two strings and `toJsonText` now fail with the run-time category `too-large` past
    `ExpressionLimits.MaxStringLength` (4 Mi UTF-16 code units). `contracts/expression-functions.json` lists the new
    failure.
  - The executor enforces a hard per-node output cap, `MaxNodeOutputBytes` (16 MiB by default; on
    `WorkflowEngineOptions`, `WorkflowEngineSettings` and `WorkflowGraphExecutorOptions`). A node past it fails with
    the new error code `block-output-too-large` (`WorkflowErrorCodes.BlockOutputTooLarge`,
    `WorkflowNodeOutputTooLargeException`). `MaxPayloadValueBytes` still only trims what a trace records.
  - `WhileLoop`, `ForLoop`, `IterateOver` and `Filter` check the run's cancellation between passes.
- **Expression length.** `ExpressionLimits.MaxExpressionLength` (4 096 characters) was enforced only by the preview
  endpoint. `ExpressionParser.Parse` now refuses longer text before lexing it, so draft analysis, save, publish,
  compile, runs and the parse cache all apply the limit. The global parse cache is also bounded by the total
  characters it holds (2 Mi), not only by its 4 096 entries.
- **Sub-workflow callees of other users.** Draft analysis, import validation, version compiles and run manifests
  resolved a `SubWorkflow` callee by id alone. Anyone who knew a workflow's id could learn that it exists and read
  its parameter names and types.
  - New `IWorkflowAuthorization.MayReferenceWorkflowAsync(principalId, workflow)`, a default interface method that
    allows only the principal's own workflows. A callee that the owner may not reference is handled exactly like one
    that does not exist.
  - New overloads `WorkflowCompilationService.AnalyzeAsync(Guid requestingOwnerId, …)` and
    `CheckAsync(Guid requestingOwnerId, …)`, and `IWorkflowCatalog.ValidateWorkflowImportAsync(Guid userId, …)` (a
    default interface method). The editor's draft analysis and the import-validation endpoint use them.
    `EnsureAsync` judges callees for the owner of the version's own workflow. Admission leaves a foreign callee out of
    the run's pinned manifest.
  - `SubWorkflowBlock.AuthorizeAsync` now refuses a foreign callee by default with `WorkflowNotFoundException`, using
    the run scope's `IWorkflowAuthorization`. It stays `protected virtual`.
- **Debug sessions.** `IWorkflowDebugSessionService` looked sessions up by id alone for every operation except
  `CreateAsync`.
  - New `IWorkflowDebugSessionService.ForOwner(ownerUserId)` (a default interface method; also on
    `WorkflowDebugSessionService`) returns a `WorkflowOwnedDebugSessions` view. In that view, a session another user
    owns answers as not found and nothing is done to it.
  - `BindToExecutionAsync` refuses a run of another workflow than the one the session was created for.
- **Secrets across block types.** `***` preservation, and keeping a stored protected value that is sent back, now
  match on the node's block type as well as its place. Changing a node's block type can no longer carry a stored
  secret into a different block. Such a save is refused with `secret-value-unmatched`.
- **`HttpRequest` egress.** No behaviour change. The XML docs of `HttpRequestBlock` / `ResolveHttpClient` and the
  operations guide now state that the default client follows redirects and makes no connect-time address check, and
  explain how a host overrides `ResolveHttpClient` to enforce its egress policy.
- **CI supply chain.**
  - Every action in `.github/workflows` is pinned to a full commit SHA with a version comment, and Renovate extends
    `helpers:pinGitHubActionDigests`.
  - `npm ci` and `npm install` run with `--ignore-scripts`.
  - The release workflow is split into build jobs (install, build, test, pack, upload artifacts) and publish jobs
    (`npm-publish`, `nuget-publish`). Only the publish jobs have `id-token: write` and an `environment` (`npm`,
    `nuget`), and they run no dependency code.

### Behaviour changes

Read these before upgrading. None removes a public member, but each can change what an existing host observes.

- **Sub-workflows of another owner are refused by default.** A host where one user's workflow legitimately calls
  another user's workflow (administrators, shared libraries) must implement
  `IWorkflowAuthorization.MayReferenceWorkflowAsync`. Otherwise those runs are refused at admission because the callee
  is not in the pinned manifest. That host may also need to override `SubWorkflowBlock.AuthorizeAsync` if it relied on
  the old permissive default.
- **Long expressions are refused.** A stored workflow with an expression longer than 4 096 characters no longer
  compiles (`expression-syntax`), so its runs are refused until it is edited. The preview endpoint always refused
  such text.
- **Large values fail.** A string expression that would produce more than 4 Mi characters fails with `too-large`, and
  a node whose outputs exceed 16 MiB fails with `block-output-too-large`. Raise `MaxNodeOutputBytes` if your blocks
  return larger values.
- Stored compilation verdicts are recomputed once after the upgrade, because the expression signatures (part of the
  dependency fingerprint) changed.
- A `scripting.denied` audit now carries `WorkflowId` and `WorkflowVersionId` in its data. At resume its subject is
  the execution id.
- A save that changes a node's block type while it keeps `***` for a secret entry is refused with
  `secret-value-unmatched`. Send the value again.
- `IWorkflowDebugSessionService.BindToExecutionAsync` throws `InvalidOperationException` for a run of another
  workflow.
- Run admission and stored-version compiles read the callee's (and the caller's) `Workflow` row once more to judge
  ownership.

### Upgrading

- Reeve: route the debug controller and hub through `ForOwner(userId)`, or keep the checks it already has. Make sure
  its `IWorkflowAuthorization` answers `MayReferenceWorkflowAsync` the way its own `SubWorkflowBlock` override does.
- Hosts that publish packages from a fork of this repository: create the `npm` and `nuget` environments in the
  repository settings, add protection rules if you want them, and, if trusted publishing on npm or NuGet is bound to
  an environment, bind it to these names.

## [1.1.2] - 2026-11-29

### Fixed

- `@reeve-iot/workflow-client` strips the trailing slashes of `baseUrl` in one pass. The regular expression it used
  took quadratic time on a base URL with a long run of slashes.
- `templateOf` strips route constraints with a pattern that stays linear on a path with many unclosed `{name:`
  constraints.

### Upgrading

No code changes.

## [1.1.1] - 2026-11-28

### Fixed

- `BlockNode` no longer cuts a port label at the node edge. A label that does not fit its share of the row is drawn as
  the port name without its type, and a name that still does not fit ends in an ellipsis, followed by the required
  mark of a required input. The whole label, type included, stays in the label's hover title.

### Upgrading

No code changes. A test that read a port's type from the drawn label text reads it from the label's `<title>`
instead.

## [1.1.0] - 2026-11-26

### Breaking changes

This release removes what was left of the document forms and SDK shapes from before 1.0.0. Public members that a
1.0.0 host or plugin may use are removed. A host or plugin that calls a removed member, or implements one of the debug
interfaces below, must be rebuilt against this release.

- Stored documents: the reader reports a canvas `connections` key, a node `config` key and `sourceOutput` inside a
  mapping as `stored-key-unknown`; 1.0.0 reported them as `definition-unreadable`. Rule `L6` is gone from the reader
  and from `StoredDocumentRule`, in C# and TypeScript; `path-not-migrated` left `MESSAGE_ONLY_VALIDATION_CODES` and
  `LIBRARY_VALIDATION_CODES`. Array-form `mappings` are still refused under `L7`, but the detail changed from
  "array-form mappings must be migrated to the object form" to "an array where an object is required".
- Stored documents: `JsonSerializer` and `WorkflowDefinitionParse` no longer bind `connections` or `config` onto
  `WorkflowDefinition`; a document that uses them deserialises with no edges and no configuration.
  `WorkflowGraphHelpers.ReadMappings` reads `type`, `literalValue` and `sourceOutputName` by their exact spelling, reads
  no mappings from an array, and no longer falls back to `sourceOutput`. In `@reeve-iot/workflow-core`,
  `VariableMapping` loses `sourceOutput`, `readMapping` reads `sourceOutputName` alone, and `updateEdgeMappings`
  refuses a `sourceOutput` key as unlisted and refuses an array.
- Compiler: rule `path-not-migrated` and the constant `CompilationRules.PathNotMigrated` are gone. A `Path`
  configuration key on a `ParseJson` node is no longer refused; a wire into `Path` is refused as `wire-port-unknown`.
- Port types: the hint that rewrote an old concatenated spelling (`CollectionFoo`) is gone. `CollectionFoo` and a
  bare `Collection` both hint `write Collection<T> with the type of its elements`. `Any` and `Float` are refused as
  reserved names, with "reserved" in place of "retired" in the message.
- `ReeveWorkflow.Abstractions`: `TriggerContext` loses `FireAsync(CancellationToken)`,
  `FireAsync(string?, CancellationToken)` and the two constructors that fed them; the payload constructor stays.
- `ReeveWorkflow.Core` and `ReeveWorkflow.Debug`: `IWorkflowDebugHook.KillToken`,
  `IWorkflowDebugSessions.ReleaseHookAsync`, `IWorkflowDebugNotifier.NotifyCompletedAsync` and
  `IWorkflowDebugSessionService.EndSessionForExecutionAsync` have no default body; an implementation must provide
  them. `IWorkflowDebugSessions.ReleaseHook` is removed; `ReleaseHookAsync` drops the hook as well.
- `ReeveWorkflow.Core`: `WorkflowDefinition` no longer implements `IJsonOnDeserialized`.

### Upgrading

- A store that holds documents in the forms 1.0.0 already refused needs them rewritten. In
  `automation.workflow_versions` (`definition_json`, including every `subCanvases` canvas, and both parameter
  lists), apply these rewrites:
  - `connections` becomes `edges`, and `config` becomes `configuration`.
  - Each array entry `{"sourceOutput": s, "targetInput": t}` of `mappings` becomes the member
    `"t": {"type": "direct", "sourceOutputName": s}` of an object; entries with a blank source or target are dropped.
  - `CollectionFoo` becomes `Collection<Foo>`, and `CollectionCollectionFoo` becomes `Collection<Collection<Foo>>`.
  - On a `ParseJson` node, drop `Path` and read `Value` through a projection.
- Rebuild hosts and plugins that call the removed `TriggerContext` or `IWorkflowDebugSessions` members, and give the
  four debug members above their own bodies.

### Fixed

- `ReeveWorkflow.Debug`: `OrphanedSessionTimeoutSeconds` is held to 30 to 3 600 seconds, the range its validation
  attribute states, and the orphan timeout runs on the configured `TimeProvider`.
- `ReeveWorkflow.Editor`: a workflow's `Mode` and `OverflowBehavior` are read by name only, in any case; a number
  such as `"7"` is refused like any other unknown value.
- `ReeveWorkflow.EntityFrameworkCore.PostgreSql`: the package ships only the library, without a `runtimeconfig.json`.
- npm packages ship without source maps, which pointed at sources the packages do not contain.

### Changed

- NuGet packages carry the README, package tags and symbol packages (`.snupkg`) with Source Link.
- `ReeveWorkflow.Npgsql` depends on `Reeve.EntityFrameworkCore.AdvisoryLocks` 1.0.1.
- Each npm package links to its own README as its homepage.
- `examples/dispatch-host` mounts the expression API at `api/expressions`, the path `@reeve-iot/workflow-client`
  calls.
- Documentation: corrected the READMEs, the operations guides and the validation reference against the code, added
  the per-workflow concurrency settings, the HTTP status codes and the recovery audit events, and rewrote the
  port-type reference.

## 1.0.0 - 2026-11-25

First release. The NuGet packages target `net11.0`. React 18 or 19 is a peer dependency of `core`, `mui` and
`adapters`; `client` has no peer dependencies.

### Added

npm packages:

- `@reeve-iot/workflow-core`: the headless graph model (nodes, edges, ports, mappings, sub-canvases), the open port-type
  registry (`createPortTypeRegistry`, aliases, widening, `Collection<T>`, `Map<String,V>`, nullable types), the
  editor store, validation with host-supplied rules, and the stored-document reader. No design system and no fetching.
- `@reeve-iot/workflow-mui`: Material UI canvas, block nodes, palette, port tables, mapping and parameter dialogs and
  configuration panel over `core`; re-exports `core`.
- `@reeve-iot/workflow-client`: typed calls to a `ReeveWorkflow.AspNetCore` and `ReeveWorkflow.Editor` server, generated
  from the surface the server publishes.
- `@reeve-iot/workflow-adapters`: the seams `core` declares (port-type vocabulary, block catalogue, workflow
  documents and picker options, workflow references, draft analysis), implemented over `client`. They read from the
  server; nothing here saves.

NuGet packages:

- `ReeveWorkflow.Abstractions`: the block SDK, the whole dependency closure for a block author.
- `ReeveWorkflow.Core`: the compiler and its persisted verdicts, the expression language, the graph walk, admission
  with per-workflow concurrency modes (`Single`, `Parallel(n)`, `Queued`, `Restart`), checkpoints and crash recovery,
  durable sleeps and parked waits with a waker, and the resilience policies (timeout, retry).
- `ReeveWorkflow.DependencyInjection`: the builder an add-on hangs its own `AddX()` on.
- `ReeveWorkflow.EntityFrameworkCore` and `ReeveWorkflow.EntityFrameworkCore.PostgreSql`: the `DbContext`, the stores,
  `AddWorkflows` and `AddWorkflowEngine`, and the PostgreSQL schema (migrations, history table, TimescaleDB
  hypertable for execution steps) with `AddPostgreSqlSchema()` and `IWorkflowSchemaMigrator`.
- `ReeveWorkflow.AspNetCore` and `ReeveWorkflow.Editor`: the executor's HTTP surface (read, run, blocks, expressions)
  and the write side (create, update, delete, version, draft, publish, roll back, port-type vocabulary, draft
  analysis). Every mapped group states its authorization, and workflows are private to their owner.
- `ReeveWorkflow.History` and `ReeveWorkflow.Debug`: scheduled sweeping of run history and superseded versions;
  breakpoints, stepping and state snapshots over a running graph.
- `ReeveWorkflow.Blocks`: twenty-three opt-in standard blocks (branches, loops, Try/Catch, conversions, arithmetic,
  JSON, HTTP request, sub-workflow, waits), each replaceable by id.
- `ReeveWorkflow.Redis` and `ReeveWorkflow.Npgsql`: cluster seams over Redis (run-slot budget, fire de-duplication,
  signal transport) and over PostgreSQL advisory locks (run lock and leader gate). A host that declares peers must
  fill every cluster seam.

Across both halves:

- A compilation sweep lists every current workflow version that does not compile under the running catalogue.
- Contract files under `contracts/` pin the validation, port-type, expression and stored-document rules that the C#
  compiler and the TypeScript editor must agree on.
- `examples/dispatch-host` is a complete .NET host, tested as several replicas against real PostgreSQL and Redis.

[Unreleased]: https://github.com/reeve-iot/reeve-workflow/compare/v4.0.0...HEAD
[4.0.0]: https://github.com/reeve-iot/reeve-workflow/releases/tag/v4.0.0
[3.2.0]: https://github.com/reeve-iot/reeve-workflow/releases/tag/v3.2.0
[3.1.0]: https://github.com/reeve-iot/reeve-workflow/releases/tag/v3.1.0
[3.0.0]: https://github.com/reeve-iot/reeve-workflow/releases/tag/v3.0.0
[2.1.1]: https://github.com/reeve-iot/reeve-workflow/releases/tag/v2.1.1
[2.1.0]: https://github.com/reeve-iot/reeve-workflow/releases/tag/v2.1.0
[2.0.0]: https://github.com/reeve-iot/reeve-workflow/releases/tag/v2.0.0
[1.10.0]: https://github.com/reeve-iot/reeve-workflow/releases/tag/v1.10.0
[1.9.0]: https://github.com/reeve-iot/reeve-workflow/releases/tag/v1.9.0
[1.8.0]: https://github.com/reeve-iot/reeve-workflow/releases/tag/v1.8.0
[1.7.2]: https://github.com/reeve-iot/reeve-workflow/releases/tag/v1.7.2
[1.7.1]: https://github.com/reeve-iot/reeve-workflow/releases/tag/v1.7.1
[1.7.0]: https://github.com/reeve-iot/reeve-workflow/releases/tag/v1.7.0
[1.6.0]: https://github.com/reeve-iot/reeve-workflow/releases/tag/v1.6.0
[1.5.0]: https://github.com/reeve-iot/reeve-workflow/releases/tag/v1.5.0
[1.4.0]: https://github.com/reeve-iot/reeve-workflow/releases/tag/v1.4.0
[1.3.5]: https://github.com/reeve-iot/reeve-workflow/releases/tag/v1.3.5
[1.3.4]: https://github.com/reeve-iot/reeve-workflow/releases/tag/v1.3.4
[1.3.3]: https://github.com/reeve-iot/reeve-workflow/releases/tag/v1.3.3
[1.3.2]: https://github.com/reeve-iot/reeve-workflow/releases/tag/v1.3.2
[1.3.1]: https://github.com/reeve-iot/reeve-workflow/releases/tag/v1.3.1
[1.3.0]: https://github.com/reeve-iot/reeve-workflow/releases/tag/v1.3.0
[1.2.0]: https://github.com/reeve-iot/reeve-workflow/releases/tag/v1.2.0
[1.1.2]: https://github.com/reeve-iot/reeve-workflow/releases/tag/v1.1.2
[1.1.1]: https://github.com/reeve-iot/reeve-workflow/releases/tag/v1.1.1
[1.1.0]: https://github.com/reeve-iot/reeve-workflow/releases/tag/v1.1.0
