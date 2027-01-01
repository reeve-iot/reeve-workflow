# What a driver must provide

The [machine core](machine.md) is a pure step function over a run image. It never waits, persists, owns a run or reads
a clock. A **driver** supplies all of that. This page lists what a driver has to do, row by row, and what the machine
gives it to do so.

A driver is a loop. It reads the run's image, calls `MachineCore.Decide` with the time and acts on the answer: it runs
the leaf an `InvokeLeaf` names, holds a `Wait` until its wake time, asks the leaf runner to resume a `ResumeLeaf`, passes
an `Advance` input to `Apply`, and stops on `Finished`. After every `Apply` it persists the image, because the machine
guarantees that the image it returns is settled and can be resumed from. Between those steps it waits for events the
machine cannot see: deliveries, a stop, a cancel.

| Responsibility | Contract the driver honours | What the machine provides |
|---|---|---|
| One clock | Start, Decide and Apply take their `now` from the runner's `TimeProvider`. | The runner requires one; `machine_wake_asked_outside_the_wait`. |
| Persist before a leaf | Apply `LeafStarted`, persist with `IMachineRunStore.CommitAsync` (the image, the history and the wait index in one transaction), then `InvokeLeaf`. The start may persist it for the first leaf when that leaf may run again after a crash (`MachineRunAdmissions.Of` with the program and the policy). | `Pending` is started; `SerializedRunImage`; [the run store](machine.md#the-run-store). |
| Persist before acknowledging a delivery | `DeliverAsync`, apply, persist, then acknowledge. The kernel applies and commits a delivery before it takes it off its queue; the host acknowledges once `Deliver` answered `Noted` or `StartStepping`, or sends the event again when a step hands back `Undelivered`. A delivery that only the kernel's memory held when the process died is a missed event, which the host accepts. | A settled image after every applied input. |
| Ownership and exclusivity | One writer per run: commit with the revision read; a `Conflict` means another writer moved the run, so read it again. The kernel commits with the revision it read and answers `Lost` on a `Conflict` or a `Missing`; the host deactivates the run, and sends the `Undelivered` deliveries to whoever owns it now. | The row's `revision` as the ETag in `IMachineRunStore.CommitAsync`; the core assumes one writer. |
| Image size, park payload cap | None required: the size is a metric to watch, not a cap. The observed inputs of a waiting leaf count in it. | `SerializedRunImage.SizeInBytes`; the store records every image written as `IWorkflowMetrics.RecordRunImageSize`; neither sets a cap. |
| Loop image size | Store frames segmented or append-only. | Frames as data; no delta API, so the driver diffs images. |
| Recovery, graceful stop | Resume a run whose `Pending` is started; let a running non-idempotent leaf finish. The kernel answers `Stopped` when the host's stop token is cancelled and leaves a leaf in flight started, so the next activation meets the pending-leaf rule; the host decides whether to wait for a running leaf before it cancels the token. | `InvokeLeaf.Recovery`; `block_not_idempotent_during_recovery`. |
| Linking again at resume | `LinkResumeAsync` from the pinned versions; the callee store keeps every pinned version loadable while a run pins it. | A resume link asks no gate. |
| A changed program | End a run refused with `run_image_program_mismatch` by name. The kernel does so at `ActivateAsync`; the host reads `Ended`. | A fingerprint over the versions with their definitions and dependency hashes, the owners, the block shapes and the lowering. The dependency hash covers the compiler version, the type vocabulary, the expression namespaces, the ports resolved outside the graph and the checked types of the helpers the expressions read. |
| Link gate, run-policy refusal | Gate every start; refuse `subworkflow-callee-run-policy` at save and at admission. | `ILinkGate`; `MachineCalleeRunPolicies.Find` for save and `Refuse` for admission, which need no linking, and `LinkStartAsync` refuses the same calls with the same message. |
| Start-argument validator | Before `LinkStartAsync`, call `MachineStartAdmission.AdmitArgumentsAsync` with the leaf runner, the root, the start, the same `WorkflowStartRequest` given to `IWorkflowStartAdmission` and the services given to the runner's `RunAsync`; the validator is asked after the argument check passes, about the host-typed arguments. A request that names another workflow, version or trigger is an `ArgumentException`. | The call reads the arguments and the payload as `Start` does, resolves the validator from the services, refuses with `start-arguments-invalid` or `start-admission-faulted`, and passes the caller's cancellation on; `Start` asks no validator. |
| Mode budget | Call `StartAsync` for a start, `PromoteAsync` whenever a commit answers `PlaceReleased`, and cancel the runs a `RestartPending` decision names in `Superseding` through `Cancel`. A parked trigger or recheck releases its place and takes one back at the wake; a parked sleep keeps it. `MachineWorkflowKernel` makes these calls: the host calls `StartAsync` for a new start, `ReleasedAsync` for a result that says `PromoteWorkflow` and `TickAsync` from the periodic backstop, sends Run to every row in `Run`, and forwards every id in `Cancel` to that run's kernel. | The store decides every place and the queue under a lock on the workflow's budget row ([the run store](machine.md#the-run-store)); `Wait` of kind `Leaf`, `NodeWaiting`, `NodeWoke`, `Cancel`. |
| Waking | One wake per `Wait`; subscribe to its `Keys`; a `ResumeLeaf` goes to `ResumeAsync`, a delivery to `DeliverAsync` (a `null` answer to a recheck or a delivery changes nothing; pass `Decide` the instant the last recheck began), and the `Advance` that ends a durable sleep, `Woken` or `RegionDeadlineReached`, is applied after `BeforeSleepEndsAsync`, while `RunDeadlineReached` is applied without it; find a delivery's runs with `FindWaitersAsync` and commit the wake to `Running`, which answers `PlaceTaken` when Single or Restart may not start it now (the run stays parked). The kernel does all of it except finding the runs and subscribing: the host calls `Deliver` with the `WaitSequence` of the waiter the index returned. After `PlaceTaken` the kernel retries at `RetryInterval` (one minute unless set), armed as a wake, and does not wait for a promotion. | `WakeAt`, `MachineDue`; a recheck interval filled from the runner's option; the wait index and its sequence in the store. |
| Wake-build cancel rule | A host stop or cancel while a wake's outputs are built, or while the host is asked before a sleep ends, leaves the run parked, and the wake is delivered again; the run never ends `Cancelled` there. The kernel keeps the delivery queued, answers `Continue` for a cancel and `Stopped` (with the delivery in `Undelivered`) for a stop, and a later step applies `Cancel`. | The runner throws `OperationCanceledException` on the caller's token and nothing is applied. |
| Held wakes | Buffer a delivery that arrives between `LeafStarted` and the applied `LeafWaits`, then replay it after the park lands, asked at the replay instant (at or after `Since`, at or before `now`). The core refuses one asked before the wait began (`machine_wake_asked_outside_the_wait`). The kernel queues a delivery whose `WaitSequence` is newer than the row it remembers, because the park is committed but not yet remembered, and fences it again at its turn; the host sends deliveries only after `ActivateAsync` has answered, because a signal before that is dropped. | `RunImageWaiting.Since`. |
| `machine_wake_lookup_failed` | Retry the wake later, or end the run by name. The kernel retries a due wake, the end of a sleep included, at `RetryInterval` without a limit (only the run's own deadline or a cancel ends such a sleep meanwhile), and ends the run by name when the lookup for a delivery failed four times in a row. | The code; nothing is applied. |
| Run history | Call `MachineHistoryProjection.Project` once per commit with that commit's events and the cursor the last commit returned, stage the batch with `WorkflowHistoryWriter.StageAsync` inside the transaction that persists the image, save and commit them together, and store the returned cursor (`ToJson`) with the run. When `Decide` answers `Finished` and the core emitted no final `RunFinished` (a cancel before the next attempt of a run that never parked), call `CloseAfterCancel`. A run the driver ends by name is closed with `CloseWithFailure`. A refusal of the projection or the writer is a defect of the driver; end the run by name. | The rows of the history tables from the events, one row per run, the cursor, and the refusals `machine_history_*` and `history_writer_*`; see [the history](machine.md#the-history). |
| Outcome across processes | The outputs as canonical JSON. | `Completed.Outputs`, `RunImageValues.ReadRunOutputs`. Once the retention sweep has cleared the image of a finished run, its outputs, parameters and trigger cannot be read from it. |
| Script start chain | The host checks the cycle and the depth. | `StartChain` in the start, the image, `RunStarted` and the context. |
| Placement and migration | Place by the next leaf's block type and move the image. | `InvokeLeaf.BlockTypeId`, `ResumeLeaf.BlockTypeId`. |
| Debugger | Keep the `MachineDebugState` in memory (not persisted; a driver that loses it continues without the debugger) and the host alive while a run is held, at least for the orphan timeout. Every call on one run's state (`Gate`, `Observe`, `Command`, `SetBreakpoints`) reads the stored state and stores its result with no `await` between. A command or a wake changes nothing on the image: a command changes the state (`CancelRun` also cancels the run-level token linked into every leaf's token), then the command or wake sets the run's "pass needed" flag and starts the loop if no pass is running. At most one pass runs at a time: it clears the flag, then decides, gates and applies until the run parks, is held or ends; it never decides with a leaf in flight, checks the token after every `await` (on a cancelled token it applies `Cancel` before it decides and invokes no decided leaf; a leaf that returned is applied as the reference driver applies it, and the next pass applies `Cancel`), and before it ends checks the flag and runs again if set. Arm one wake at `Pause.WakeAt` whenever `Gate` answers `Paused`; announce a pause when `Announce` says so (`IsNew` of the gate); call `Observe` with the events of every step, the start's too. `MachineRunKernel` runs this protocol, see [the driver kernel](#the-driver-kernel). | `MachineDebugger`, `MachineDebugState`, `MachineDebugOptions`; pure, with no clock and no state of its own. |
| Observer, metrics, activity | Derive them from the events. | Node-level events. |
| Run retry | The first retry's delay comes from the shared function; decide whether a run retry over non-idempotent blocks is refused. | `WorkflowRunAttempt.BackoffDelayMs`, `IsIdempotent`. |
| Execute endpoint | Register `IWorkflowExecuteStarter` to route the starts of the `MapWorkflowApi` execute endpoint through the driver; throw the exceptions its doc comment lists for those outcomes. | Nothing: the seam is `IWorkflowExecuteStarter` in `ReeveWorkflow.AspNetCore`; the machine has no HTTP entry. |

## What the machine does not provide

- A public way to canonicalize start parameters. `MachineRunStart.Parameters` is `object?`-valued, and
  `RunImageValues.CanonicalizeParameters` is internal. A driver that moves a start across processes serializes the typed
  parameters itself.
- An entry that builds an image from anything but a start.

## The driver kernel

`ReeveWorkflow.Machine.Kernel` carries out the rows above for any host. It references no actor framework and no database:
it reads and writes runs through `IMachineRunStore` and reaches everything else through five seams. A host creates one
`MachineRunKernel` for each activation of a run and one `MachineWorkflowKernel` for each activation of a workflow, and
does only what their results say. The host disposes a `MachineRunKernel` it discards, once its last `ActivateAsync` or
`StepAsync` call has returned.

| Seam | What the host supplies |
|---|---|
| `IMachineLeafHost` | Runs a leaf (`RunAsync`), builds the input of a due wake (`ResumeAsync`) or of a delivery (`DeliverAsync`) with the leaf runner, may refuse the end of a durable sleep, whether its time or the deadline of a region around it ends it (`BeforeSleepEndsAsync`, which does nothing unless the host implements it), and gives up what it holds for the run (`ReleaseAsync`, called after a commit that parks or finishes the run). |
| `IMachineWakeScheduler` | `SetBackstopAsync`: whether the run's own periodic wake is armed. `SetWakeAsync`: the one wake of the run, `MachineWake(At, Durable)`, or none. A wake is level-triggered: it stays armed, fires at `At` and again every `RetryInterval` until the kernel replaces or clears it. A host maps a durable wake to a reminder due at `At` with that period, and a volatile one to a periodic timer. |
| `IMachineRunEligibility` | Answers `Eligible`, `HostIneligible` or `BlockUnavailable` for a block type, before a leaf or a wake runs; it is not asked for the end of a durable sleep. |
| `IMachineProgramSource` | The `MachineLinkRoot` a run is linked from again when it is activated, built from the versions the image pins; see [building a program and starting a run](#building-a-program-and-starting-a-run). |
| `IMachineRunObserver` | Is told about every commit: the row, the events, the image size and whether the commit gave a place back. A first leaf that the start stored as started is told with the row of the grant, before the leaf runs; when the handed snapshot was out of date, that row is older than what is stored, and its `Revision` says so. |

The clock is the leaf runner's `TimeProvider`. `MachineKernelOptions` holds the two intervals: `RetryInterval` (one
minute) and `BlockUnavailableGiveUp` (3600 seconds).

### Building a program and starting a run

A host compiles a version with `WorkflowCompilationService.EnsureProgramAsync(version, pinManifest)`, which answers the
verdict and, exactly when it is valid, the `WorkflowProgram`. A `MachineLinkRoot` and every `MachineCallee` are built from
those two. The program's fingerprint covers the version's JSON text, so a host compiles the version as it reads it from the store,
at start and at resume: a `jsonb` column answers another text than the one saved.

To start a run, the host does these in this order:

1. Load the workflow and its current version, and refuse with `WorkflowValidationException` one that has no published
   version or has import warnings (`Workflow.HasImportWarnings`). Build the pin manifest with
   `WorkflowVersionManifestBuilder.BuildAsync`. Its callback answers a callee's current version, or null when the callee
   does not exist, has none, or `IWorkflowAuthorization.MayReferenceWorkflowAsync` denies it to the owner of the root
   workflow. A callee left out of the manifest is refused by the compile in step 4. Refuse the start the same way as the
   root's when a callee has import warnings.
2. Ask its `IWorkflowStartAdmission`.
3. Ask the scripting gate, `WorkflowScriptingGate.PermitsAsync` with `WorkflowScriptingGate.AtAdmission` and the workflow's
   id as the subject, and refuse a denied start with `WorkflowScriptingPermissionException`.
4. Compile with the pin manifest. It refuses an invalid version and may record why with
   `WorkflowStartRefusalEntries.For`, which makes the journal entry for a diagnostic, for a validator's finding
   and for a compile that could not be answered.
5. Admit the arguments with `MachineStartAdmission.AdmitArgumentsAsync`.
6. Ask its `IWorkflowNodeValidator` with `WorkflowNodeValidationRequest.For(version, program,
   WorkflowValidationPhase.Admission)`, once for each version the run reaches.
7. Link with `LinkStartAsync`, call `MachineCore.Start`, turn the result into a `MachineRunAdmission` with
   `MachineRunAdmissions.Of` (with the program and the policy when the host hands grants over, see [one run](#the-driver-kernel)), arm the workflow's backstop and call `MachineWorkflowKernel.StartAsync`, then do what its
   `MachineWorkflowActions` say. The admission is plain data, so a host may send it to the process that decides the
   workflow's places.

**Suspending execution.** The library has no switch that suspends execution. A host that has one, such as a safe mode,
refuses new starts before step 1 and activates and steps no run while it is on, so a parked run stays parked. A
callee's state is read when the program is linked: a callee that is deleted, unpublished or given import warnings
afterwards does not stop a later call of that run.

A host that registers the engine with `AddWorkflowEngine` builds its `MachineLeafRunner` from
`GetWorkflowExecutorOptions()` on its service provider, so the runner reads the composed settings; their
`TimeProvider` is the registered one, or the system clock. The runner sandboxes a block only when the host passes it
the sandbox: the host resolves `IWorkflowBlockSandbox` (the `Seams.BlockSandbox` slot) and hands it to the
constructor, or passes null to run every block unsandboxed.

To resume a run, `IMachineProgramSource.RootForResumeAsync` compiles the versions in `RunImage.PinnedVersions`, passing
them as the pin manifest, and asks the scripting gate.

**The scripting gate.** The gate judges the nodes of one version, for the owner of its workflow. The machine holds the
callees in the caller's program and nothing in the library asks about them, so the host asks about the root and about
every callee, each with its own workflow and version: at start in step 3 (the callees from the pin manifest), and after it with
`WorkflowScriptingGate.AtResume` and the run's execution id as the subject, in these places:

- in the program source, at every activation;
- in the leaf host, before `ResumeAsync`, before `DeliverAsync` and in `BeforeSleepEndsAsync`, because an activation can
  outlive a park or a sleep and a capability revoked while the run waits in it would otherwise be missed. A sleep that
  the deadline of a region around it cuts short asks too, because the run may walk on into a handler, a retry of the
  region or the blocks after it. The run's own deadline does not ask: it only ends the run as timed out, so nothing runs
  after it and asking could only delay the timeout or replace it with the refusal.

A denied callee therefore refuses the whole start. A denial after the start has the code
`WorkflowAbandonmentReasons.ScriptingDenied` (`scripting_denied`): the program source throws a `MachineLinkException` with it, the leaf host a `MachineStepException`, and the
kernel ends the run failed with that code.

**What the source reports.** When a pinned version is gone, or does not compile against a complete catalogue, the source
throws a `RunImageException` with `RunImageRules.ProgramMismatch`, or a `MachineLinkException` with a code of its own, and
the kernel ends the run failed with that code. A catalogue can be incomplete: after a restart a plugin may not have
registered its blocks yet, and a version that uses them answers the `CompilationRules.BlockTypeUnknown` diagnostic. While
that can be so, the source throws another exception instead, and the host bounds how long it goes on doing so before it
answers the mismatch.

Every other exception leaves `ActivateAsync` to its caller. Nothing is committed, and nothing is armed or disarmed, so the
row and the image stay as they were and what an earlier activation armed stays armed: the backstop of a run that is running
after a park or parked on a sleep or a recheck, and the wake of a run that has one. The host discards the kernel and activates a new one
when a wake, the backstop or a reconcile next brings the run. A run that never parked has no backstop of its own; the
workflow's `Backstop` covers it. A delivery that caused the activation was not taken, so the host keeps it and
sends it after an activation succeeds.

**One run.** `ActivateAsync` reads the row and rebuilds everything from it: the image, the history cursor, the program
linked again, and the schedule the stored state needs. It answers `Missing`, `Ended`, `NotGranted` (the row holds no place;
the workflow kernel grants it), `Lost`, `Step` or `Idle`. `StepAsync(hostStop)` does one unit of work and answers
`Continue` (call it again, as a call of its own), `Idle` (wait for a signal; the schedule is armed), `Held` (a debug pause
with the `Pause`), `Ended`
(with the finished row), `Migrate`, `Lost` or `Stopped`. Every result carries `PromoteWorkflow`, true when a commit of the
step gave a place back, and `ReleasedRevision`, the revision of that commit: the host hands both the run's id and the revision to `MachineWorkflowKernel.ReleasedAsync`. `Migrate`, `Lost` and `Stopped` close the
kernel: later signals answer `Dropped` and a later `StepAsync` throws `InvalidOperationException`, as does a second
`StepAsync` while one runs.

A host that has just been told of a grant can spare the read: `MachineWorkflowActions.Snapshots` holds the row, the image and the
cursor of every run the call gave a place, and `ActivateAsync` takes one. It refuses the snapshot of another run or of one that
is not running with an `ArgumentException`. When the start was built by `MachineRunAdmissions.Of` with the program and the
policy and its first action runs a leaf that may run again after a crash, the start's transaction stored that leaf as started, and
the first step runs it without a commit before it: a run of one block is then two commits, the start and the end. A leaf that may not run
again is always started by a commit of its own. A snapshot can be out of date when another activation drove the run meanwhile. The first commit then answers
`Lost` and writes nothing, and at most one leaf ran, one that may run again. The host activates the run again without a
snapshot, which reads the row. So does every activation that is not the first after the grant: it would take a leaf stored as started
for one a crash interrupted, and runs it as recovered, past any breakpoint on it.

What the host does with a result: `Continue` calls `StepAsync` again. `Idle` keeps the activation while `KeepAlive` is true
(deliveries are queued, held back by a retry; or a block of the run is unavailable, which a collection would forget) and may collect it otherwise, because the schedule is armed. `Held` always
keeps the activation, and so does an `Idle` of a paused debug run. `Migrate` means this host may not run the next leaf or wake, and no cancel is pending (a pending cancel
needs no leaf host, so the step answers `Continue` and the cancel is applied here): the host moves the run. `Migrate`,
`Stopped` and `Lost` carry `Undelivered`, the queued deliveries that were not applied, in the order they arrived; the host
sends them to the run again, and the fence of the next activation judges each. A delivery that only the kernel's memory
held when the process crashed is lost: that is a missed event, and the host accepts it.

Every result carries `Announce`, a pause that the debug gate answered as new in this step, which the host announces; a step
that would answer `Held` but finds that a signal arrived answers `Continue` carrying `Announce`, so a pause is announced once,
by the step that found it, and the `Held` that follows announces nothing.

A step is one of: apply the run-level cancel; evaluate the delivery at the head of the queue; or decide. An
`InvokeLeaf`, a `ResumeLeaf` and an `Advance` that ends a durable sleep (because its time came or because the deadline
of a region around it did, not because the run's own deadline did) ask the leaf host, and a retry that is not due
answers `Idle` instead. For an `InvokeLeaf` or a `ResumeLeaf` the eligibility check follows. Decided actions are then
gated by the debugger, when the run is debugged (a pause abandoned at its orphan deadline is recorded as a run cancel
and answers `Continue`, so that the next step applies it as any cancel), and carried out: an `Advance` is applied and
committed, and one that ends a durable sleep calls `BeforeSleepEndsAsync` first; an `InvokeLeaf`
applies `LeafStarted` and commits it before the leaf runs, then applies the leaf's result and commits it. When the next
action is another `InvokeLeaf` at once, its `LeafStarted` goes into the same commit as that result and the step goes on
with that leaf, so one step runs a chain of leaves; the history, the steps and their times are those of two commits, and
the observer is told of both sets of events in one call. The result is committed alone when the run has a debugger, a
cancel or a delivery is pending, a failure of a host seam was collected (so that a long loop hands its failures to the
host), or the eligibility check does not answer `Eligible` (the next step then handles that answer). The check for a cancel stays between the commit and the leaf, and a crash there looks like any
crash after `LeafStarted`. A `ResumeLeaf` goes
to `ResumeAsync`; a `Wait` arms the schedule and answers `Idle`. A recheck that answers `null` commits nothing: no row,
no history and no call of the observer. The kernel releases what the leaf host holds, keeps the instant of the check in
memory, and arms the next wake from it. It forgets that instant at every commit, and a new kernel has none, so a new wait
and an activated run are checked at once. A leaf's result is applied as the reference driver applies
it: a leaf result that arrived is applied; a cancel turns an `OperationCanceledException`, and a timeout or failure that
would end or restart the run, into `Cancel`. After the gate proceeds, which consumes the debugger's release of a node, what is awaited before the leaf runs is the arming before the commit, the commit of `LeafStarted` and the duties after it, and none of their failures stops the leaf, so a node the user released with Resume or Step is not paused again by an unavailable block; a store exception from that commit may pause the node again at the next try. A leaf in flight when the host stops is left started, which the pending-leaf rule meets at the next activation.

**After a throw.** The first step after a commit that threw reads the row once, and answers `Lost` when the commit was stored
after all. `StepAsync` and `ActivateAsync` throw only for their own failure before a result exists: a store exception, an eligibility or leaf-host exception before a commit, or a defect. A region deadline whose outer region also comes due while the host is asked is refused as `machine_region_deadline_not_due`, nothing is committed, and the next step asks again and applies the outer one. After a throw from a step the kernel stays usable and keeps its signals and the failures it had collected, so the host keeps the activation, and after `RetryInterval`, by a timer of its own, calls `Wake` and steps again; the kernel arms nothing for a step that threw. A throw after `LeafStarted` was committed (from `RunAsync`, from the commit of the leaf's result, or from the arming before it) discards the leaf's answer, and the next step applies the pending-leaf rule: an idempotent leaf runs again as recovered, any other ends the run as `block_not_idempotent_during_recovery`. A throw from `ActivateAsync` leaves nothing to keep: the kernel turns active only once the schedule is armed, so the host discards it, and a signal that arrived during the activation was dropped. A result that closes the kernel (`Ended`, `Migrate`, `Lost`, `Stopped`, and an activation that answers `Missing`, `Ended`, `NotGranted` or `Lost`) is followed by the host discarding the kernel: a signal that answers `Dropped` after one means the kernel is closed. `Lost` and `Stopped` carry `CancelPending` (an acknowledged cancel that was not applied) as well as `Undelivered`, and the host forwards both again; `Migrate` never carries a cancel, because a pending cancel is applied here. One exception ends a step early: an `OperationCanceledException` from a post-commit duty (the observer, the release or the disarm) while the host is stopping skips the remaining duties and answers `Stopped`, also after a commit that finished the run, and the next activation answers `Ended`. A `HostIneligible` answer is judged together with the cancel under one lock: it either continues, so that the cancel is applied here, or closes the kernel, and a cancel that arrives after that answers `Dropped`.

**Signals.** `Wake`, `Deliver`, `Cancel`, `BeginDebug`, `SetBreakpoints` and `Command` await nothing and may be called at
any time, also while a step awaits. Each answers `MachineRunSignal`: `Dropped` (nothing to do), `Noted` (a step chain is
active and will see it) or `StartStepping` (the host starts one). A chain is active from a signal that answered
`StartStepping`, or an activation that answered `Step`, until a step answers anything but `Continue`; a step that would end
the chain answers `Continue` instead when a signal arrived while it ran (the "pass needed" flag of the debugger protocol).
A signal that arrives before `ActivateAsync` has answered is dropped, and so is a `Cancel` or a debugger `Kill` that answers `Dropped`: nothing was recorded. A `Cancel` that is accepted records the cancel and the pass-needed flag under one lock and only then cancels the leaf in flight.
A wait that is due on the clock is resumed before a queued delivery is evaluated, so a delivery that waited past the timeout cannot wedge the run. `Deliver` is fenced: it is dropped unless the row is parked on a trigger or a recheck, `WaitSequence` is the row's and the key
is one the wait names (a key it does not name would be refused by the leaf host and wedge the queue). A delivery whose
`WaitSequence` is newer than the row the kernel remembers is queued, because the store committed a park that the kernel has
not remembered yet. Only the kernel's own commits move the sequence, and none is in flight when a step begins, so a step that
begins with such a delivery queued knows that the answer of a commit was lost: it reads the row again, closes the kernel and
answers `Lost` with the delivery in `Undelivered`. A pending run cancel goes first, and its commit answers `Lost` by itself.
Deliveries are evaluated in arrival order, each fenced again at its turn, where one whose sequence is older than the row's,
or whose row is no longer parked on it, is dropped, and one that arrives during a step with a newer sequence stays
queued. `Cancel` cancels a token that reaches every leaf and every wake being built, the host's `BeforeSleepEndsAsync`
included; the next step applies `Cancel`. `Command` returns the debugger's result with its signal; `Kill` is a
`Cancel`.

**What a commit does.** The events go through `MachineHistoryProjection.Project`, and the batch and cursor are committed with
the image by `IMachineRunStore.CommitAsync` in one transaction. A cancel that ended a run before its next attempt emitted no
event, so the kernel closes the history with `CloseAfterCancel`. After a commit that was accepted the kernel remembers the
row, tells the observer, calls `ReleaseAsync` for a park or an end, and disarms what the new state no longer needs; the last
two happen also when the observer fails. A failure of a host seam that the kernel calls after a commit (the observer,
`ReleaseAsync`, the disarm), of any exception type, is never thrown: it never stops the run's progress, and the kernel collects it in `Failures`
of the step's or the activation's result, for the host to log. The one exception is an `OperationCanceledException` while the host's stop token is cancelled, which
makes the step answer `Stopped`, with the failures collected so far. A
`PlaceTaken` answer leaves the run parked and arms a retry at `RetryInterval`; a `Conflict` or a `Missing` answer ends the
kernel with `Lost`.

**The schedule.** The reminders protect the stored state only: they bring back a run whose activation was lost. A signal
lives in the kernel's memory and arms nothing, and a step that threw is the host's to repeat. The kernel arms before the
commit that needs a reminder and disarms after the commit that no longer does, so a crash between the two leaves a
reminder rather than none. A run that never parked holds no backstop of its own: the workflow's backstop covers it, so
the host must keep that one armed for as long as `TickAsync` answers `Backstop`, from before a run is stored, and at
each tick send Run to every row in `Run`. From its first park on, a run's backstop is armed while it is running or parked
on a sleep or a recheck. It is not armed while the run is parked on a trigger, nor when finished, except that the kernel
does not disarm it while a retry is pending: a wake that may not take a place would otherwise arm and disarm it at every
retry. An activation of a run that never parked takes it that nothing is armed; one that answers `Missing`, `Ended` or
`NotGranted` still disarms both.

**What a lost process takes with it.** Signals live in the kernel's memory. A queued delivery is lost, a missed event;
the run stays parked on its wait, and its next activation checks a recheck wait at once. A run cancel that was not committed is
lost: the run is brought back and goes on; a cancel for a restart is listed again in `Cancel` at each reconcile, any
other has to be requested again. A wake that fired is not lost, because an armed wake fires again. A debugger command
and the debug state are lost, and the run goes on without a debugger. A `PromoteWorkflow` that was not acted on is
recovered by the workflow's backstop, which reads that a run waits for a place.

The wake is the earliest of the decided `Wait`'s
`WakeAt`, a due `ResumeLeaf` (armed at once, also by the activation), a debug pause's `WakeAt` and a pending retry; it is
durable exactly when the run is parked on a trigger, whose timeout must survive the host, and none when the run is finished.
A wake is level-triggered, so the kernel keeps nothing for a firing it could not act on: after a step that threw, a stop
or an activation that failed, the armed wake fires again one `RetryInterval` later, and a backstop, the run's own or the
workflow's, activates a running run whose activation is gone. A timer may fire early, by up to a millisecond or by as far as the host's clock runs ahead. After a firing, a step
that decides before the wake's instant and ends idle or held sets the same wake again, also when the instant passes while the step runs,
so that it fires at its instant rather than one `RetryInterval` later. A wake that was already due at the decision is not set
again. A firing changes nothing else in the kernel's own record of the schedule; the step that follows replaces the wake
when the run needs another and clears it when it needs none.

**Ending a run by name.** When the kernel finds a run it cannot go on with, it ends it failed with the refusal's code and
closes its history with `MachineHistoryProjection.CloseWithFailure`: the image is rewritten as the core writes a failed ending
and committed as `Finished(Failed)`. An image that does not read is written back byte for byte. The cases:

| Code | When |
|---|---|
| `run_image_format_unknown` and the other codes of `RunImageException` | The image does not read, its program does not verify, or `Decide` finds it outside the program (`IpOutsideProgram`). |
| `machine_image_not_settled`, `machine_image_pending_mismatch`, `machine_image_frame_mismatch`, `machine_image_handler_mismatch` | `Decide` finds that the image is not one the machine wrote. |
| `run_image_program_mismatch` | The program the run is linked from again is not the one that wrote the image: a version or its definition, an owner, a block shape, the lowering, the compiler version, the type vocabulary, the expression namespaces, a port resolved outside the graph or the checked type of a helper an expression reads changed. So a helper deleted or changed in type during a park, or an upgrade that adds a type, ends a parked run. The program source answers the same code when a pinned version is gone or no longer compiles. |
| `machine-link-callee-unavailable`, the codes of `MachineLoweringException` | The program cannot be linked or lowered again. |
| `machine_history_cursor_malformed` and the other `machine_history_*` codes | The stored cursor does not read, or the projection refuses an event. A cursor that does not read ends the run with a history batch that holds the ending only, and a cursor that says the history ended is left alone. |
| `machine_wake_lookup_failed` | The wake of a delivery could not look up what it needs in four attempts (the first and three retries). The count lives in the activation: a hand-back or a host restart restarts it, and so does a collection of an idle run, which `KeepAlive` prevents while deliveries are queued. |
| `machine_wait_block_changed` and every other `MachineStepException` of `DeliverAsync`, `ResumeAsync` or `BeforeSleepEndsAsync` except `machine_wake_lookup_failed` | The wait cannot be woken by this program; the same call would fail again, so the run ends by name. The leaf host must use the kernel's runner and clock, or a due wake is refused as `machine_wait_not_due`. A block that vanishes between the eligibility check and the creation of its scope ends the run with `machine_wait_block_changed` instead of waiting out `BlockUnavailableGiveUp`; that is accepted, because it is rare. |
| `machine_block_not_registered` | A block stayed `BlockUnavailable` for `BlockUnavailableGiveUp`, or the core refused it as not registered. |

A wake that is due on the clock, the end of a durable sleep included, and cannot look up what it needs applies nothing,
arms a retry at `RetryInterval` and answers `Idle`, without a limit, because the run does not go on until the lookup
works. The deadline of a region around a sleep waits for the lookup too, because the host is asked before it is applied;
only the run's own deadline or a cancel, neither of which asks, ends the sleep meanwhile. A host stop or a cancel while
a wake is built, or while `BeforeSleepEndsAsync` runs, applies nothing from it: the run stays parked and the delivery
stays queued, and the next step applies a cancel; the run never ends cancelled from the wake itself. A
`MachineRunStoreException` or a history writer exception from a commit is not repaired: it leaves the step, the host
logs it, calls `Wake` and steps again after `RetryInterval`. A `PromoteWorkflow` that such an exception loses,
because the commit that gave the place back had succeeded, is recovered by the workflow backstop, which stays armed
while a row is running or waiting.

**Limits.** The give-up for an unavailable block counts from the first refusal of an activation. While a block is
unavailable every `Idle` carries `KeepAlive`, so the host never collects the activation as idle and the count survives; only
a host restart, a `Migrate`, a `Lost` or a `Stopped` ends the activation and restarts it. The count belongs to the refused node: it starts again
when another node is refused, and when the run decides anything but a leaf (a region deadline, a sleep) with no delivery queued.
A region deadline shorter than the give-up therefore resets the count on every cycle, so such a run is bounded by its own
region, loop or run policy and not by the give-up; the deadline of a refused leaf's region is noticed up to
`RetryInterval` late. The deadline of a region around a sleep whose end is being retried is applied at a retry at which
the lookup works, and the run's own deadline at the first retry or backstop tick after it. The wake-lookup retry count
is per activation
too: while deliveries are queued `KeepAlive` is true already, so it restarts only with a hand-back or a host restart. A kernel does not observe the events of the start, which the history opening rebuilds. The debug state is
kept in the kernel's memory and is lost with it. `MachineKernelRules.WakeNotAnswered` (`machine_kernel_wake_not_answered`)
refuses a leaf host that answers nothing for a due wake.

**One workflow.** `MachineWorkflowKernel.StartAsync` stores a start and decides its place with `IMachineRunStore.StartAsync`, in one
transaction. A start that is granted or refused names only the granted run in `Run`, and one that has to wait names every running run. An exception means that nothing was stored and is the start's own answer, except
`run_store_start_unconfirmed`, after which the run may be there; what fails once the run is stored, a cancellation included, is in `Failures`.
`Backstop` is always true after a start: the backstop has to be armed before the call, so that a process that dies between
the commit and the activation leaves a run the next tick finds.

The kernel remembers the [book](machine.md#the-book) of the store's last answer and hands it to the next start, which reads
nothing when a place is free. Keep one kernel for as long as the workflow's activation lives; a kernel per call gives the same
decisions, each from what is stored. Of two calls at once at most one has the book, and none is kept after them. A second activation of the workflow
exceeds no limit, because the store verifies the book at every start. A release is not verified: once a second activation has decided
anything, a run that waits may be promoted only by the next tick.

`MachineWorkflowKernel.ReleasedAsync(executionId, releasedRevision)` is told of every place that was given back. When the run is in the book and nobody
waits, it takes the run out and asks the store nothing. Otherwise it reconciles. A run that was woken since holds its place under a higher
revision than the late message carries and stays in the book. A message that is lost costs the next start a read, and a run
that waits is promoted at the next tick.

`MachineWorkflowKernel.TickAsync` is for the workflow's backstop. It lists the unfinished runs, never from memory, and reconciles only when
one waits for a place or is not decided. Its `Backstop` is the one that disarms: after a start and a release it is always true.

`MachineWorkflowKernel.ReconcileAsync` promotes the waiting runs into the free places with `PromoteAsync`, and what the store
answers with it is what remains. When a run is admitted and not decided, or the store keeps no book, it lists the unfinished runs and
decides every admitted run in admission order with `DecideAsync`; when one of them waits then, answers `AlreadyDecided` or
`Missing` (another activation acted) or threw, it promotes and lists once more.
An exception of a decision or of the promotion does not end the call: it is in `Failures`, for the host to log, so the
running runs are still in `Run` and the next reconcile tries the undecided one again. It answers `MachineWorkflowActions`: the
rows to run, the runs to cancel, the audit (`Granted`, `Refused`, `StoodAside`, `Queued`, `RestartPending`) and `Backstop`.
`Granted` names each run this reconcile gave a place and the state it waited in: `Admitted` for a new start, `Queued` or
`RestartPending` for a promoted one; a run that was running already is not named. `StoodAside` carries the reason,
`restart_mode_superseded_by_a_newer_trigger`. `StartAsync` audits its run in the same way, a grant from `Admitted`. The audit is at most once: when a later call of the same reconcile throws,
the decisions already committed are not reported again. A granted run is still listed in `Run` by the next reconcile, but
never again as `Granted`, so a host decides what to activate from `Run` and not from `Granted`.
`Run` lists every running row of the workflow at each reconcile: the rows granted by this call first, then the others in
admission order. The host's activation of a run that is active already may do nothing, which is what lets the reconcile
bring back a granted run whose activation was lost. While any restart waits, `Cancel` lists at every reconcile every run that holds a place (running, or parked on a sleep) and was
admitted before the newest waiting restart, so a cancel that was lost is sent again at the next tick. The host forwards each
to the run's kernel and activates the run first when it has none, because `Cancel` before an activation answers `Dropped`. The rows `StoodAside` names were deleted; they are audit only and
nothing is cancelled for them. `Backstop` is true while any row of the workflow is admitted, queued, restart-pending or
running, so the workflow backstop covers every run before its first park. `CancelAsync` finishes a
run that holds no place in the store (`Cancelled`) and leaves one that holds a place to its kernel (`ForwardToRun`), `Finished`
or `Missing`. The history of a run opens when it is granted: the kernel rebuilds `RunStarted` from the image, so the row that
opens is the one the start's events describe. `MachineRunAdmissions.Of` refuses,
with `machine_run_ends_at_start`, a start whose events are not exactly that one `RunStarted` (a workflow that ends or fails
while it starts): its outputs cannot be rebuilt without the program, so the front door answers such a start itself, and it must make the refusal visible: a manual or API start returns the
error to its caller, and a trigger start writes an admission audit entry carrying the code. It
also passes the versions the image pins (`RunImage.PinnedVersions`) as `MachineRunAdmission.PinnedVersions`, which the store
keeps in the run's row. `WorkflowVersionRetentionService` asks
`IMachineRunStore.FindPinnedAsync` which of its candidate versions an unfinished run pins and keeps them. A host's plugin-uninstall check calls it too, for the versions and workflows the plugin's blocks belong to; that
call is the host's (R7), and nothing in the library makes it. Both are questions to the database and never a reading of images. The sweep reads the pins once and its delete
statement repeats the check, so the remaining race is an admission that commits after that statement, which needs a version that
was superseded and older than the retention period at the moment its run was admitted. That is accepted: for a callee version the
run ends by name when it links, as `machine-link-callee-unavailable`; for a root version the grant's history row cannot reference
the version, so `StartAsync` throws the database's foreign-key error and stores nothing, and for a run that waited `ReconcileAsync` answers it in `Failures` until an operator cancels the run with `CancelAsync`.
`MachineRunAdmissions.AdmitAsync` stores a start as an admitted row that the next `ReconcileAsync` decides, for a host that keeps the two steps apart. The
answer of `FindPinnedAsync` itself is an unlocked snapshot.
