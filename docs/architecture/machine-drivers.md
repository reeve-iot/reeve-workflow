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
| Persist before a leaf | Apply `LeafStarted`, persist, then `InvokeLeaf`. | `Pending` is started; `SerializedRunImage`. |
| Persist before acknowledging a delivery | `DeliverAsync`, apply, persist, then acknowledge. | A settled image after every applied input. |
| Ownership and exclusivity | One writer per run (an ETag or a conditional write). | Nothing: one writer is assumed. |
| Image size, park payload cap | Cap the image and end a run over the cap by name; the observed inputs of a waiting leaf count. | `SerializedRunImage.SizeInBytes`; the core sets no cap. |
| Loop image size | Store frames segmented or append-only. | Frames as data; no delta API, so the driver diffs images. |
| Recovery, graceful stop | Resume a run whose `Pending` is started; let a running non-idempotent leaf finish. | `InvokeLeaf.Recovery`; `block_not_idempotent_during_recovery`. |
| Linking again at resume | `LinkResumeAsync` from the pinned versions; the callee store keeps every pinned version loadable while a run pins it. | A resume link asks no gate. |
| A changed program | End a run refused with `run_image_program_mismatch` by name. | A fingerprint over versions, owners, block shapes and the lowering. |
| Link gate, run-policy refusal | Gate every start; refuse `subworkflow-callee-run-policy` at save and at admission. | `ILinkGate`; the refusal runs only inside linking. |
| Start-argument validator | None can be met through the public API. A machine root start does not ask the host's `IWorkflowStartArgumentValidator`, which 1.x asks, after the argument check passes, about the arguments of host-typed parameters, and the public API gives a driver no way to read those host-typed arguments. A host that needs the validator at a root start has no way to ask it; this is a known gap. | `Start` reads the arguments and the payload through the compilation options and refuses a mismatch; only the call path asks the validator. |
| Mode budget | Single, Restart, Queued and Parallel: a parked run releases its slot and takes one back at the wake; Restart cancels through `Cancel`. | `Wait` of kind `Leaf`, `NodeWaiting`, `NodeWoke`, `Cancel`. |
| Waking | One wake per `Wait`; subscribe to its `Keys`; a `ResumeLeaf` goes to `ResumeAsync`, a delivery to `DeliverAsync`. | `WakeAt`, `MachineDue`; a recheck interval filled from the runner's option. |
| Wake-build cancel rule | A host stop or cancel while a wake's outputs are built leaves the run parked, and the wake is delivered again; the run never ends `Cancelled` there. | The runner throws `OperationCanceledException` on the caller's token and nothing is applied. |
| Held wakes | Buffer a delivery that arrives between `LeafStarted` and the applied `LeafWaits`, then replay it after the park lands, asked at the replay instant (at or after `Since`, at or before `now`). The core refuses one asked before the wait began (`machine_wake_asked_outside_the_wait`). | `RunImageWaiting.Since`. |
| `machine_wake_lookup_failed` | Retry the wake later, or end the run by name. | The code; nothing is applied. |
| Run history | The steps come from `NodeStarted` and `NodeFinished`; `NodeLogged` is written as is (the core already cut it at 4,000 characters); inputs were masked and cut once, so they are never sanitized again; `NodeWaiting` writes no step (one step at the wake, where 1.x writes the park step at the park); `CallEntered` puts the callee's steps under the root run; attempts are one execution id with an attempt counter; `RunStarted.TriggerId` and `StartChain`. | The events. |
| Outcome across processes | The outputs as canonical JSON. | `Completed.Outputs`, `RunImageValues.ReadRunOutputs`. |
| Script start chain | The host checks the cycle and the depth. | `StartChain` in the start, the image, `RunStarted` and the context. |
| Placement and migration | Place by the next leaf's block type and move the image. | `InvokeLeaf.BlockTypeId`, `ResumeLeaf.BlockTypeId`. |
| Observer, metrics, activity | Derive them from the events. | Node-level events. |
| Run retry | The first retry's delay comes from the shared function; decide whether a run retry over non-idempotent blocks is refused. | `WorkflowRunAttempt.BackoffDelayMs`, `IsIdempotent`. |
| Execute endpoint | Register `IWorkflowExecuteStarter` to route the starts of the `MapWorkflowApi` execute endpoint through the driver; throw the engine's exceptions for the same outcomes. | Nothing: the seam is `IWorkflowExecuteStarter` in `ReeveWorkflow.AspNetCore`; the machine has no HTTP entry. |

## What the machine does not provide

- A public way to canonicalize start parameters. `MachineRunStart.Parameters` is `object?`-valued, and
  `RunImageValues.CanonicalizeParameters` is internal. A driver that moves a start across processes serializes the typed
  parameters itself.
- An entry that builds an image from a 1.x run.
- A debugger API outside the library.
- A machine that is free of the executor: it still reuses 1.x helpers that live there.
