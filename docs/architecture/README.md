# Architecture

How reeve-workflow is built, for contributors and for people who want to embed it. What an operator
configures and sees is in [operations/](../operations/README.md); the types and findings the library reports are in
[reference/](../reference/port-types.md).

## What it is

reeve-workflow is a workflow-graph engine in two halves that ship separately. Four npm packages model and edit a
graph. Eleven NuGet packages (.NET 11) check and execute one. Either half works without the other: the editor
runs against any server that speaks its HTTP surface, and the .NET half runs with no editor at all.

It is a library, not an application. It has no server of its own, no design system and no domain. A host supplies
the domain: port types, blocks, pickers, authorisation, persistence choices and the process that drives runs. Devices, rooms,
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
| `ReeveWorkflow.Core` | The compiler, the expression language, the host seams and the rules a run is held to. |
| `ReeveWorkflow.DependencyInjection` | The builder an add-on hangs its own `AddX()` on. |
| `ReeveWorkflow.EntityFrameworkCore` | The library's own `DbContext`, the stores, `AddWorkflows`, the writer that stages a machine run's history, and the machine run store with its budget. Provider-agnostic apart from the run store, which needs PostgreSQL. |
| `ReeveWorkflow.EntityFrameworkCore.PostgreSql` | The PostgreSQL schema and migrations, with a TimescaleDB hypertable for execution steps. |
| `ReeveWorkflow.AspNetCore` | The executor's HTTP surface: reading and running workflows. |
| `ReeveWorkflow.Editor` | The write side: create, version, draft, publish, roll back. The executor does not reference it. |
| `ReeveWorkflow.History` | Scheduled sweeping of run history and superseded versions. |
| `ReeveWorkflow.Blocks` | The opt-in standard blocks: branches, loops, Try/Catch, conversions, arithmetic, JSON, HTTP, sub-workflow, waits. |
| `ReeveWorkflow.Machine` | Experimental (`RWMACHINE001`): a compiled workflow as a flat program, a run as a plain-JSON image, pure `Decide` and `Apply` functions over them, the projection of their events to the history tables, and a host-neutral driver kernel that runs a run over the store. It is what executes a workflow; see [machine.md](machine.md) and [what a driver must provide](machine-drivers.md). |
| `ReeveWorkflow.Machine.Testing` | Experimental (`RWMACHINE001`), for tests only, no test framework: an in-memory reference driver on a fake clock, the cut-anywhere harness and records of what the machine showed in a run; see [machine-testing.md](machine-testing.md). |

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
compiler never refuses a definition the run would execute as drawn, except a wait without a bound on a block a host
declares one for (`wait-bound-required`), and it refuses what a run would silently
ignore, such as a wire to a missing node. A block that waits for a trigger, a condition or a property declares its
bound input in `WaitBoundFrom`; a node of it whose timeout is fed by nothing, or by a configured or mapped literal of zero or less, compiles
with `wait-bound-required`, so a save keeps the draft with the finding and a publish, a rollback and a start refuse
it. A bound has no upper limit. A bound fed by a wire or an expression is not checked at compile time; a run-time
value of zero or less is the host block's to refuse.

**Admit.** The host's driver admits a start: the run store writes the run's row and decides its place by the
workflow's concurrency mode, under a lock in the database. The four modes are:

| Mode | Behaviour |
|---|---|
| `Single` | One run at a time. A second start is skipped. |
| `Restart` | One run at a time. A new start supersedes the running one. |
| `Parallel` | Up to `MaxConcurrentRuns` runs at once. |
| `Queued` | Up to `MaxConcurrentRuns` runs, then a queue of up to `MaxQueuedRuns`. |

A trigger that finds `Parallel` or `Queued` full is handled as the workflow's `OverflowBehavior` says. The exact rules
are under [the run store](machine.md#the-run-store).

**Run.** The compiled program is lowered to the [machine](machine.md)'s flat list of instructions, never read from the
stored definition as it runs. A driver loops the machine's pure `Decide` and `Apply` and runs one block at a time. The
whole state of the run is a plain-JSON image, committed with the run's history before and after each block.

**Sleep and wait.** A run that waits on a trigger, a condition or a durable sleep parks: its image says what it waits
for, its row is `Parked`, and no process has to hold it. The driver wakes it. See
[operations/parking.md](../operations/parking.md).

**Recover.** A run whose process died is activated again from its row and image. A block that was in flight runs again
only if it is idempotent. The library has no sweep that does this; the host's driver brings the run back.

**Read.** The HTTP surface and the history package read what the run wrote: the run row, its steps, its outputs and
its findings.

## More than one replica

Replicas share the database, where the run store decides every budget. The host keeps one activation of a run at a
time, routes signals to it and brings back the runs of a replica that died, and names a leader gate for the singleton
jobs. See [running several replicas](../operations/README.md#running-several-replicas).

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

The execute endpoint of `MapWorkflowApi` hands every start, after the library's own body and catalog checks, to the
host's `IWorkflowExecuteStarter` (experimental, `RWMACHINE001`); the call refuses to map without one. The library
answers a known set of exceptions from the starter; any other reaches the host's exception handling.

The editor's write side saves a draft, publishes it as the current version, and rolls back to an earlier version.
Publish and rollback only succeed for a version that compiles. Every successful write returns the verdict, so an
editor can show findings as soon as a save completes.

## What a host supplies

To the .NET half, through the `Seams` slots of the options:

- blocks (`Seams.Blocks`, optionally `AddStandardWorkflowBlocks` for the standard set);
- port types (`Seams.PortTypes`), expression namespaces and helpers;
- policies: authorisation, audit, block sandbox, time zone, an admission policy;
- stores, when the EF stores do not fit; and
- the driver that starts, runs and wakes runs, with its `IWorkflowExecuteStarter`.

`AddWorkflows` answers every seam the library can answer itself: stores, read side, blocks, metrics, audit and
authorisation, which grants nothing until told to. The start admission, node validator, argument validator and block
sandbox have no default: left empty they admit and find nothing. The library does not read the block sandbox seam
itself: the host resolves `IWorkflowBlockSandbox` and passes it to the `MachineLeafRunner` it builds, and a runner
given null sandboxes nothing. Options and defaults are in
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
  [parking](../operations/parking.md) and
  [upgrading](../operations/upgrading.md).
- [machine.md](machine.md), [machine-drivers.md](machine-drivers.md) and [machine-testing.md](machine-testing.md): the
  machine core, what a driver provides for it, and how its program shapes are tested.
- [reference/port-types.md](../reference/port-types.md) and
  [reference/validation-findings.md](../reference/validation-findings.md), including the stored-document rules.
- [faq.md](../faq.md) for known problems and fixes.
- [CONTRIBUTING.md](../../CONTRIBUTING.md): building, testing and proposing a change.
