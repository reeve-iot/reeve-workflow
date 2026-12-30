# Configuration reference

Every setting a host gives the library is a property of a public options class, passed to the registration
call that owns it. There are no configuration-file keys: a host that wants settings from `IConfiguration`
reads them itself and assigns them in the callback.

| Registration | Options it takes | Package |
| --- | --- | --- |
| `services.AddWorkflows(o => ...)` | [`WorkflowPersistenceOptions`](#workflowpersistenceoptions), with `o.Defaults` ([`WorkflowHostDefaultsOptions`](#workflowhostdefaultsoptions)), `o.Seams` and `o.CompilationSweep` ([`WorkflowCompilationSweepOptions`](#workflowcompilationsweepoptions)) | `ReeveWorkflow.EntityFrameworkCore` |
| `.AddPostgreSqlSchema()` | none | `ReeveWorkflow.EntityFrameworkCore.PostgreSql` |
| `.AddWorkflowEngine(e => ...)` | [`WorkflowEngineOptions`](#workflowengineoptions) | `ReeveWorkflow.EntityFrameworkCore` |
| `.AddWorkflowEditor(e => ...)` | [`WorkflowEditorOptions`](#workfloweditoroptions) | `ReeveWorkflow.Editor` |
| `services.AddStandardWorkflowBlocks(b => ...)` | [`StandardWorkflowBlockOptions`](#standardworkflowblockoptions) | `ReeveWorkflow.Blocks` |
| `services.AddWorkflowRetention(r => ...)` | [`WorkflowRetentionOptions`](#workflowretentionoptions) | `ReeveWorkflow.History` |

`AddWorkflows` and `AddWorkflowEngine` read their options when they are called; a change
made to an options object after the call has no effect. History reads its through
`IOptions<T>`.

## Values refused at startup

A misconfiguration that would give a silent wrong answer is refused when the host is built or started, with a
message naming the setting.

| Where | Refused when |
| --- | --- |
| `AddWorkflows` | No database provider was given (`ConfigureDbContext` never called). |
| `AddWorkflows` | A `CompilationSweep` value is out of the bounds listed [below](#workflowcompilationsweepoptions). |
| `AddWorkflows` | A port-type record the vocabulary refuses, or a run journal registered as a singleton. |
| `AddWorkflowEngine` | `MaxRecordedSteps` is zero or negative. |
| `AddWorkflowEngine` | `MaxPayloadValueBytes` is zero or negative. |
| `AddWorkflowEngine` | `MaxNodeOutputBytes` is zero or negative. |
| `AddWorkflowEngine` | `DefaultContainerTimeoutSeconds` is not between 1 and 86 400. |
| `MapWorkflowApi` | No `IWorkflowExecuteStarter` is registered. |
| After the host started | A `Map*Api` route group has neither `.RequireAuthorization(...)` nor `.AllowAnonymous()`. |

## WorkflowPersistenceOptions

What `AddWorkflows` is given.

| Member | Effect |
| --- | --- |
| `ConfigureDbContext(Action<DbContextOptionsBuilder>)` | Adds one mutation of the workflow context's options: the provider, the connection string, timeouts. Callable more than once; every mutation runs in the order added, when the container builds the context. Required at least once. |
| `Defaults` | [`WorkflowHostDefaultsOptions`](#workflowhostdefaultsoptions). |
| `Seams` | Where a host names its own implementation of each seam (`Seams.X.Use<T>()`, `Use<T>(lifetime)`, or a factory). A slot left alone keeps the library's answer. A seam registered in the container after `AddWorkflows`, or under a key, is not seen by the startup checks; name it in its slot instead. |
| `CompilationSweep` | [`WorkflowCompilationSweepOptions`](#workflowcompilationsweepoptions). |

## WorkflowHostDefaultsOptions

`AddWorkflows(o => o.Defaults...)`: the few facts the library's default seams cannot guess. Leaving all of them
at their defaults is a supported single-replica configuration.

| Property | Type | Default | Effect |
| --- | --- | --- | --- |
| `TimeZone` | `TimeZoneInfo` | UTC | The zone a workflow's local wall-clock expression fields (`${now.local*}`) are read in. |
| `ResolveTimeZoneAsync` | `Func<IServiceProvider, CancellationToken, Task<TimeZoneInfo>>?` | null | The zone as a lookup (a home, a tenant). Asked once for each leaf the leaf runner runs and once for each wake of a wait, with the services the driver hands the runner; a lookup that throws when a leaf starts fails the run at that node. Also once per expression preview that reads the clock, from the request's scope (a failure there is a preview error). |
| `ExpressionNamespaces` | `IList<WorkflowExpressionNamespace>` | empty | Host expression namespaces, shared by compilation, runs, waits and preview. Also reachable as `Seams.ExpressionNamespaces`. |
| `DurableSleepBlockTypeIds` | `IList<string>` | empty | Block types whose delay the machine holds as a wait instead of running the block. A named block's inputs must carry the duration and its outputs are the machine's; name only blocks that wait. See [parking.md](parking.md). |
| `Metrics` | [`WorkflowMetricsOptions`](#metrics) | | Meter and instrument names. |
| `GrantedCapabilities` | `IList<string>` | empty | Capability names (`WorkflowCapabilities`) the default authorization grants to everyone. Empty denies all of them. A host with per-principal answers registers its own `IWorkflowAuthorization` instead. |

## WorkflowCompilationSweepOptions

`AddWorkflows(o => o.CompilationSweep...)`. The sweep compiles every workflow's current version and stores
the verdicts; `WorkflowCompilationSweepRunner` can be called on demand whatever these say. It runs on the
leader only (see [leader-gated jobs](README.md#leader-gated-jobs)) and refuses to run while the model has a
change no migration covers or a migration is unapplied (the database is "not ready"). When its timer's wait
itself fails, the timer stops rather than spinning, and logs an error; an on-demand call still works.

| Property | Type | Default | Bounds (refused outside) | Effect |
| --- | --- | --- | --- | --- |
| `Enabled` | `bool` | false | | Whether a hosted service runs the sweep: once after the host has started, then every `Interval`. |
| `Interval` | `TimeSpan` | 6 hours | 1 minute to about 49.7 days | Time from one run to the next. |
| `ReadinessRetry` | `TimeSpan` | 1 minute | 1 minute to `Interval` | Wait after a run that found the database not ready, in place of `Interval`. |
| `Retention` | `TimeSpan` | 30 days | at least 1 hour | How long stored verdicts are kept. |
| `PageSize` | `int` | 500 | 1 to 10 000 | Workflows read per page of the listing. |

## WorkflowEngineOptions

`.AddWorkflowEngine(e => ...)`. The settings of a host that drives runs. The call registers them, with the executor
options composed from them and from `Defaults`, and starts no service and drives no run.
`GetWorkflowExecutorOptions()` on the service provider answers the composed `WorkflowGraphExecutorOptions`, from which
a host builds its
[machine leaf runner](../architecture/machine-drivers.md#building-a-program-and-starting-a-run). A
`WorkflowGraphExecutorOptions` a host registers itself is not the one answered. Their `TimeProvider` is the registered
one, or the system clock.

| Property | Type | Default | Effect |
| --- | --- | --- | --- |
| `TraceMode` | `WorkflowTraceMode` | `None` | How much of a run's steps to record: `None`, `Errors` or `Full`. The library does not apply it: the host's driver reads it and writes it on each run it admits (`MachineRunColumns.TraceMode`). |
| `MaxPayloadValueBytes` | `int` | 8 KB | Cap on one serialised value in a persisted step payload, past which it is replaced by a note. Must be positive. |
| `MaxRecordedSteps` | `int` | 10 000 | Most steps, and most node log entries, one segment of a run records; see [the history](../architecture/machine.md#the-history). A step or log entry carrying an error is still recorded up to twice the number. Must be positive. |
| `MaxNodeOutputBytes` | `long` | 16 MiB | Hard cap on one node's outputs, measured as their approximate JSON size (strings, collections, maps and JSON values are counted; a host type of no known shape counts as one scalar). A node past it fails with `block-output-too-large` and its value is never kept, so a graph cannot grow a value without bound. Must be positive. |
| `RetryOnlyIdempotentBlocks` | `bool` | true | Whether a node that says nothing about retries inherits its block's `IsIdempotent` answer instead of being retried. A node's own `retryEnabled` wins either way. `IsIdempotent` is false unless a factory says otherwise, so silence means "do not retry"; a non-idempotent block retried after a timeout runs its effect twice. |
| `DefaultContainerTimeoutSeconds` | `int?` | null | Deadline for a container whose node names none. Null means the run's own deadline only. A number on the node wins; leaf blocks keep their own 30-second default. A nested container gets the ceiling too, so an outer one must cover its inner ones. 1 to 86 400. |

## WorkflowEditorOptions

`.AddWorkflowEditor(e => ...)`.

| Property | Default | Effect |
| --- | --- | --- |
| `Transaction` | the library's transaction on its own context | Seam for the host's unit of work, so an import writes the host's rows and the library's as one. A host transaction must answer `JoinsAnotherTransaction`; inside one, create and update save a draft and defer the publish, and publish and rollback are refused, because the compiler cannot read what that transaction wrote. |

## StandardWorkflowBlockOptions

`AddStandardWorkflowBlocks(b => ...)`.

| Member | Effect |
| --- | --- |
| `Override<TFactory>(string blockTypeId)` | Registers `TFactory` (built through the container) instead of the standard block with that id, not beside it. An id that is not a standard block throws at the call. |

## WorkflowRetentionOptions

`AddWorkflowRetention(r => ...)`. Two sweeps, both on the leader only (see
[leader-gated jobs](README.md#leader-gated-jobs)). Values outside the ranges are clamped by the sweeps, not
refused.

`AddWorkflowRetention` takes a second argument, `clock` (`Func<IServiceProvider, TimeProvider>`), for a host that
owns time and does not want to register `TimeProvider` for everything it runs. It defaults to the container's
`TimeProvider`, else the system clock.

The members of `r.Versions` and `r.ExecutionHistory` are init-only: assign a whole object, as in
`r.Versions = new() { RetentionDays = 30 }` (and the same for `r.ExecutionHistory`).

`r.Versions` (`WorkflowVersionRetentionOptions`):

| Property | Default | Range | Effect |
| --- | --- | --- | --- |
| `MaxVersionsPerWorkflow` | 50 | 1 to 10 000 | A superseded version goes once this many newer superseded versions exist, or once it is older than `RetentionDays`, whichever comes first. Current and draft versions are never counted or deleted, nor is a version any run references, or that an unfinished run pins (`IMachineRunStore.FindPinnedAsync`). |
| `RetentionDays` | 365 | 1 to 36 500 | Age after which a superseded version goes regardless of count. |
| `SweepIntervalHours` | 24 | 1 to 8 760 | Hours between sweeps. |

`r.ExecutionHistory` (`WorkflowExecutionHistoryRetentionOptions`): execution logs, their entries and node
steps, and the rows of finished machine runs (`automation.machine_runs`, aged by
`finished_at`). An unfinished machine run is never deleted or changed.

The same sweep removes the values from the image of a run that finished more than `ValueRetentionDays` ago. That
happens at the first sweep after the window, so the values stay up to `SweepIntervalHours` longer, and longer still
while a backlog is worked off. It removes the
parameters, trigger, the values the nodes wrote and the rest of the run state. Ids, pinned versions, times and ending,
failure message included, stay. Afterwards the outputs, parameters and trigger of that run cannot be read from the
image (`MachineCore.Decide` over a completed run answers empty or partial outputs, or fails); read them from the
history. A finished image that does not read is kept as it is, marked so that it is not tried again, and named in a
warning.

The history tables keep what they recorded for the full `RetentionDays`, a failure message may quote a value, and the
removed bytes stay in dead tuples, WAL and backups until those are vacuumed or expire.

| Property | Default | Range | Effect |
| --- | --- | --- | --- |
| `RetentionDays` | 90 | 1 to 3 650 | Days a finished run stays queryable. |
| `ValueRetentionDays` | 1 | 1 to `RetentionDays` | Days a finished run keeps the values in its image, at least; the first sweep after them removes the values. Equal to `RetentionDays`, the values stay until the run is deleted. |
| `DeleteBatchSize` | 1 000 | 50 to 50 000 | Rows per batch: rows per delete statement, which bounds the lock footprint of one delete, and images taken per batch of removal, each updated on its own. |
| `MaxSweepSeconds` | 60 | 1 to 3 600 | Seconds one sweep deletes from each table, and removes values, before it lets the database go. A sweep that stops here (or at `MaxDeletesPerSweep`) with rows still due comes back after a pause as long, instead of after `SweepIntervalHours`. |
| `MaxDeletesPerSweep` | 5 000 000 | at least `DeleteBatchSize` | Ceiling per table per sweep, and on the images one sweep removes values from. |
| `SweepIntervalHours` | 6 | 1 to 168 | Hours between sweeps. |

## Metrics

`Defaults.Metrics` (`WorkflowMetricsOptions`). Every instrument name is settable. The library itself records only
`RunImageSize`. The other instruments are fed by calls on `IWorkflowMetrics` that the host's driver makes: runs,
node errors, admissions (`RecordSupersession`), debug sessions and pauses, and suspensions.

| Property | Default | Instrument |
| --- | --- | --- |
| `MeterName` | `ReeveWorkflow` | The meter (`AddMeter`). |
| `RunsStarted` | `workflow.runs.started` | Runs admitted. |
| `RunsCompleted` | `workflow.runs.completed` | Runs ended, tagged `status` and `trigger_type`. |
| `RunDuration` | `workflow.run.duration` | Run duration in seconds, same tags. |
| `NodeErrors` | `workflow.node.errors` | Node errors, tagged `block_type`, `policy`, `caught`, `exception_type`. |
| `RunAdmissions` | `workflow.run.admissions` | Admission decisions, tagged `mode` and `outcome`. |
| `DebugSessions` | `workflow.debug.sessions` | Debug sessions ended, tagged `outcome`: `completed`, `failed`, `cancelled`, `killed` or `abandoned`. |
| `DebugPauseDuration` | `workflow.debug.pause.duration` | Seconds paused at a breakpoint. |
| `SuspensionsStarted` | `workflow.suspensions.started` | Runs parked, tagged `kind`. |
| `SuspensionsResolved` | `workflow.suspensions.resolved` | Parked runs resolved, tagged `kind` and `outcome`. |
| `SuspensionDuration` | `workflow.suspension.duration` | Seconds parked, same tags. |
| `RunImageSize` | `workflow.run.image.size` | Bytes of a run's image each time the run store writes one. A histogram in unit `By`; nothing caps or warns. |

## Per-workflow settings

Stored on the workflow row and set through the Editor. Values the run would read as something other than what
is written are refused at create, update and import.

| Setting | Effect | Refused |
| --- | --- | --- |
| `ExecutionTimeoutSeconds` | The run's deadline. The host's starter passes it to the machine with the start. | Zero or negative (`execution-timeout-not-positive`), above 4 294 967 seconds, about 49.7 days (`execution-timeout-above-timer-limit`). |
| Retry policy (`WorkflowRetryPolicy`): `MaxAttempts`, `BackoffStrategy` (`fixed` or `exponential`), `InitialDelayMs` | Attempts of the whole run. Passed with the start, as the timeout is. | Malformed JSON (`retry-policy-malformed`), another strategy (`retry-backoff-other`), a written `maxAttempts` below 1 (`retry-max-attempts-below-1`), a written `initialDelayMs` below 1 (`retry-initial-delay-below-1`). |
| `Mode` | How runs of this workflow are admitted: `Single` (the default), `Restart`, `Parallel` or `Queued`. The [run store](../architecture/machine.md#the-run-store) decides it in the database, so it holds across replicas. | A name that is not one of the four. |
| `MaxConcurrentRuns` | Runs at once in `Parallel` and `Queued` mode. Default 1. | Below 1. |
| `MaxQueuedRuns` | Runs that may wait for a place in `Queued` mode. Default 10. A waiting run is a row of the run store and survives a restart. | Below 0. |
| `OverflowBehavior` | What a `Parallel` or `Queued` workflow does with a start that finds no place: `Drop` (the default) or `Log` (refused as `Dropped`) or `Error` (refused as `Errored`). The store answers the decision; logging, and answering 409 from `execute`, are the host's. | A name that is not one of the three. |

## Limits a host or an author meets

| Limit | Value | Behaviour |
| --- | --- | --- |
| Per-node timeout and retry delay | at most one day (86 400 s) | Refused by the compiler at save. A stored version carrying a larger or unreadable value is refused when a run starts. |
| Per-node retry backoff | | The first retry waits the stated delay; each later one twice the previous, with no jitter. |
| Leaf node deadline | 30 s unless the node names one | A container has none unless `DefaultContainerTimeoutSeconds` is set. |
| Run deadline | about 49.7 days | See per-workflow settings. |
| HTTP response body | 4 MiB (`HttpRequestBlock.MaxResponseBodyBytes`) | Past it the request fails as a network failure does: `Success` false with the reason in `Body`, or a throw under `ThrowOnFailure`. A failure message quotes at most the first 1 024 characters of a body. A derived block overrides the number. |
| `WaitForDuration`, HTTP request deadline | about 49.7 days (the longest `Task.Delay` / `CancelAfter`) | An overflow fails the node; it is not clamped. |
| Loop iterations, items | `ForLoop` 10 000 and `WhileLoop` 100 iterations unless the node's `MaxIterations` says otherwise; `IterateOver` 10 000 items unless its `MaxItems` does | The loop node fails past its cap. |
| Sub-workflow call depth | 10 | Deeper calls are refused. |
| Node id, block type id | 100 characters | Refused at compile (`node-id-too-long`, `block-type-id-too-long`): every entered node is written to the node log, whose columns are that wide. |
| Expression | 4 096 characters (`ExpressionLimits.MaxExpressionLength`), depth 32, 1 000 syntax nodes | Refused when parsed: at the preview endpoint, draft analysis, compile (save, publish, run) and in the parse cache alike. |
| String built by an expression | 4 Mi UTF-16 code units (`ExpressionLimits.MaxStringLength`) | `+` on strings and `toJsonText` fail with category `too-large` (`expression-runtime-error`). |
| One node's outputs | `MaxNodeOutputBytes` (16 MiB) | The node fails with `block-output-too-large`. |
| Traced step value | `MaxPayloadValueBytes` (8 KB) | Replaced by a note saying so. |
| Recorded steps and node log entries per segment | `MaxRecordedSteps` (10 000 of each; twice that for ones carrying an error) | Later ones are not recorded; the run goes on. |

The library's expression preview service reads local-time fields in the zone a run reads them in:
`Defaults.ResolveTimeZoneAsync`, asked from the request's scope, when it is set, and `Defaults.TimeZone` otherwise. A
preview context pinned with its own `LocalNow` keeps it. A host that registers its own `ExpressionPreviewService`
gets this only through the constructor that takes the zone; built with another constructor, it reads UTC. The
library's preview service reads `${now}` from the container's `TimeProvider`, else the system clock, as a run does; a
context pinned with `SetContext` keeps a `Now` it was built with and reads the clock when it was built without one. A
host that registers its own service passes its clock to the constructor that takes one.
