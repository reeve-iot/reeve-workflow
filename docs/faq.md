# Troubleshooting and FAQ

Known problems (the symptom or exact error, then cause and fix), then common questions. The settings named here are
described in [operations/configuration.md](operations/configuration.md).

## Starting a host

### `The ... API was mapped without an authorisation intent`

**Cause.** A `Map*Api` route group was mapped with neither `.RequireAuthorization(...)` nor `.AllowAnonymous()`.
The check runs once the host has started.

**Fix.** Add one of the two to the group the `Map*Api` call returns.

### `The workflow API was mapped without an IWorkflowExecuteStarter`

**Cause.** The `execute` endpoint of `MapWorkflowApi` starts runs through the host's starter, and none is registered.

**Fix.** Register one before mapping, for example `services.AddScoped<IWorkflowExecuteStarter, YourStarter>()`.

### `WorkflowDatabaseNotReadyException: The workflow model has changes that no migration covers`

**Cause.** On PostgreSQL, almost always a missing `.AddPostgreSqlSchema()` after `AddWorkflows`, so the context
does not see the library's migrations. On another provider, the host has not scaffolded a migration for the
model.

**Fix.** Call `.AddPostgreSqlSchema()`; on another provider, scaffold the migration into the assembly the
context options name.

### `WorkflowDatabaseNotReadyException: The workflow schema has N unapplied migration(s)`

**Cause.** The host started in `VerifyOnly` against a database nobody migrated.

**Fix.** Run the migrating job first, or start with `WorkflowDatabaseMode.MigrateThenVerify`. See
[operations/upgrading.md](operations/upgrading.md#applying-migrations).

### `WorkflowDatabaseNotReadyException: This process cannot generate code at run time (NativeAOT)`

**Cause.** `EnsureWorkflowsDatabaseAsync`, the schema migrator or the compilation sweep ran in a NativeAOT process.
EF Core cannot read or apply migrations without dynamic code, and the library's persistence needs it anyway.

**Fix.** Run the workflow persistence in a JIT process. Apply the migrations from one, with an EF migrations bundle
or the SQL script. See [operations/native-aot.md](operations/native-aot.md).

### The first migration fails on `CREATE EXTENSION` or `CREATE TABLE`

**Cause.** The server has no TimescaleDB, the migrating role may not create the extension, or the database was
built by something other than the library's migrations (its own migration ids, another history table).

**Fix.** Use a server with TimescaleDB and a role that may create it. A database the library's migrations did
not build is not upgraded: recreate it.

### Two replicas migrating at once fail on a duplicate history row or on existing DDL

**Cause.** The library takes no lock around migrations, and EF Core's own lock does not serialise callers that
are several migrations behind.

**Fix.** Migrate under a boot lock of your own (one migrating job, or an advisory lock around the call). See
[operations/upgrading.md](operations/upgrading.md#applying-migrations).

## Running workflows

### A save or start is refused with `resilience-config-invalid`

**Cause.** A node's timeout or retry setting cannot be read: outside the 32-bit range, the wrong kind, a delay or
timeout above one day, or a boolean the engine refuses.

**Fix.** Correct the node's settings and publish again. Also check values the editor flags as clamped: a timeout
below one second, or a negative backoff or retry count, runs something other than what is written.

### Why was my workflow definition refused for a duplicate key, a number, or a type name?

Stored documents have one reading, so anything a save would rewrite or resolve silently is refused:

- A repeated member name in a JSON object is refused rather than resolved to the last one.
- A number must be a finite double whose decimal value equals the value of its double's shortest round-trip
  form. `1.0` and `1e3` are accepted (their values are exact); a number with more precision than a double holds
  (such as `0.30000000000000001`, which reads back as `0.3`) or one outside the double range is refused.
- An unpaired surrogate in a string or a property name is refused, not repaired.
- The port-type names `Any` and `Float` are reserved and refused as `port-type-alias`. The concatenated collection
  spelling (`CollectionInt`) is refused with a hint to write `Collection<T>` with the type of its elements.

### Why did a parked run never wake?

The library has no service that wakes parked runs: the host's driver does. Check that the driver arms the wake each
park asks for, keeps durable wakes across a restart, and delivers events to the runs
`IMachineRunStore.FindWaitersAsync` returns. See [operations/parking.md](operations/parking.md).

### Why did a parked run end with `run_image_program_mismatch`?

The program it was parked under is not the one linked again at its wake: a version, a block's shape, a helper's type or
the library's compiler version changed. See [the driver kernel](architecture/machine-drivers.md#the-driver-kernel).

### Why does `POST execute` answer 200 with `{}` when the run failed?

A starter that throws `WorkflowNodeExecutionException`, `SubCanvasRethrowException` or `WorkflowRunTimedOutException`
is answered with empty outputs; read the outcome from `/executions`. A superseded or cancelled run answers 499 while
the request is open.

### Why does the HTTP request block refuse a header?

Headers the block, its client or the connection write themselves (content length, host, transfer coding and
similar) are refused. Keys must be RFC 9110 tokens: a pasted field line such as `Authorization: Bearer x` is not
one, and the message names only the part before the first bad character. Values may hold only HTAB, SP and
visible ASCII. The message names the key, never the value.

### Why does the API return 404 for a workflow that exists?

Workflows are private to their creator, and the API answers the same for "does not exist" and "owned by someone
else", so it cannot be used to discover another user's workflow. Separately, the Editor refuses a write by an
unauthenticated principal, or one that has no subject (a GUID in the `NameIdentifier` or `sub` claim), even
where the host mounts it with `AllowAnonymous()`.

### The Editor answers 503 with `Retry-After: 5`

**Cause.** A compile could not be answered: a host expression-namespace check, a resolver or the workflow store
threw. Nothing was changed. The five seconds are fixed; the library cannot know when that dependency
answers again.

**Fix.** Look for the fault in the log (compiler faults are logged at `Error`) and retry once the dependency
answers. A namespace check that throws fails every publish that reaches it.

### `WorkflowPublishInHostTransactionException`

**Cause.** A publish or rollback was called inside a host transaction (`IWorkflowEditorTransaction` that joins
another), where the compiler cannot read what that transaction wrote.

**Fix.** Publish after the host transaction commits, a callee before its caller.

## Replicas and restarts

### Why did one event run once per replica?

The library does not de-duplicate triggers and does not read `WorkflowFire.DedupKey`. The host consumes each event
once, or derives the execution id from the event so that the second admission is refused as `run_store_run_exists`.
The workflow's mode limits how many runs go on at once, not how many an event starts. See
[running several replicas](operations/README.md#running-several-replicas).

### Why was a run ended `block_not_idempotent_during_recovery`?

The run was taken up again while a block that may not run twice was recorded as started: its process stopped inside the
block, or a second activation of the run met it in flight. The reason names the block. Mark the block idempotent if it
is, keep one activation per run, or accept that such runs end when their process stops.

## Design questions

### Why is there no workflow runtime in JavaScript?

The editor edits; execution is the server's. A second implementation of execution would be a second set of
semantics to keep in step.

### Why do the npm packages ship no blocks?

The editor renders whatever block catalogue the host declares and executes nothing, so it holds no
implementations. The .NET half ships the standard blocks in `ReeveWorkflow.Blocks`, opt-in, with every id
replaceable by name.

### Why is there no version-history view?

The Editor serves that state, and `@reeve-iot/workflow-client` types those endpoints without rendering them. A renderer
would be a package of its own; adding a view to `client` would make it depend on a design system.

### Why is there only an MUI editor?

`@reeve-iot/workflow-core` carries everything that is not presentation; `@reeve-iot/workflow-mui` is one presentation of
it. Another design system belongs in a package of its own, against the same `core`.

### Why does the editor not offer an expression mode for a port?

The library owns the `expr:` protocol (the prefix, mode switching, a lossless round-trip) but no expression
editor. `PortValueEditor` offers the expression mode only when the host supplies `renderExpressionEditor`.

### Why is `${device...}` (or another namespace of mine) refused as `expression-unknown-namespace`?

The engine supplies only `now`, `parameter`, `previous` and `helper`. Every other namespace belongs to the host,
which registers it with `WorkflowExpressionNamespace` (a runtime resolver paired with its static check) in
`Defaults.ExpressionNamespaces`. A namespace with no registration is refused at compile.

### Why can recovery not undo what a half-finished run did?

The library knows only whether a block may be repeated, not how to take back what it did, so a resumed run either
repeats the block or ends. Compensation (a block that declares how to undo itself, a saga log
of what to compensate) is not implemented.
