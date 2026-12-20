# Architecture

How reeve-workflow is built, for contributors and for people who want to embed it. What an operator
configures and sees is in [operations/](../operations/README.md); the types and findings the library reports are in
[reference/](../reference/port-types.md).

## What it is

reeve-workflow is a workflow-graph engine in two halves that ship separately. Four npm packages model and edit a
graph. Fourteen NuGet packages (.NET 11) check and execute one. Either half works without the other: the editor
runs against any server that speaks its HTTP surface, and the engine runs with no editor at all.

It is a library, not an application. It has no server of its own, no design system and no domain. A host supplies
the domain: port types, blocks, pickers, authorisation, persistence choices and cluster backends. Devices, rooms,
users, tenants and the choice of database cluster are out of scope. It is the workflow engine of the Reeve
home-automation platform, but nothing in it is specific to home automation.

## The two halves

The TypeScript packages:

| Package | What it holds |
|---|---|
| `@reeve-iot/workflow-core` | Graph model, port-type registry, editor store, validation, the stored-document reader. Headless: no design system, no network calls. |
| `@reeve-iot/workflow-mui` | The canvas, block nodes, palette, port tables and dialogs, built on MUI. Re-exports `core`. |
| `@reeve-iot/workflow-client` | Typed calls to the HTTP surface, generated from the surface the server publishes. Holds no state. |
| `@reeve-iot/workflow-adapters` | Implements the seams `core` declares (vocabulary, catalogue, persistence, references) over `client`. |

`core` imports neither `client` nor `adapters`, and `mui` imports neither of them either. `client` is the only
package that talks to a server. `adapters` is the only one that depends on both halves of the editor stack.

The .NET packages:

| Package | What it holds |
|---|---|
| `ReeveWorkflow.Abstractions` | The block SDK: block factories and contexts, port types and terms. A plugin that contributes blocks references this alone. |
| `ReeveWorkflow.Core` | The engine: compiler, expression language, graph walk, admission, recovery, parking, the waker. |
| `ReeveWorkflow.DependencyInjection` | The builder an add-on hangs its own `AddX()` on. |
| `ReeveWorkflow.EntityFrameworkCore` | The library's own `DbContext`, the stores, `AddWorkflows`, the hosted service that resumes runs. Provider-agnostic. |
| `ReeveWorkflow.EntityFrameworkCore.PostgreSql` | The PostgreSQL schema and migrations, with a TimescaleDB hypertable for execution steps. |
| `ReeveWorkflow.AspNetCore` | The executor's HTTP surface: reading and running workflows. |
| `ReeveWorkflow.Editor` | The write side: create, version, draft, publish, roll back. The executor does not reference it. |
| `ReeveWorkflow.History` | Scheduled sweeping of run history and superseded versions. |
| `ReeveWorkflow.Debug` | Breakpoints, stepping and state snapshots over a running graph. |
| `ReeveWorkflow.Blocks` | The opt-in standard blocks: branches, loops, Try/Catch, conversions, arithmetic, JSON, HTTP, sub-workflow, waits. |
| `ReeveWorkflow.Redis` | Cluster seams over Redis: run-slot gate, fire de-duplication, signal transport. |
| `ReeveWorkflow.Npgsql` | Cluster seams over PostgreSQL advisory locks: the run lock and the leader gate. |
| `ReeveWorkflow.Machine` | Experimental (`RWMACHINE001`), not wired into execution: lowers a compiled workflow to a flat instruction list (an `IfElse`, `IfPresent`, `WhileLoop`, `ForLoop`, `IterateOver` or `TryCatch` node at any depth becomes an evaluation leaf that binds its inputs, a region with the node's error policy, retry and timeout, and jumps and loop instructions over its bodies; any other node with sub-canvases is refused by name with `machine-container-not-lowered`; a `TryCatch` node is lowered to try, catch and finally parts with a handler table in the program and the active handlers, each with the error Catch reads and how Catch ended, in the run image: a failure that leaves a node under `FailWorkflow` goes to the nearest enclosing handler or region, a Rethrow reaching a Try is caught by that TryCatch's Catch and its Finally runs (1.x ends the run there), the timeout of the TryCatch node during Try is the Try error and Catch and Finally run with it cleared, a run deadline or cancel ends the run without Catch or Finally, a timeout of the node during Catch or Finally fails it with its timeout (retried), a container around a Try fails with its own timeout, a block's own cancellation in Try is a failure of the leaf under its policy, a failure that escapes every policy and is not a Rethrow inside Catch or Finally ends the run at once (1.x still runs Finally), a handler is dropped when a region around it restarts, and a handler that does not fit the instruction pointer is refused with `machine_image_handler_mismatch`, and a try layout that does not form handlers with `machine-try-layout-malformed`; a region retried restarts its body, a container repeating an ancestor's id or nested more than ten deep fails its region when its body is entered, and a frame stack that does not fit the instruction pointer, a loop frame that is not one the machine wrote or a retry backoff away from its region's entry is refused with `machine_image_frame_mismatch`; lowering also refuses a lowered type declared with other sub-canvases (`machine-container-shape-unexpected`), a node id starting with `$` (`machine-node-id-reserved`), and, at start, a container whose factory is not the one of the standard blocks (`machine_container_factory_not_standard`)) with per-instruction liveness and a program fingerprint, and the run image: a run's whole state as plain JSON (`reeve.run-image/1`) whose values are the 1.x persisted-value codec's canonical form, with its size reported and no cap, the context of a leaf, built from the image and the program through the builder the 1.x walk uses, and the step core, whose inputs, events and outcome are plain data (outputs are canonical JSON that `RunImageValues.ReadRunOutputs` reads back typed; the inputs a step records are masked and cut once per value at the host's `MaxPayloadValueBytes`, by the runner for a leaf and by the core for a container or a call, whose block may declare no input of secret values, which `machine_secret_input_not_maskable` refuses at start): `Decide` and `Apply` as pure functions of a program, the host's block facts, the image and the time, with the leaf runner that binds, runs and canonicalizes one leaf (a cancellation raised in a leaf's run while the caller has not cancelled is a retryable failure under the node's error policy; the caller cancelling is rethrown), and the node-level events that carry the 1.x history. Lowering refusals carry kebab-case `machine-*` codes (`machine-container-not-lowered`, `machine-subworkflow-not-linked`); step refusals carry snake_case `machine_*` codes, among them `machine_block_cannot_wait`, `machine_wait_spec_invalid` and `machine_wait_already_timed_out` for waits, and `machine_context_not_a_leaf` when a leaf runner is asked to run a node that is no leaf; the leaf runner refuses an image of another program with `run_image_program_mismatch` instead of failing the leaf, and one clock rules the machine: the runner stamps wake instants with its options' `TimeProvider` (required) and the driver applies them with its own clock, which must be the same; run-image refusals carry snake_case codes: `output_not_canonical`, `run_image_program_mismatch`, `run_image_format_unknown` and the other `run_image_*` codes. a leaf may wait (the additive `IWorkflowLeafWaits` contract in `ReeveWorkflow.Abstractions`: trigger, until and recheck waits that the run image holds, woken through the leaf runner in a call bounded only by the caller's token, with the wait's own timeout, and whether a time or a recheck was due, judged at the instant that call began, a recheck asked again an interval after the last check began (at once when that has passed, as 1.x passes run at a fixed rate), and the run and region deadlines starting again when the core applies the wake, with a durable sleep lowered to a wait and a run retry restarting from the last wake, where a wake that faulted is built once and its fault is applied again under the node's error policy on every attempt of the resumed segment; named differences from 1.x: `contract-until-records-the-node-once`, `cancelled-resume-read-fails-the-node`, `callee-replay-records-the-callee-step`, `failure-after-caller-cancel-records-no-step`, no step or error log for the leaf and the containers the failure escapes when the caller cancelled while the leaf ran, and `parked-run-refused-after-program-change`, a parked run whose program changed (a block's shape, a callee's owner, the lowering) is refused with `run_image_program_mismatch` where 1.x resumes it), and `MachineLinker` links a root workflow with the workflows it calls, from the versions of the run's manifest and a host's `IMachineCalleeSource`, into one program in which each callee is lowered once and a SubWorkflow node is a region around a call instruction (the call frame is in the run image, `RunImageCallFrame`) that the callee's return instruction ends; `ILinkGate` is the host's seam, asked last (after the start refusals of the linked program) and at start only, and a run starts only from the `MachineLinkedStart` that `LinkStartAsync` returns (`MachineLowering` is internal, and `LinkResumeAsync` returns a program that cannot start); a Rethrow, `NodeLogged.CallStackJson` and `IterationIndex` cross the call boundary as described in the changelog. |
| `ReeveWorkflow.Machine.Testing` | Experimental (`RWMACHINE001`), for tests only, and it takes no test framework: an in-memory reference driver (`MachineReferenceDriver`) that loops Decide, the leaf runner and Apply over a fake clock, runs each leaf on the calling thread and moves the clock to the next due timer whenever a run waits, refusing a run that leaves the thread in the ways it can detect (a post from another thread, a world timer or the clock touched from another thread, the run completing elsewhere); a block must complete synchronously, wait on the world's `TimeProvider`, or wait on its own token through a registration, and pooled or I/O-backed blocks cannot run under it, bounds a run by a step limit, and persists, owns and wakes nothing; the cut-anywhere harness (`MachineHarness.CutAnywhereAsync`), which cuts a run at every persist point, writes the image to JSON, drops everything else, boots a fresh process (block registry and helper resolver built again) and core, resumes at the cut instant, inside a following wait and after a crash in the middle of a leaf, and requires the same outcome, events, final image and effects; the "resumed later" variant is capped below the slack of an open region's deadline and skipped unless the region is left before its deadline, and the events of a region open at a crash cut keep the instant the region began; in awaited mode a wait that reaches a region deadline is refused like one that reaches the run's deadline; the differential check (`MachineHarness.DifferentialAsync`) against the 1.x executor, which compares the outcome, the run-ending message of every attempt that 1.x journals, the steps and the log, with named `MachineIntendedDifference`s that state what each side shows; a world's `Cancellation` token stands for the caller cancelling the run, which the driver applies as `Cancel` (in place of a leaf's failure only when that failure would end or restart the run) and 1.x sees as its walk token, though the `Cancelled` ending the driver gives a cancel while a wake's outputs are built is not the contract: a host stop or a cancel at that point must leave the run parked, as 1.x does; and a recording block with its ledger. Harness failures are `MachineHarnessException`s; driver refusals carry `machine_driver_*` codes. A world runs its leaves in one of two modes, chosen by the world (`MachineWorld.LeafMode`) and never entered by fallback. `Pumped` (the default) is the mode just described, and awaited mode does not change it: a hop off the thread that the pump can see is refused with `machine_driver_left_the_pump`, a wait with no timer due with `machine_driver_leaf_stuck` or `machine_driver_one_x_stuck`, and a hop it cannot see gives an undefined result, possibly a spurious timeout; it is the mode for a block that completes synchronously, waits on the world's time or on its own token, and for a program that exercises a node or run timeout. `Awaited` is for blocks that do real asynchronous work (`Task.Run`, `Task.Yield`, loopback or database I/O, pooled plugin blocks): the driver starts each leaf on the calling thread with no synchronization context and awaits it normally, the 1.x walk is awaited the same way, and the fake clock never moves while a leaf runs. It moves only between steps: on the machine to the wake time of a wait, on 1.x to the due time of the earliest live delay timer that the 1.x executor created through its own view of the world's clock (Polly's retry delay). Awaited mode never fires a node or run timeout: the runner's and the executor's timeout timers stay silent, and a wait that reaches the run's deadline or a live timeout timer is refused with `machine_driver_awaited_timeout_needed`. If anything that runs in a leaf (the whole leaf run on the machine, the whole walk on 1.x) creates a timer of the world's clock with a due time, or gives one a due time, other than the runner's node-timeout timer and the executor's retry delays, timeouts and run deadline, the first such timer is recorded when it is created and the leaf is refused with `machine_driver_awaited_leaf_waits_on_the_clock`, even if the timer was disposed and the leaf completed. A timer the runner's view creates that is not a cancellation timer is refused the same way; the executor's view cannot be checked so, so the options factory may use the `TimeProvider` it receives only as the options' `TimeProvider`. The driver accepts a leaf only once it has completed and no operation on a world timer is in progress on any thread, so the verdict on what a leaf's own awaited work does never depends on thread timing. A timer created by work a leaf left running, or by one of the world's factories while a process boots, is refused by when it is created: as that leaf's while a leaf runs; with `machine_driver_awaited_timer_outside_a_leaf` when it lands after the leaf was accepted or while no leaf runs (machine between leaves, 1.x between attempts and after the walk, harness between the cut and a later resume), checked at every decision, before the driver or the 1.x runner returns and before every clock move between runs; with `machine_driver_awaited_advance_fires_a_timer` if it is live when the clock is about to move past its due time, which is checked before every clock move in awaited mode; and not at all after the run or the 1.x attempts ended. The world's `Cancellation` is for a block to cancel; cancelling it from outside a block during an awaited 1.x walk is outside the `MachineWorld` contract and its outcome depends on timing, and a 1.x delay cancelled after the harness chose to move the clock to it and before the clock got there is refused with `machine_driver_awaited_wait_cancelled`. Under awaited mode a host service's timestamps are frozen by default: a host service that leaves use takes a pinned `FakeTimeProvider` that is not the world's, through the world's services factory, for its own guards (not `TimeProvider.System`, which would put wall-clock values into outputs), and a `now` read from it stays where it was pinned. A service that needs both timestamps that follow the world's clock and guards of its own takes two providers, for example `MachineWorld.Time` as the plain `TimeProvider` service and the pinned one as a keyed service (`AddKeyedSingleton<TimeProvider>("guards", pinned)`, resolved with `[FromKeyedServices("guards")]`). Polly's jitter on 1.x against the machine's un-jittered delay can turn a wait that reaches a deadline on one side only into a one-sided `machine_driver_awaited_timeout_needed`; run such a program pumped. An options factory that does not read the `TimeProvider` it is given is refused with an `ArgumentException`, and an undefined leaf mode with an `ArgumentOutOfRangeException`. A leaf that moves the clock itself is refused with `machine_driver_awaited_clock_moved`, and a program with a block that `CanSuspend` and does not implement the leaf wait contract with `machine_driver_awaited_block_can_suspend`; the reference driver also holds waits and `MachineDelivery`s in memory. A leaf that waits for its node timeout on its own token creates no timer and hangs until the test's hang guard; a resolver that waits on the executor's view and a block that reads a clock other than `MachineWorld.Time` are not seen either. A world takes the workflows its root calls (`WithCallees`, each with its own workflow and version id), and the harness follows a callee node by the chain of call sites. The differential against 1.x refuses a world that starts with a start chain, because 1.x has none. |

Dependencies point one way, from the packages that do the work toward the ones that only describe it. `Abstractions`
depends on logging abstractions only, `DependencyInjection` on the dependency-injection abstractions only, `Core` on
`Abstractions`, and everything else on `Core` or the EF Core package. The build rejects a reference a project is not
allowed to have.

Both halves live in one repository because the server's published endpoints are the generator input for
`@reeve-iot/workflow-client`, and a repository boundary would let the two drift. Most files in `contracts/`
(validation corpus, stored-document grammar, port-type assignability, refusal codes and others) are read by both
test suites, so the editor's rules and the engine's rules are measured against the same vectors. The `$note` at the
top of a file names the tests that read it.

## The life of a workflow

**Edit.** The editor store holds one definition per editor instance and validates it with a mirror of the engine's
rules, so it never decides a rule of its own. The host saves the definition through the
Editor package, directly or through the typed client.

**Store.** The Editor writes the workflow and its versions (draft and current) as stored documents. One reader, in
.NET and in TypeScript, checks every stored document and returns the first rule it breaks. It never throws and it
never rewrites stored data; a field spelling the grammar does not allow is refused with a message naming what
to write.

**Compile.** One compiler answers at three points. A save compiles the version it wrote and lets the write
through with its diagnostics. A publish or rollback makes a version current only if it compiles. A run's start
compiles the version and every version its pin manifest names, and is refused if one does not compile. The verdict
(valid or not, with diagnostics) is stored. The compiled program is not stored; it is rebuilt when needed. The
compiler never refuses a definition the run would execute as drawn, and it refuses what a run would silently
ignore, such as a wire to a missing node.

**Admit.** Admission checks the workflow's concurrency mode, the run budget, de-duplication and the host's
admission policy, and writes the run's row. The four modes are:

| Mode | Behaviour |
|---|---|
| `Single` | One run at a time. A second start is skipped. |
| `Restart` | One run at a time. A new start supersedes the running one. |
| `Parallel` | Up to `MaxConcurrentRuns` runs at once. |
| `Queued` | Up to `MaxConcurrentRuns` runs, then a queue of up to `MaxQueuedRuns`. |

On one process the budget is exact with no broker or lock service. A trigger that finds `Parallel` or `Queued` full is
handled as the workflow's `OverflowBehavior` says. The `Queued` queue lives in memory on each replica; see
[operations/clustering.md](../operations/clustering.md#the-queued-queue-is-per-replica).

**Walk.** The runner executes the compiled program, never the stored definition, canvas by canvas in topological
order. A canvas is the root graph or a sub-graph held by a container block such as a loop or Try/Catch. The runner
writes checkpoints as it goes, so a run that loses its process can continue from the last one.

**Recover.** With recovery enabled (it is off by default), a recovery sweep on another replica takes over the runs of
a replica that died. Runs carry on in the background, and a sleep that was in progress ends when the dead replica said
it would, not after a fresh duration.

**Sleep and wait.** A run that waits on a trigger, a template, a predicate or a long sleep can park: it is written
as a suspension row and releases its process. The waker, a background service on every replica, resumes it when
the wait is answered or the time arrives, compiling the pinned version again first. A durable sleep parks only
when the host sets a threshold, and only in `Single` and `Restart` workflows. Turning parking on and off is
described in [operations/parking.md](../operations/parking.md).

**Read.** The HTTP surface, the history package and the debug package read what the run wrote: the run row, its
steps, its outputs and its findings.

## More than one replica

On one replica nothing beyond the database is needed. With several, the library needs two things the host
chooses: a place to count run slots and de-duplicate fires and signals (`ReeveWorkflow.Redis`), and a lock service
for the `Single` and `Restart` modes and for electing the replica that runs singleton jobs
(`ReeveWorkflow.Npgsql`, on PostgreSQL advisory locks). A host that declares peers without these seams is refused at
startup rather than falling back to single-process behaviour. Setup, failure behaviour and the example host that
runs as several replicas are in [operations/clustering.md](../operations/clustering.md).

## HTTP and the editor write side

The executor and the editor are separate products over the same tables. A workflow written into the database by
something else is legitimate input to the executor.

| Mapping call | Package | What it serves |
|---|---|---|
| `MapWorkflowApi` | `ReeveWorkflow.AspNetCore` | List and read workflows, run them, executions and their replay, versions and diffs, import validation. |
| `MapWorkflowBlockApi` | `ReeveWorkflow.AspNetCore` | The block catalogue. |
| `MapWorkflowExpressionApi` | `ReeveWorkflow.AspNetCore` | Expression preview. |
| `MapWorkflowEditorApi` | `ReeveWorkflow.Editor` | Create, update, delete, publish, roll back, compilation reads, port types, draft analysis. |

The library does not decide who may call these. Each `Map*Api` call refuses to build its endpoints unless the host
has stated who may reach them (`RequireAuthorization` or `AllowAnonymous`), so a missing decision fails the deploy
rather than the first request. Workflows are private to their creator unless the host's policy says otherwise.
The published surfaces are `workflow-api-surface.json` and `workflow-editor-api-surface.json` beside each package's
sources, and the typed client is generated from them.

The editor's write side saves a draft, publishes it as the current version, and rolls back to an earlier version.
Publish and rollback only succeed for a version that compiles. Every successful write returns the verdict, so an
editor can show findings as soon as a save completes.

## What a host supplies

To the engine, through the `Seams` slots of the options:

- blocks (`Seams.Blocks`, optionally `AddStandardWorkflowBlocks` for the standard set);
- port types (`Seams.PortTypes`), expression namespaces and helpers;
- policies: authorisation, audit, block sandbox, time zone, an admission policy;
- stores, when the EF stores do not fit; and
- for more than one replica, the cluster seams.

`AddWorkflows` answers every seam the library can answer itself: stores, read side, metrics, audit and the graph
host. The cluster seams and the policy seams have no default on purpose, and an empty policy slot admits or finds
nothing instead of allowing everything. Options and defaults are in
[operations/configuration.md](../operations/configuration.md).

To the editor: a port-type registry, a block catalogue, persistence of definitions (or `adapters` over the client),
optional per-node validation rules, port and configuration customisation, a workflow reference resolver, and
domain pickers for typed values. The port-type vocabulary is open: no domain type is built in, and unknown types
pass through the editor so a graph written by a newer host round-trips through an older editor. See
[reference/port-types.md](../reference/port-types.md).

The library has its own `DbContext`, never an extension of the host's. No foreign key leaves its schema, and author
and owner ids are uninterpreted values. No transaction spans the library's tables and the host's, so a host may point
the library at a separate database.

## Compatibility

Every exported symbol is public API, because hosts pin exact versions. Renaming or removing an export, changing a
signature or narrowing an accepted type needs a major version and a note in `CHANGELOG.md`. Port-type names are
stored inside saved graphs, so renaming a canonical name would break saved graphs. Refusal messages name what was
found, never the value, because messages reach logs and run failure text.

## Where to read next

- [operations/](../operations/README.md): [configuration](../operations/configuration.md),
  [clustering](../operations/clustering.md), [parking](../operations/parking.md) and
  [upgrading](../operations/upgrading.md).
- [reference/port-types.md](../reference/port-types.md) and
  [reference/validation-findings.md](../reference/validation-findings.md), including the stored-document rules.
- [faq.md](../faq.md) for known problems and fixes.
- [examples/dispatch-host](../../examples/dispatch-host/README.md): a complete .NET host, run as several replicas.
- [CONTRIBUTING.md](../../CONTRIBUTING.md): building, testing and proposing a change.
