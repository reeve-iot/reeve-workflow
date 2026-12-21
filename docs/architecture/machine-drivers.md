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
| Persist before a leaf | Apply `LeafStarted`, persist with `IMachineRunStore.CommitAsync` (the image, the history and the wait index in one transaction), then `InvokeLeaf`. | `Pending` is started; `SerializedRunImage`; [the run store](machine.md#the-run-store). |
| Persist before acknowledging a delivery | `DeliverAsync`, apply, persist, then acknowledge. | A settled image after every applied input. |
| Ownership and exclusivity | One writer per run: commit with the revision read; a `Conflict` means another writer moved the run, so read it again. | The row's `revision` as the ETag in `IMachineRunStore.CommitAsync`; the core assumes one writer. |
| Image size, park payload cap | None required: the size is a metric to watch, not a cap. The observed inputs of a waiting leaf count in it. | `SerializedRunImage.SizeInBytes`; the store records every image written as `IWorkflowMetrics.RecordRunImageSize`; neither sets a cap. |
| Loop image size | Store frames segmented or append-only. | Frames as data; no delta API, so the driver diffs images. |
| Recovery, graceful stop | Resume a run whose `Pending` is started; let a running non-idempotent leaf finish. | `InvokeLeaf.Recovery`; `block_not_idempotent_during_recovery`. |
| Linking again at resume | `LinkResumeAsync` from the pinned versions; the callee store keeps every pinned version loadable while a run pins it. | A resume link asks no gate. |
| A changed program | End a run refused with `run_image_program_mismatch` by name. | A fingerprint over versions, owners, block shapes and the lowering. |
| Link gate, run-policy refusal | Gate every start; refuse `subworkflow-callee-run-policy` at save and at admission. | `ILinkGate`; `MachineCalleeRunPolicies.Find` for save and `Refuse` for admission, which need no linking, and `LinkStartAsync` refuses the same calls with the same message. |
| Start-argument validator | Before `LinkStartAsync`, call `MachineStartAdmission.AdmitArgumentsAsync` with the leaf runner, the root, the start, the same `WorkflowStartRequest` given to `IWorkflowStartAdmission` and the services given to the runner's `RunAsync`; the validator is asked as in 1.x, after the argument check passes, about the host-typed arguments. A request that names another workflow, version or trigger is an `ArgumentException`. | The call reads the arguments and the payload as `Start` does, resolves the validator from the services, refuses with `start-arguments-invalid` or `start-admission-faulted`, and passes the caller's cancellation on; `Start` asks no validator. |
| Mode budget | Call `DecideAsync` for an admitted start, `PromoteAsync` whenever a commit answers `PlaceReleased`, and cancel the runs a `RestartPending` decision names in `Superseding` through `Cancel`. A parked trigger or recheck releases its place and takes one back at the wake; a parked sleep keeps it. | The store decides every place and the queue under a lock on the workflow's budget row ([the run store](machine.md#the-run-store)); `Wait` of kind `Leaf`, `NodeWaiting`, `NodeWoke`, `Cancel`. |
| Waking | One wake per `Wait`; subscribe to its `Keys`; a `ResumeLeaf` goes to `ResumeAsync`, a delivery to `DeliverAsync`; find a delivery's runs with `FindWaitersAsync` and commit the wake to `Running`, which answers `PlaceTaken` when Single or Restart may not start it now (the run stays parked; try again after a promotion). | `WakeAt`, `MachineDue`; a recheck interval filled from the runner's option; the wait index and its sequence in the store. |
| Wake-build cancel rule | A host stop or cancel while a wake's outputs are built leaves the run parked, and the wake is delivered again; the run never ends `Cancelled` there. | The runner throws `OperationCanceledException` on the caller's token and nothing is applied. |
| Held wakes | Buffer a delivery that arrives between `LeafStarted` and the applied `LeafWaits`, then replay it after the park lands, asked at the replay instant (at or after `Since`, at or before `now`). The core refuses one asked before the wait began (`machine_wake_asked_outside_the_wait`). | `RunImageWaiting.Since`. |
| `machine_wake_lookup_failed` | Retry the wake later, or end the run by name. | The code; nothing is applied. |
| Run history | Call `MachineHistoryProjection.Project` once per commit with that commit's events and the cursor the last commit returned, stage the batch with `WorkflowHistoryWriter.StageAsync` inside the transaction that persists the image, save and commit them together, and store the returned cursor (`ToJson`) with the run. When `Decide` answers `Finished` and the core emitted no final `RunFinished` (a cancel before the next attempt of a run that never parked), call `CloseAfterCancel`. A refusal of the projection or the writer is a defect of the driver; end the run by name. | The rows of the 1.x history tables from the events, one row per run, the cursor, and the refusals `machine_history_*` and `history_writer_*`; see [the history](machine.md#the-history). |
| Outcome across processes | The outputs as canonical JSON. | `Completed.Outputs`, `RunImageValues.ReadRunOutputs`. |
| Script start chain | The host checks the cycle and the depth. | `StartChain` in the start, the image, `RunStarted` and the context. |
| Placement and migration | Place by the next leaf's block type and move the image. | `InvokeLeaf.BlockTypeId`, `ResumeLeaf.BlockTypeId`. |
| Debugger | Keep the `MachineDebugState` in memory (not persisted; a driver that loses it continues without the debugger) and the host alive while a run is held, at least for the orphan timeout. Every call on one run's state (`Gate`, `Observe`, `Command`, `SetBreakpoints`) reads the stored state and stores its result with no `await` between. A command or a wake changes nothing on the image: a command changes the state (`CancelRun` also cancels the run-level token linked into every leaf's token), then the command or wake sets the run's "pass needed" flag and starts the loop if no pass is running. At most one pass runs at a time: it clears the flag, then decides, gates and applies until the run parks, is held or ends; it never decides with a leaf in flight, checks the token after every `await` (on a cancelled token it applies `Cancel`, then decides, and never applies a leaf's result or invokes a decided leaf), and before it ends checks the flag and runs again if set. Arm one wake at `Pause.WakeAt` whenever `Gate` answers `Paused`; announce a pause when `IsNew`; call `Observe` with the events of every step, the start's too. How a host meets these is the host's; a later driver-kernel task owns the loop and tests the protocol. | `MachineDebugger`, `MachineDebugState`, `MachineDebugOptions`; pure, with no clock and no state of its own. |
| Observer, metrics, activity | Derive them from the events. | Node-level events. |
| Run retry | The first retry's delay comes from the shared function; decide whether a run retry over non-idempotent blocks is refused. | `WorkflowRunAttempt.BackoffDelayMs`, `IsIdempotent`. |
| Execute endpoint | Register `IWorkflowExecuteStarter` to route the starts of the `MapWorkflowApi` execute endpoint through the driver; throw the engine's exceptions for the same outcomes. | Nothing: the seam is `IWorkflowExecuteStarter` in `ReeveWorkflow.AspNetCore`; the machine has no HTTP entry. |

## What the machine does not provide

- A public way to canonicalize start parameters. `MachineRunStart.Parameters` is `object?`-valued, and
  `RunImageValues.CanonicalizeParameters` is internal. A driver that moves a start across processes serializes the typed
  parameters itself.
- An entry that builds an image from a 1.x run.
- A machine that is free of the executor: it still reuses 1.x helpers that live there.
