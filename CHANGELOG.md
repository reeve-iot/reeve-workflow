# Changelog

All notable changes to Reeve Workflow are documented here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and the project uses
[Semantic Versioning](https://semver.org/spec/v2.0.0.html). Four npm packages and fourteen NuGet packages carry one
version number. Removing or renaming a public member is a major change.

## [Unreleased]

### Added

- `ReeveWorkflow.Machine`, an experimental package (`RWMACHINE001`) that is not wired into execution. The linker (`MachineLinker.LinkStartAsync` for a run that starts, `LinkResumeAsync` for one that is resumed)
  lowers a compiled workflow without containers to a `MachineProgram`: one leaf per node the 1.x walk runs, in its
  order, then an end that builds the run's outputs. Each leaf carries its node as compiled, so wires, literal mappings and
  expressions stay unresolved. Every instruction has the values the run state holds before and after it. A node path
  names each node with the sub-canvas it sits in. The program has a fingerprint over its versions (each a
  `MachineProgramVersion` with the workflow, version, definition digest and dependency hash), its instructions and
  bindings, and its liveness. Refusals are `MachineLoweringException`s whose `Code` and `Node` (a path) name them:
  `machine-container-not-lowered` for a node with sub-canvases, `machine-subworkflow-not-linked` for a SubWorkflow node or
  a block that runs a workflow from a reference, `machine-read-of-unwritten-value`, `machine-value-not-fingerprintable` for
  a configuration value with no JSON form.
- The linker also lowers `IfElse`, `IfPresent`, `WhileLoop`, `ForLoop` and `IterateOver`, at any depth. A container node becomes an evaluation leaf that binds the node's inputs
  (a condition or a bound is read from live values by the jump or loop instruction that follows), a region carrying the node's
  error policy, retry and timeout (a retried region restarts its body, and its deadline is in the run image), the control
  of its kind (jump, branch and loop instructions of the program, which are internal) and its
  bodies, whose nodes are addressed by `MachineNodePath` segments with the sub-canvas they sit in. Container outputs equal
  the 1.x ones (`Iterations`, typed collected lists, `Results`). The run image's loop frame holds the index, the running value of a
  ForLoop and the outputs collected so far, its region frame the start, deadline, retry attempt and backoff, and the image notes
  the once-per-attempt log lines (`RunImageNote`: the callee scope, the node id and the block type id and count its message is made of, so that rewording the line does not change the image; the run policy's backoff is `RunImageBackoff`). A frame stack that does not fit the instruction pointer is refused (`machine_image_frame_mismatch`).
  `NodeLogged` carries the `IterationIndex` of the
  innermost loop the node sits in. Lowering refuses by name a node with sub-canvases that is not one of the five
  (`machine-container-not-lowered`, naming the block type), a lowered type declared with other sub-canvases
  (`machine-container-shape-unexpected`), a node id that starts with `$` (`machine-node-id-reserved`) and, at start, a container whose
  factory is not the one of the standard blocks package (`machine_container_factory_not_standard`, a step refusal). `MachineBlockFacts` takes
  `IsStandard` as a required parameter. A container that repeats an ancestor's id, or is nested more than ten deep, fails
  its region when its body is entered, with the 1.x message. `MachineBlockPolicy` carries the host's container timeout ceiling and
  node output cap. The rules of the five containers live in one place in `ReeveWorkflow.Core`, which the 1.x blocks call too.
- The linker also lowers `TryCatch`, at any depth and in both directions with the other containers: try, catch and finally parts
  (try instructions of the program, which are internal), a handler table in the program, and in the run image the active handlers with the six
  fields of the error Catch reads and how Catch ended, which are what Finally concludes from. Catch reads the same fields as on 1.x, and the node's outputs, aggregates and
  rethrows equal the 1.x ones, with eight differences, each named in the harness: a Rethrow reaching a Try is caught by that
  TryCatch's Catch and its Finally runs (1.x ends the run there); the timeout of a TryCatch node that fires during Try is the Try
  error, and Catch and Finally run with it cleared (1.x runs them under the cancelled token); a run deadline or cancel inside Try ends
  the run without Catch or Finally (1.x runs them and records the TryCatch node as failed); the timeout of the node that fires during
  Catch or Finally fails the node with its timeout, which is retried (1.x gives an aggregate that is never retried); a container
  around a Try fails with its own timeout and is retried (1.x gives a failure of the TryCatch node); the timeout of a node inside a
  TryCatch nested in its Try is the Try error of the node (1.x lets the nested Try catch it); a block's own cancellation in Try is a
  failure of the leaf under its policy (1.x lets it escape the policy); and a failure that escapes every policy and is not a Rethrow
  (a definition or ownership failure) inside Catch or Finally ends the run at once, where 1.x still runs Finally. `machine-try-layout-malformed` and `machine_image_handler_mismatch`
  refuse a program or image whose handlers do not hold together. The failure texts, limits and note of a node's error policy,
  the walk's texts and the TryCatch verdict are shared with `ReeveWorkflow.Core` (internal), which the 1.x walk and block call too.
- `MachineLinker` links a root workflow and every workflow it calls into one `MachineProgram`: each distinct callee is lowered once
  at the version the run's manifest pins, a SubWorkflow node becomes an evaluation leaf, a region (the call node's own timeout,
  retry and error policy, with the 30 second default of a leaf) and a call instruction, and each callee ends in one return instruction
  shared by every call site. `Call` checks the call chain as 1.x does (a callee already on the chain, the root excluded, or the
  eleventh level, fails the call node with the 1.x text under its policy, the cycle first), writes the arguments as the callee's
  parameters and pushes a `RunImageCallFrame`; `Return` maps the callee's outputs to the call node's (Materialised, passthrough,
  output gate, size cap), discards the callee's values and pops the frame. The evaluation leaf of a call runs
  `WorkflowStartArguments.Check` and the host's start-argument validator, as 1.x does when it admits the child. A callee leaf
  sees the callee's workflow id and owner and no trigger; `NodeLogged.CallStackJson` names the call chain of a callee node, and
  `NodeLogged.IterationIndex` is the innermost loop of the stack, which for a callee leaf outside a loop of its own is the caller's loop
  (1.x gives null for both). `CallEntered` opens each call. A Rethrow raised in a callee reaches the Catch of a Try around the call.
  `MachineLinker.LinkStartAsync` takes the `ILinkGate` and the `MachineLinkStartChecks` (the block registry, the executor options and the start instant), neither of which may be null, and returns a `MachineLinkedStart`, which is the only thing `MachineCore.Start` takes; `LinkResumeAsync` takes neither and returns a program that cannot start a run. `MachineLowering` is internal. At start the linker applies the
  start refusals of the machine core to the linked program (a block that is not registered, a durable sleep, a call factory that is not
  the standard one, a timeout or retry delay that cannot be applied), then asks `ILinkGate` once per distinct callee, last. The refusal
  `subworkflow-callee-run-policy` (a callee that sets its own execution timeout or run retry) and the gate apply at start only, and a
  resumed run asks neither. A callee whose declared outputs differ from the ports its call node was compiled against is refused
  (`machine-link-callee-unavailable`); the error port and a passthrough input the callee does not return are the call node's own and are not checked. Differences from 1.x, each pinned in the tests (the lines of both sides, or for the link-time state the 1.x
  line and the linker's own test): a callee's state is read at link time (`call-link-time-callee-state`: safe mode, a deleted or
  unpublished callee and import warnings no longer stop a later call; the callee's mode and slot are not pinned by any test),
  the host argument validator is not bounded by the call's timeout and runs once per call execution, not once per retry attempt
  (`call-host-argument-validator`), the callee's two Debug lines are not written (`call-debug-lines`), a callee leaf sees the run's
  execution id, so a block that counts by execution id and node keeps one count across calls (`call-execution-id`), and a callee block
  type that is not registered refuses the start where 1.x fails the call when it runs (`call-block-not-found-at-start`); a call region
  that times out around a Try of its callee is retried where 1.x fails the call (`container-around-a-try-fails-with-its-own-timeout`).
  `MachineLinkException` carries the code of a refusal; every new public type is experimental. `MachineBlockFacts` takes
  `IsStandardCall`. In `ReeveWorkflow.Core` the call answer reading and the call chain rule are shared with `SubWorkflowBlock`,
  with no change in behaviour; `Decide` and `Apply` keep their signatures and stay pure functions. A leaf runner reads the type vocabulary of a call's arguments from the `CompilationOptions` it is built with (as 1.x reads `compiler.Options.Vocabulary`) and refuses a program that calls another workflow when it was built without them, before the run starts, with `machine_call_vocabulary_missing`.
- `RunImage` in `ReeveWorkflow.Machine` (experimental, `RWMACHINE001`), the whole state of a run between two instructions
  as plain JSON tagged `reeve.run-image/1`: identity (execution, workflow, root version and user) and program fingerprint, parameters and trigger envelope, clock,
  instruction pointer with loop and region frames and Try handlers, live values, skipped nodes, the pending start or wait
  (a trigger, a time or a recheck, each with an optional timeout), and per-leaf retry state. It holds no resolved leaf
  inputs. `RunImageSerializer` writes it deterministically and reports its size in bytes, with no cap. `RunImageValues`
  writes a leaf's outputs through the 1.x persisted-value codec and reads them straight back, so a value in memory equals
  the one a resumed run reads, and trims an image to the values liveness keeps. Refusals are `RunImageException`s whose
  `Code` names them: `output_not_canonical` for an output with no canonical JSON form (a non-finite number inside a Collection or a Map, a value whose
  type's JSON writer throws, a value no JSON metadata describes; NaN, Infinity and a cycle on a typed port end earlier at the 1.x output gate with
  `block-output-type-mismatch`, which checks a non-finite number only on a plain Number port), `run_image_constant_not_canonical`, `run_image_program_mismatch` for an image whose fingerprint
  differs from its program, `run_image_format_unknown` for bytes that are not an image of this format,
  `run_image_live_value_unknown`, `run_image_value_unreadable`, `run_image_parameter_unknown`, `run_image_term_unresolvable`,
  `run_image_entry_repeated` and `run_image_ip_outside_program`. The reader refuses an unknown or repeated member, a null
  list entry, and a repeated entry (`run_image_entry_repeated`, on writing too). A stored trigger carries the spelling of each payload key's port term, resolved through
  a `WorkflowTypeVocabulary` on read.
- The machine builds the `WorkflowBlockContext` of a leaf from the run image and the program alone, with the services, block
  logger, options, clock and sandbox the 1.x executor takes, through the same builder the 1.x walk and a resumed wait use. The
  execution id and user come from the image, the node's types and output types from the program, `${previous}` reads from the
  image's live values, `${parameter}` from its parameters and the host namespaces from its trigger envelope; `${now}` reads the
  clock. No run-scoped `AsyncLocal` is set to build it or to run the block, and the context has no sub-canvas executor. The
  context is built from one per-leaf scope that also serves input binding, so the host namespaces are resolved once per leaf.
  A path that is no leaf of the program, a leaf inside a container and a block the host does not register are refused, as is
  an image of another program (`run_image_program_mismatch`). Every standard
  leaf block (Coalesce, Expression, Filter, Math, ParseJson, WaitForDuration, HttpRequest, Rethrow and the eight conversions)
  runs on that context and answers as on the 1.x executor. Out of reach here: TryCatch and the control-flow blocks are
  containers (machine containers and Try), SubWorkflow is flattened into its caller (sub-workflows), the durable sleep a host
  names in `DurableSleepBlockTypeIds` bypasses the block and parks the run (waits), and Rethrow is a leaf only inside a Try's
  catch, where the Try gives its exception meaning.
- The machine's pure step core and its leaf runner (experimental, `RWMACHINE001`, not wired into execution).
  `MachineCore.Start`, `Decide` and `Apply` take a program, a `MachineBlockPolicy` (the host's `IsIdempotent` answers and
  `RetryOnlyIdempotentBlocks`), the image and the time as a value; they do no I/O, read no clock and hold no state, and every image they write is settled on a leaf that can run or on the run's end.
  `Decide` answers `InvokeLeaf` (node, block type, timeout), `Wait` (a retry backoff, a run attempt's start or a leaf's own
  wait), `Advance` (an input the image and the time already determine: a wait timeout, the run deadline, the refusal to
  replay a leaf that is not idempotent) or `Finished` (completed with outputs, failed, cancelled or timed out). `Apply`
  takes `LeafStarted`, `LeafCompleted`, `LeafFailed`, `LeafTimedOut`, `LeafWaits`, `Woken`, `WaitTimedOut`,
  `RunDeadlineReached` and `Cancel`, and returns the new image with node-level events (`RunStarted`, `NodeStarted`,
  `NodeLogged`, `NodeWaiting`, `NodeWoke`, `NodeFinished`, `RunFinished`) that carry what `WorkflowExecutionStep` and
  `WorkflowExecutionLogEntry` record. It applies the four node error policies (`Skip` as a skipped set in the image), node
  retry with a doubling backoff and no jitter that waits as data, the node timeout, the absolute run deadline and the run
  retry policy with the 1.x backoff, and refuses to replay a started leaf whose block is not idempotent with
  `block_not_idempotent_during_recovery`. `MachineLeafRunner` binds a leaf's inputs from the image and the program through the
  1.x binding, runs the block, enforces the timeout on the host's `TimeProvider`, canonicalizes the outputs and maps a failure
  to its 1.x code; a block's own cancellation is a retryable block failure under the node's policy. Refusals are
  `MachineStepException`s whose `Code` names them: `machine_instruction_not_executable` (also refused when a run starts), `machine_image_not_settled`,
  `machine_image_pending_mismatch`, `machine_input_not_expected`, `machine_leaf_not_due`, `machine_timeout_not_due`,
  `machine_deadline_not_due`, `machine_wait_not_due`, `machine_recovery_not_idempotent`, `machine_resilience_not_applicable`
  (a retry delay or timeout longer than one day, or later than any instant, refused when the run starts),
  `machine_block_not_registered`. A leaf failure carries its own code: `machine_block_suspends` for a block that asks to suspend, which ends the run and is never attempted again, and `wait_timed_out` for a wait past its timeout. A failure 1.x never retries at run level (a definition the engine cannot run) is not retried here either.
  `RunImage` gains `Ending`, `Run` (the run's timeout and retry policy), the start time of a started leaf and of a leaf's
  first attempt; the reader refuses an image that lacks any of them.
- `ReeveWorkflow.Machine.Testing`, an experimental package (`RWMACHINE001`) for tests of the machine core; it takes no test
  framework and persists, owns and wakes nothing. `MachineWorld` holds a compiled workflow, a fake clock, the run's start and
  factories for the block registry, the helper resolver and the service provider, which are called again for every process and for
  the 1.x executor. `MachineReferenceDriver` runs Decide, the leaf runner and Apply in memory, moves the clock to the wake time of a
  backoff or attempt wait, refuses a wait with no wake time (`machine_driver_wait_never_ends`) or one before the clock
  (`machine_driver_wake_in_the_past`), and refuses a run that takes more than `MachineDriverOptions.MaxSteps` decisions
  (`machine_driver_step_limit`). Every leaf, and every 1.x walk, runs on the calling thread: a queue-owning synchronization context is current while it
  starts, then the harness drains the queue and, while the run has not completed, moves the fake clock to the next due timer of any kind and drains again.
  Before the clock moves, the harness refuses the run (`machine_driver_left_the_pump`) if it has seen a callback posted or sent from another thread,
  a world timer created, changed or disposed from another thread, the world's clock read from another thread, or the run complete on another thread after it
  started; a run that waits with no timer due is refused (`machine_driver_leaf_stuck`, `machine_driver_one_x_stuck`). Nothing else is detected. After a
  block's first await there is no context, so a plain await of anything that is not a world timer or a token registration (`Task.Yield`, `Task.Run`,
  `WaitAsync`, a service that does I/O) continues on the thread pool and the result is undefined, possibly a spurious timeout; `Task.Delay` with a token
  completes on the pool when the token is cancelled. A block run under the harness must complete synchronously, wait on the world's `TimeProvider`, or wait on
  its own token through a registration. Real pooled plugin blocks and I/O-backed services cannot run under the harness; use fakes. A program in which the
  run's deadline cancels a 1.x retry delay or a 1.x durable sleep has an undefined 1.x result and is left out of the differential.
  `MachineHarness.CutAnywhereAsync` runs a `MachineScenario` once without a break and then again for every persist point (after every
  applied input, including the point after a leaf is started and before its block runs): it writes the image to JSON, drops everything
  else, boots a fresh process and core, and drives the run to its end from the image alone. Every cut is resumed at the instant it was
  cut; a cut that the continuous run follows with a wait is also resumed strictly inside that wait; a crash in the middle of a leaf is
  also resumed one second later (or half the time left to the run's deadline, and skipped when the continuous run ended at its deadline). The outcome, the events, the final image and the effects
  each recording block counted must equal the continuous run's. At a crash in the middle of an idempotent leaf the events gain exactly one
  `NodeStarted` with `Recovered` set, and that step starts at the resume instant (every later event moves with a later resume); a leaf that
  is not idempotent must end the run `block_not_idempotent_during_recovery`, with the events and the final image the reference core derives
  for that image, which is exactly one `RunFinished` with the recovery failure and no leaf started or finished, and its effects unchanged. `MachineHarness.DifferentialAsync` runs the same compiled workflow on the 1.x graph executor and
  its run-attempt rules and compares the outcome, the number of attempts, the result outputs and, for every attempt, the steps and log
  entries. A difference that is intended is passed by name as a `MachineIntendedDifference` that states the lines each side shows for one
  node (or the outcome line); one the machine does not show, one 1.x does not show, and one where the two agree are refused. The wall-clock time 1.x
  writes into an emitted error is not compared, and a failure 1.x does not name a node for is compared without the machine's node. 1.x
  runs with Polly's retry randomizer fixed at 0.5, so its retry delays are repeatable; the machine applies the un-jittered delay, so a program whose run deadline falls between the two schedules must name the difference. A run that a block suspends ends as suspended on the 1.x side and is not attempted again. A failed check throws a
  `MachineHarnessException` that names the scenario, the cut and the step and shows the first difference. `RecordingBlock` counts its effect in a
  `RecordingLedger` keyed by run and node, with scripted failures, outputs and hangs. `ReeveWorkflow.Machine` makes its internals visible to it.
  `MachineWorld` takes a `cancellation` token that stands for the caller cancelling the run: the reference driver applies `Cancel` when it is
  cancelled and the 1.x walk is cancelled by it; the scenario factory creates a fresh source on every `Create()`. The differential also compares, for every attempt,
  the message of the run ending (`MachineDifferenceFacet.Message`): 1.x's journal message, or none, against the `RunFinished` message, or none. `RecordingLedger.Calls` and
  `Effects` are the methods `CallLog()` and `EffectCounts()`, because each copies a collection.
- `MachineLeafMode` and `MachineWorld.LeafMode` (`WithLeafMode`, or the constructor argument; an undefined value is refused with an
  `ArgumentOutOfRangeException`), experimental (`RWMACHINE001`): a world runs its leaves `Pumped` (the default) or `Awaited`. The world chooses the mode, and the
  harness never falls back from one to the other. `Pumped` runs every leaf and the whole 1.x walk on the harness's thread and moves the clock to the next due timer
  whenever the run waits; a hop off the thread that the pump can see is refused with `machine_driver_left_the_pump`, a wait with no timer due with
  `machine_driver_leaf_stuck` or `machine_driver_one_x_stuck`, and a hop it cannot see gives an undefined result, possibly a spurious timeout. It is the mode for
  blocks that complete synchronously, wait on the world's `TimeProvider` or on their own token, and for any program that exercises a node or run timeout.
  `Awaited` is for blocks that do real asynchronous work (`Task.Run`, `Task.Yield`, a socket, a database, a pooled plugin block): the driver starts each leaf on
  the calling thread with no synchronization context and awaits it normally, and the 1.x walk is awaited the same way. The fake clock never moves while a leaf or
  the 1.x walk runs a block. It moves only between steps: on the machine the driver sets it to the wake time of a wait; on 1.x the harness sets it to the due time
  of the earliest live timer the 1.x executor itself created for a delay (Polly's retry delay), which it tells apart because the executor reads the world's clock
  through a view of its own, as the leaf runner does. Awaited mode never fires a timeout. The runner's node-timeout timer and the executor's node and run timeout
  timers exist and stay silent; a wait that reaches the run's deadline (any wait on the machine, any delay on 1.x whose due time is at or after a live timeout
  timer) is refused with `machine_driver_awaited_timeout_needed`.
  Nothing that runs in a leaf (the whole leaf run on the machine, including binding, helper reads, block factories and the sandbox; the whole walk on 1.x) may
  create a timer of the world's clock with a due time, or give an existing one a due time, other than the runner's node-timeout timer and the executor's retry
  delays, timeouts and run deadline. A timer created through the runner's view that is not a cancellation timer is refused as well, because the runner's only
  timer is one. The executor's view cannot be checked that way, because the executor's own timers are of both kinds; so the options factory may use the
  `TimeProvider` it receives only as the options' `TimeProvider`, never for a resolver's own waits. The first such timer is recorded when it is created and the
  leaf is refused with `machine_driver_awaited_leaf_waits_on_the_clock`, naming that leaf (on 1.x the walk), even if the timer was disposed and the leaf
  completed; a guard on the world's clock around fast I/O is therefore refused too. The driver accepts a leaf only when the leaf has completed and no operation on
  a world timer is still in progress on any thread, so a timer the leaf's own awaited work creates is always seen before the leaf is accepted, and the verdict
  does not depend on thread timing. Work a leaf leaves running without awaiting it, and the world's factories (blocks, helpers, options, services) that the
  driver calls while it boots a process between steps, are different: their timer is refused by when it is created. Created while a leaf runs, it is refused as
  that leaf's (`machine_driver_awaited_leaf_waits_on_the_clock`); created after the driver accepted a leaf and before it closed the leaf's window, or while no
  leaf runs (on the machine between leaves, on 1.x between attempts and after the walk, in the cut-anywhere harness between the cut and a later resume), with
  `machine_driver_awaited_timer_outside_a_leaf`, checked at every decision, before the driver or the 1.x runner returns, and before every clock move between runs;
  still live when the clock is about to move past its due time, with `machine_driver_awaited_advance_fires_a_timer`. That last check runs before every clock move
  in awaited mode: a wait on the machine, a delay and the run-attempt backoff on 1.x, and the later resume of the cut-anywhere harness. A timer created after the
  run or the 1.x attempts ended is not seen.
  The world's `Cancellation` is for a block to cancel. Cancelling it from outside a block while an awaited 1.x walk runs is outside the `MachineWorld` contract,
  and its outcome depends on timing. The one case the harness names is a delay of the 1.x walk cancelled after the harness chose to move the clock to it and
  before the clock got there: it is refused with `machine_driver_awaited_wait_cancelled`, because the clock would have moved past the instant the walk went on
  from. A block that cancels the world in the attempt that follows a retry delay is not refused.
  Under awaited mode a host service's timestamps are frozen by default: host services that leaves use must take a pinned `FakeTimeProvider` that is not the
  world's, handed in through the world's services factory, for their own guards and timeouts (not `TimeProvider.System`, which would put wall-clock values into
  outputs), and a `now` read from it stays where it was pinned. A host service that needs both timestamps that follow the world's clock and guards of its own
  takes two providers, for example `MachineWorld.Time` registered as the plain `TimeProvider` service for the timestamps and the pinned one as a keyed service
  (`AddKeyedSingleton<TimeProvider>("guards", pinned)`, resolved with `[FromKeyedServices("guards")]`) for the guards. The 1.x walk applies Polly's jittered retry
  delay and the machine the un-jittered one, so under awaited mode a program whose jitter changes whether a wait reaches a deadline is refused with
  `machine_driver_awaited_timeout_needed` on one side only; run such a program pumped. The options factory of a world in awaited mode must build options that
  read the `TimeProvider` it is given; one that caches its first result is refused with an `ArgumentException`. A leaf that moves the world's clock itself is
  refused with `machine_driver_awaited_clock_moved`, and a program with a block whose factory says `CanSuspend` is refused before anything runs with
  `machine_driver_awaited_block_can_suspend`. Not detected: a leaf that waits for its node timeout on its own token creates no timer and hangs until the test's
  hang guard, a resolver that waits on the executor's view, and a block that reads a clock other than `MachineWorld.Time`.
- The machine's leaf cancellation rule is one rule: every `OperationCanceledException` or `TaskCanceledException` raised anywhere inside one leaf's run while the
  caller has not cancelled (the block body, the helper read, a host namespace lookup or the sandbox while the leaf's scope is built) is a retryable failure under the node's error policy, and
  the caller cancelling still ends the run cancelled. The helper read keeps the 1.x refusal shape and the inputs bound so far. 1.x lets such a cancellation escape the node's error policy and end the run cancelled, and
  retries only a `TaskCanceledException` a block throws, besides `TimeoutRejectedException` and `HttpRequestException`; the machine retries all of them.
- Waits in the machine core, and the additive leaf wait contract in `ReeveWorkflow.Abstractions` (`RWMACHINE001`). A block whose plugin implements
  `IWorkflowLeafWaits` answers `ExecuteOrWaitAsync` with `WorkflowLeafAnswer.Done(outputs)` or `WorkflowLeafAnswer.Wait(request)`: `WorkflowWaitTrigger` (keys, with a `WorkflowWaitCheck`
  it is a predicate wait), `WorkflowWaitUntil` (the 1.x Sleep kind, time and duration) or `WorkflowWaitRecheck` (an interval, where null means the recheck interval the host gives `MachineLeafRunner`, which the host takes from the waker's poll interval; check; keys), each with the block's own
  data as canonical JSON text and, on a trigger and a recheck, a timeout. The 1.x `ExecuteAsync`, `WorkflowSuspendException`, the suspension rows, the waker and the resumer are
  untouched. The run image holds the wait (`RunImageWaiting`: node, spec, start, next check, the masked inputs the step will record); the step core answers `ResumeLeaf` when a time, a
  timeout or a recheck is due, `MachineLeafRunner.ResumeAsync` (which refuses a time, a timeout or a recheck that is not due yet, `machine_wait_not_due`) and `DeliverAsync` build the wake's outputs through the block's `IWorkflowResumedOutputs` (or the 1.x fallback
  outputs), evaluate a template or predicate check as the waker does, and answer `Woken`, `WaitTimedOut`, `WaitRechecked` or `WakeFailed`; nothing but the caller's token bounds that call, as 1.x builds a wake's outputs before the resumed segment arms any timeout, and a wake, a recheck and a wake's failure carry the instant the call began (`AskedAt`; `WaitTimedOut` has none), at which the core judges the wait's own timeout and whether a recheck or a time was due, while `WakeFailed` also says what it answers (`Due`), as the 1.x waker decides between a wake and a timeout from the time it read before it built the outputs; a `LeafFailed` for a leaf that waits and a `WakeFailed` for one that does not are refused with `machine_input_not_expected`, and an answer to a wait with an instant before the wait began or after the core applies it is refused with `machine_wake_asked_outside_the_wait`; a recheck is asked again an interval after the last check began, or at once when that has passed, as 1.x starts each pass a poll interval after the last pass began; a timeout completes the node with the outputs of a timed-out wait, as in 1.x. A durable sleep
  (a block in `DurableSleepBlockTypeIds`) is lowered to a wait with its 1.x outputs computed when it parks; its body is never run, the run's, a container's and a call's deadlines stay live while it sleeps,
  and `machine_durable_sleep_not_lowered` and `machine_wait_in_region` are gone. A wait is allowed inside containers, a Try and a called workflow. While a contract block waits no deadline is enforced, and
  at the wake the run deadline and every open region's deadline start again at the instant the core applies the wake's answer, after the call that built it (`wait-deadlines-restart-at-the-wake`: equal to 1.x for the run, containers and Try; a call gets its window again where 1.x leaves none after a park). A
  run retry after a wake restarts from that wake with a fresh attempt budget (`RunImageRestartPoint`, kept only for a run with a run retry; attempts are numbered run-wide, `segment-attempts-numbered-run-wide`). A wake that faults is built once, as in 1.x: the restart point carries the fault (`RunImageRestartFault`), and every attempt of the resumed segment applies that fault again under the node's error policy, without running the block and without parking it again; every attempt records the node's step with the inputs the park observed and logs again, as 1.x does (the warning that a retry count is not used included, which 1.x also logs again after each wake), and a replay never starts the segment's attempt budget again. Nothing of a run's next attempt happens before its retry backoff is over: the run waits for it (`RunImageRestarting`, which holds the failure of the attempt before and the time the next one may begin at; `Decide` answers a `Wait` of kind `Attempt` and then `RunRestarted`, refused before it is due with `machine_attempt_not_due`), no deadline is enforced while it waits, and the attempt's `RunStarted`, its run deadline, the windows of the regions it restores, the replay and the settle all start when it begins, however late that is, as 1.x starts the next attempt's timeout after its delay. A cancel during that backoff ends a run that never parked as its failed attempt ended, with that attempt's count and no further event, as 1.x returns the failed attempt's ending when the caller cancels its backoff; after a wake it ends the resumed segment cancelled in the next attempt, with no run deadline armed for it, as 1.x does. A run that parked restarts from its last wake whatever fails after it. The restart fault holds the code, category, message, exception type, stack trace and observed inputs and no flags, because a replayed fault is never retried by the node, never escapes its policy and may be attempted again by the run; one on a leaf whose block does not wait by contract is refused with `machine_restart_fault_invalid`. A failure that answers a wait's timeout, and `ResumeAsync` with `MachineDue.TimedOut`, are refused on a wait without a timeout and before the timeout is due (`machine_wait_not_due`).
  A block that throws the 1.x suspend exception without the contract is still refused (`machine_block_suspends`). The reference driver holds waits and `MachineDelivery`s in memory,
  applies `Cancel` instead of a failure a leaf answers after the caller cancelled while it ran when that failure would end or restart the run, as 1.x lets the caller's cancel decide the ending over what the walk threw, and applies a failure the node's policy or a container's own policy takes as it is, so the run completes when no leaf follows and ends cancelled before the next leaf, as the 1.x walk goes on until it observes the cancel (a failure a Try's handler takes ends the run cancelled before the first Catch leaf, under `try-swallows-run-cancellation`), and refuses a wait nothing wakes (`machine_driver_wait_never_ends` and `machine_driver_wait_not_woken`). Named differences from 1.x: `durable-sleep-body-is-never-run`,
  `unreadable-resume-value-fails-the-run`, a wait with no timeout on `Until`, `cancel-while-waiting-leaves-no-step`, the park payload cap left to the driver, `suspend-config-invalid` for a trigger wait with no key
  and a timeout that is not positive, `timeout-ignores-the-delivery-that-arrives-with-it`, `sleep-outputs-checked-at-the-park`, `contract-until-records-the-node-once` (for a contract `Until`, 1.x records the woken node a second time, an extra step `{"DurationMs":null}` and the log "completed with 3 outputs after its parked sleep"; the machine records it once), `cancelled-resume-read-fails-the-node` (a cancellation that is not the run's own, raised while a wake's outputs are built, by the block's `ResumedOutputs` or the helper read made for it, fails the node under its policy with `block-failed`; 1.x leaves the row taken and the run stranded), `callee-replay-records-the-callee-step` (when a wake inside a called workflow faults and the run retries, the machine records the callee leaf's Failed step and its error log again on every later attempt, at node path `call/w@callee`; 1.x records them once, in the child run's resumed segment, and repeats only the caller's failed call step) and `failure-after-caller-cancel-records-no-step` (when the caller cancels while a leaf runs and the block then throws an error that is not a cancellation and that no policy on the way takes, so it would end or restart the run, both end the run cancelled with the same attempt count; 1.x first records a Failed step and an error log for the leaf and the containers the failure escapes, the machine records none of them) and `parked-run-refused-after-program-change` (1.x resumes a parked run after a plugin update changed the shape of one of its blocks, after the ownership of a callee moved, or after a release changed lowering; the machine refuses the run's image with `run_image_program_mismatch`, because the program it was parked on is not the program it would resume on). Pure refactors in `ReeveWorkflow.Core` share the wait outcome JSON, the resumed-output fill and mapping
  and the sleep duration read.
- A leaf runner refuses a driver defect before the leaf runs instead of answering it as a failed leaf: a node that is no leaf of the program is `machine_context_not_a_leaf`, and an image of another program is `run_image_program_mismatch`. `MachineBlockFacts` and `MachineBlockPolicy` have no default for any member, and `MachineLeafRunner` refuses options without a `TimeProvider` (the runner stamps wake instants with it and the driver applies them with its own clock). A `NodeLogged` message is cut to 4,000 characters in the core, as 1.x cuts a log entry.
- `MachineRunStart.StartChain` carries the ids of the workflows whose starts led to the run, oldest first, exactly as the host gives them. The machine neither reads nor checks it: the run image holds it (`RunImage.StartChain`), every `RunStarted` carries it with the trigger id (read from the image's trigger envelope, `run_image_value_unreadable` when that does not read), and every leaf context, a callee's included, reads it as `WorkflowBlockContext.StartChain`, which is null for the 1.x executor and empty for a machine run started with no chain. A host that limits chains keeps both of its checks itself. Reeve-visible difference `script-chain-survives-a-park`: the chain survives a park and a recovery on the machine, where a host that keeps it in an async local loses it in a resumed segment on 1.x.
- The machine's inputs, events and outcome are plain data. `LeafCompleted`, `Woken`, `WaitTimedOut`, `Completed.Outputs` and `RunFinished.Outputs` carry the canonical JSON of the outputs by port (`RunImageCanonicalValues` and `RunImageValues.Canonicalize` are internal), and `RunImageValues.ReadRunOutputs(program, outputs)` reads the outputs of a finished run back as typed values, an output the root workflow does not declare as the plain value 1.x reads an untyped answer as. The inputs the history records are masked and cut once, per value, at the host's `MachineBlockPolicy.MaxPayloadValueBytes` (the runner cuts a leaf's inputs with the options' value, which `PolicyFor` copies into the policy; the core cuts the inputs of a container or a call with the policy's value), `NodeFinished.Inputs`, `LeafCompleted.ObservedInputs`, `LeafFailed.ObservedInputs`, `LeafTimedOut.ObservedInputs` and `LeafWaits.ObservedInputs` are JSON maps with no default, and a driver writes them as given and never sanitizes them again; a driver that writes a step or execution row cuts the outputs with `PayloadSanitizer.SerializeAndSanitize`, as 1.x does. A leaf's recorded inputs of a secret-values input show as the 1.x step shows them. A container or a call whose block declares an input of secret values is refused at start with `machine_secret_input_not_maskable`, because the core cannot mask it. The refusal applies to a block whose factory the machine accepts, which in practice is a call factory derived from SubWorkflow; a factory it does not accept is refused first, with the factory codes; a policy must come from `PolicyFor` of the runner that runs the program. `MachineNodePath` serializes as the run image writes a node path: an array of `{"node","branch"}` segments in camelCase. The events, inputs and outcome that hold lists or maps, the wait specs compare by value: lists by element and maps by key and canonical text. `RunImage` and `MachineStep` have no value equality; a caller that compares two images compares the JSON `RunImageSerializer.Serialize` writes, and one that compares two steps compares their events and their images that way. `MachineHarness.DifferentialAsync` refuses a world that starts with a start chain, because 1.x has none. The run image refuses a missing start chain, a note with no node id or block type id, and a trigger envelope with no readable trigger id when it is written and when it is read. A `MachineLinkedStart` is good for exactly one run start.
- The machine's instruction set (`MachineInstruction` and every instruction type), `MachineProgram.Instructions` and `Liveness`, `MachineLiveness`, `MachineValueKey`, `MachineLowering`, `MachineBlockPolicy.For` (a runner's `PolicyFor` is the way to a policy), `RunImageValues.Trim`, `Canonicalize`, `CanonicalizeParameters`, `CanonicalizeTrigger` and `ReadLiveValues` are internal. `MachineOutcome` is closed, and `Completed`, `Failed`, `Cancelled` and `TimedOut` are nested in it. `Wait.Spec` is null for a retry backoff and for the wait before a run's next attempt, and set for a leaf's wait.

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

[Unreleased]: https://github.com/reeve-iot/reeve-workflow/compare/v1.3.0...HEAD
[1.3.0]: https://github.com/reeve-iot/reeve-workflow/releases/tag/v1.3.0
[1.2.0]: https://github.com/reeve-iot/reeve-workflow/releases/tag/v1.2.0
[1.1.2]: https://github.com/reeve-iot/reeve-workflow/releases/tag/v1.1.2
[1.1.1]: https://github.com/reeve-iot/reeve-workflow/releases/tag/v1.1.1
[1.1.0]: https://github.com/reeve-iot/reeve-workflow/releases/tag/v1.1.0
