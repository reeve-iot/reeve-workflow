# Operations

This guide is for whoever installs reeve-workflow into a host, configures it, runs it on one or several
replicas, and upgrades it. reeve-workflow is a library: there is no server to deploy, only packages a host
references and a schema the library owns in the host's database.

| Page | What it covers |
| --- | --- |
| This page | Requirements, installing the packages, wiring a host, the HTTP surface, what an operator can observe. |
| [configuration.md](configuration.md) | Every options class, each setting with its default and effect, and the values refused at startup. |
| [parking.md](parking.md) | Durable sleep and parked waits: what parks a run and what the host does to wake it. |
| [upgrading.md](upgrading.md) | Versioning, schema migrations, rolling upgrades, the compilation sweep. |
| [upgrading-to-2.0.md](upgrading-to-2.0.md) | What a host on 1.10.0 changes to run 2.0.0, and the steps of that upgrade. |
| [native-aot.md](native-aot.md) | Which packages run in a NativeAOT or trimmed host, registering value-type port types, JSON metadata. |
| [../faq.md](../faq.md) | Known problems (symptom, cause, fix) and common questions. |

[../architecture/README.md](../architecture/README.md) gives an overview of how a workflow runs. The library starts
and drives no run of its own: the host does, over the [machine core](../architecture/machine.md) and its
[driver kernel](../architecture/machine-drivers.md#the-driver-kernel).

## Requirements

| Component | Requirement |
| --- | --- |
| NuGet packages | .NET 11. Each package carries `lib/net11.0` only and is marked AOT-compatible (the EF Core persistence still needs dynamic code; see [native-aot.md](native-aot.md)), so the host targets `net11.0` or later and runs on the .NET 11 runtime (ASP.NET Core for `ReeveWorkflow.AspNetCore` and `ReeveWorkflow.Editor`). The packages are built against EF Core 11 and Npgsql 11, so the host's own EF Core and Npgsql references are 11.x too. |
| `ReeveWorkflow.EntityFrameworkCore.PostgreSql` | PostgreSQL with the TimescaleDB extension available (the test suites run PostgreSQL 18 with TimescaleDB). The library's migration runs `CREATE EXTENSION` for TimescaleDB and makes the execution-step table a hypertable, so the migrating role must be allowed to create the extension. A server without TimescaleDB fails the first migration. |
| `@reeve-iot/workflow-core`, `@reeve-iot/workflow-adapters` | React 18 or 19 as a peer dependency. |
| `@reeve-iot/workflow-mui` | React and React DOM 18 or 19, `@mui/material` and `@mui/icons-material` 9, `@emotion/react` and `@emotion/styled` 11, all as peer dependencies. |
| `@reeve-iot/workflow-client` | No peer dependencies. |

The npm packages ship ES modules with type declarations; the consuming application bundles them.

## Installation

Every npm and NuGet package carries the same version number; install them at one version (see
[upgrading.md](upgrading.md#version-policy)). All packages are on npmjs.com and nuget.org; no extra registry or
package source is needed.

### npm

```bash
npm install @reeve-iot/workflow-core        # model, editor store, port types, validation; no design system
npm install @reeve-iot/workflow-mui         # a working editor on MUI; depends on core and re-exports it
npm install @reeve-iot/workflow-client      # typed calls to a ReeveWorkflow.AspNetCore server
npm install @reeve-iot/workflow-adapters    # core's seams implemented over client
```

A prerelease (`X.Y.Z-rc.N`) is published under the dist-tag `next` and a release under `latest`, so a plain
`npm install` never resolves to a release candidate. Install a prerelease with `@next` or its exact version.

### NuGet

| Package | Reference it when |
| --- | --- |
| `ReeveWorkflow.Abstractions` | You write a block. It is the whole dependency closure for one. |
| `ReeveWorkflow.Core` | You want the compiler and the expression language alone. No dependency injection, no database. |
| `ReeveWorkflow.Machine` | You run workflows: the machine core, the leaf runner and the driver kernel. |
| `ReeveWorkflow.EntityFrameworkCore` | You want the tables, the run store, `AddWorkflows` and `AddWorkflowEngine`. Provider-agnostic apart from the run store, which needs PostgreSQL; ships no migrations. |
| `ReeveWorkflow.EntityFrameworkCore.PostgreSql` | Your database is PostgreSQL with TimescaleDB. Carries the library's migrations and `AddPostgreSqlSchema()`. |
| `ReeveWorkflow.AspNetCore` | You serve the Executor's HTTP surface (read and run workflows, blocks, expressions). |
| `ReeveWorkflow.Editor` | You serve the write side: create, version, draft, publish, roll back. |
| `ReeveWorkflow.DependencyInjection` | You write an add-on that hangs its own `AddX()` on the workflow builder. |
| `ReeveWorkflow.History` | You want run history and superseded versions swept on a schedule. |
| `ReeveWorkflow.Blocks` | You want the standard blocks (branches, loops, Try/Catch, conversions, arithmetic, JSON, HTTP). |

```bash
dotnet add package ReeveWorkflow.EntityFrameworkCore
dotnet add package ReeveWorkflow.EntityFrameworkCore.PostgreSql
dotnet add package ReeveWorkflow.Machine
dotnet add package ReeveWorkflow.AspNetCore
dotnet add package ReeveWorkflow.Editor
dotnet add package ReeveWorkflow.Blocks      # optional: the standard blocks
```

## Wiring a host

A minimal host on PostgreSQL. `MyExecuteStarter` is the host's own: it starts and drives a run on the machine.

```csharp
using Microsoft.EntityFrameworkCore;
using ReeveWorkflow.AspNetCore;
using ReeveWorkflow.Blocks;
using ReeveWorkflow.Editor;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;

var builder = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("Workflows")!;

builder.Services.AddStandardWorkflowBlocks();
builder.Services.AddWorkflows(workflows => workflows.ConfigureDbContext(db => db.UseNpgsql(connectionString)))
    .AddPostgreSqlSchema()      // the library's migrations and hypertable; needs TimescaleDB
    .AddWorkflowEditor()
    .AddWorkflowEngine();
builder.Services.AddScoped<IWorkflowExecuteStarter, MyExecuteStarter>();

var app = builder.Build();

await app.Services.EnsureWorkflowsDatabaseAsync(WorkflowDatabaseMode.MigrateThenVerify);

app.MapWorkflowApi("api/workflows").RequireAuthorization();
app.MapWorkflowEditorApi("api/workflows").RequireAuthorization();
app.MapWorkflowBlockApi("api/workflow-blocks").RequireAuthorization();
app.MapWorkflowExpressionApi("api/expressions").RequireAuthorization();

app.Run();
```

What each call does:

- `AddWorkflows` registers the `DbContext` and answers every host seam the library can answer for itself: the
  stores over its own tables, and defaults for metrics, audit, authorization, the block catalogue and the graph
  host. It refuses a call with no database provider. A host supplies its own implementation of a seam in the
  same call, in the seam's slot: `workflows.Seams.Metrics.Use<MyMetrics>()`.
- `AddPostgreSqlSchema()` points the context at the library's migrations and history table. Without it the
  schema check fails with `WorkflowDatabaseNotReadyException` (see [../faq.md](../faq.md)).
- `AddWorkflowEditor()` registers the write side. Nothing in the Executor references it.
- `AddWorkflowEngine` registers the settings a host's driver runs by; it starts no service. Its options are in
  [configuration.md](configuration.md#workflowengineoptions).
- `IWorkflowExecuteStarter` receives every start of the `execute` endpoint. `MapWorkflowApi` refuses to map without
  one.
- `AddStandardWorkflowBlocks()` registers the standard blocks. A host with its own rule about one of them
  (where an HTTP request may go, who may run a sub-workflow) replaces it by id:
  `options.Override<SsrfGuardedHttpRequestBlockFactory>("HttpRequest")`. The `HttpRequest` block applies no
  restriction on target hosts; outbound policy is the host's, through such a replacement or its `HttpClient`
  configuration.

  > **Security — `HttpRequest` and SSRF.** The base block's default client follows redirects and performs no
  > check on the IP address it connects to, and its default `ValidateUrl` accepts every URL. Anyone with edit
  > rights on a workflow chooses the URL. Unless every workflow author is trusted with the host's own network
  > position, derive from `HttpRequestBlock`, override `ResolveHttpClient` to return a client whose handler
  > refuses loopback, private, link-local and metadata addresses **at connect time** (e.g.
  > `SocketsHttpHandler.ConnectCallback` checking the resolved endpoint) and does not follow redirects blindly,
  > and register it with `Override(...)` as above. Checking the URL text alone is not sufficient: DNS and
  > redirects can lead a public name to a private address.
- `EnsureWorkflowsDatabaseAsync` applies the library's migrations and verifies the schema. The library takes no
  lock around it; with several replicas, run it under a boot lock of your own (see
  [upgrading.md](upgrading.md#applying-migrations)).

An optional package adds its own registration: `services.AddWorkflowRetention(...)` (History). A host's own blocks
are registered as `IWorkflowBlockFactory` singletons. For several replicas see
[running several replicas](#running-several-replicas).

### Authorization

The default authorization seam grants no capability. Until the host fills `workflows.Defaults.GrantedCapabilities`
(capability names from `WorkflowCapabilities`, granted to everyone) or registers its own `IWorkflowAuthorization`
for per-principal answers, a workflow that needs a capability, such as one with a scripting block, is refused.

The library does not ask for the scripting capability on a run's behalf: the host asks
`WorkflowScriptingGate.PermitsAsync` when it starts a run and again whenever a parked or recovered run is re-entered,
for the version run and for every workflow it calls; see
[building a program and starting a run](../architecture/machine-drivers.md#building-a-program-and-starting-a-run). A
host that does not ask runs privileged blocks unchecked.

`IWorkflowAuthorization.MayReferenceWorkflowAsync(principalId, workflow)` decides which workflows an owner may use
as a sub-workflow. The default (a default interface method) allows only the owner's own workflows. A callee the owner
may not reference is treated as one that does not exist in draft analysis
(`WorkflowCompilationService.AnalyzeAsync(ownerId, …)`), import validation, a compile without a pin manifest (a save
or a publish) and the `SubWorkflow` block's `AuthorizeAsync`, which only a host that runs that block itself calls. A
compile under a pin manifest asks nothing: the manifest decides, so the host's start step leaves a forbidden callee out
of it (see [building a program and starting a run](../architecture/machine-drivers.md#building-a-program-and-starting-a-run)).
A host where workflows are shared overrides it.

Every route group returned by `MapWorkflowApi`, `MapWorkflowEditorApi`, `MapWorkflowBlockApi` and
`MapWorkflowExpressionApi` must end in `.RequireAuthorization(...)` or `.AllowAnonymous()`. A group with neither
stops the host once it has started. A host that gates at its edge mounts the groups with `.AllowAnonymous()`,
but the Editor still refuses a write from an unauthenticated principal or one with no subject claim. Workflows
are private to their creator: "not there" and "not yours" both answer 404.

## HTTP status codes

The statuses of `execute` come from the exceptions the host's `IWorkflowExecuteStarter` throws; any other exception
reaches the host's own handling.

| Status | When |
| --- | --- |
| 200 with empty outputs | `execute` of a run whose node failed (`WorkflowNodeExecutionException`), a Try/Catch `Rethrow` (`SubCanvasRethrowException`), or a run its own timeout stopped (`WorkflowRunTimedOutException`). Read the outcome from `/executions`. |
| 400 | A publish, rollback or execute of a version that does not compile (the body carries the diagnostics), start arguments refused, a save the Editor refuses, or a body the endpoint cannot read. |
| 401 | The caller is not authenticated, or has no `NameIdentifier` or `sub` claim holding a GUID. |
| 403 | The workflow contains a privileged block (scripting) and its owner lacks the `Scripting` capability (`WorkflowScriptingPermissionException`), or the start was refused with `WorkflowStartRefusedException` (the body carries its `code`). |
| 404 | The workflow, version or execution does not exist, or the workflow belongs to someone else. |
| 409 from `execute` | `WorkflowConcurrencyException`: the workflow's concurrency budget is exhausted and its overflow behaviour is `Error`. |
| 409 from the Editor | The save lost to another write (the `revision` sent is stale, or the draft changed or the version number was taken meanwhile), a delete while the workflow has active runs, a publish with no draft, or a rollback to the version that is already current. |
| 422 | A version diff over a stored definition that cannot be read. |
| 499 | `WorkflowSupersededException` or `WorkflowRunCancelledException` while the request is still open. A request the client aborted answers nothing. |
| 500 | A publish or rollback called inside a host transaction (`WorkflowPublishInHostTransactionException`). |
| 503 with `Retry-After: 5` | A resolver, an admission policy or a store did not answer and may answer later. The five seconds are fixed. |

A `Location` header on a created resource is the surface's own address.

## Running several replicas

Replicas share one database. There is nothing to declare and no coordination backend to configure:

- **Budgets.** The run store decides every workflow's mode in PostgreSQL, under a lock on the workflow's budget row, so
  `Single`, `Restart`, `Parallel` and `Queued` hold across replicas. Queued runs are rows, not memory.
- **One driver per run.** The host keeps at most one activation of a run at a time across its replicas. The row's
  `revision` only refuses the commit of a stale writer: the library has no lease and no heartbeat, so a second
  activation of a run whose leaf is in flight would run an idempotent leaf again, and would end the run
  `block_not_idempotent_during_recovery` for any other.
- **Signals.** Deliveries, cancels (including the ones a `Restart` decision asks for) and debugger commands go to
  whichever replica holds the run; the host routes them.
- **A replica that dies.** Nothing sweeps for its runs. The host activates them again: keep the wakes durable, and
  reconcile each workflow that has unfinished runs (`IMachineRunStore.ListUnfinishedAsync`,
  `MachineWorkflowKernel.ReconcileAsync`) after a restart. A leaf that was in flight follows
  [the pending-leaf rule](../architecture/machine.md#the-pending-leaf-rule).
- **One event at every replica.** The library does not de-duplicate triggers and does not read
  `WorkflowFire.DedupKey`: an event every replica observes starts one run per replica unless the host consumes it
  once. An admission with an execution id that is already stored is refused (`run_store_run_exists`).
- **One migration owner.** See [applying migrations](upgrading.md#applying-migrations).
- **Versions.** Replicas on two versions at once are covered in [rolling upgrades](upgrading.md#rolling-upgrades).

### Leader-gated jobs

The history retention sweeps and the compilation sweep ask an `IWorkflowLeaderGate` before each pass. A host with
several replicas registers its own in the container; without one they use `SingleReplicaLeaderGate`, and every replica
runs every pass.

## Observing a running host

Metrics go through `IWorkflowMetrics`. The default implementation records on a meter named `ReeveWorkflow`
(`AddMeter("ReeveWorkflow")`). Every instrument name is settable; see [configuration.md](configuration.md#metrics).

- The library records the size of each run image written. Run counts, durations, node errors, admissions, debug
  sessions and suspensions are recorded by the host's driver, which calls the same interface. The library has no
  activity source.
- A workflow id is never a metric tag of the default meter.
- Audit events go through `IWorkflowAuditSink`. The library writes `scripting.denied` when the host asks the scripting
  gate and is refused; the other kinds in `WorkflowAuditEventKinds` are for the host's driver to write.
- Block logs are written under the category `Workflow.Block`. A leader-gated sweep logs why it did or did not run.
