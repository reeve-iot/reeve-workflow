# The machine core

`ReeveWorkflow.Machine` runs a compiled workflow as data. It lowers the workflow to a flat list of instructions and
describes a run by a plain-JSON image that holds everything the run is. A step function takes the program, the image
and the time and answers what to do next; applying an input to the image gives the next image and the events. It is
what executes a workflow. What a host has to provide to run it is in [machine-drivers.md](machine-drivers.md), and how to
prove a program shape in [machine-testing.md](machine-testing.md).

## The model

- A **program** (`MachineProgram`) is an immutable list of instructions with a liveness table for each instruction,
  the versions it was built from and a fingerprint over them.
- A **run image** (`RunImage`) is the whole state of a run between two instructions: identity, program fingerprint,
  parameters, trigger envelope, clock, instruction pointer, frames, handlers, live values, skipped nodes, the pending
  start or wait and the per-leaf retry state. It holds no resolved leaf inputs. The start chain is part of it, so it
  survives a park and a recovery.
- `MachineCore.Start`, `Decide` and `Apply` are pure functions. They do no I/O, read no clock and keep no state; the
  time is an argument. `Decide` answers an action and `Apply` takes an input and returns a `MachineStep`: the new
  image and the events it produced.
- A **driver** is whatever loops Decide, runs the leaf the action names, and applies the answer. The machine says
  what to do; it never waits, persists or owns a run.

## The instruction set

The instructions are internal, and the list is described here rather than named:

- a **leaf** runs one block, and an **evaluation leaf** binds the inputs of a container or call node and runs nothing;
- a **jump** and a **conditional jump** move the instruction pointer;
- a **branch enter** and **branch exit** open and close the arm of an `IfElse` or `IfPresent`;
- a **loop enter** and **loop next** run a `WhileLoop`, `ForLoop` or `IterateOver` body, with a loop frame in the image
  that holds the index, the running value of a `ForLoop` and the outputs collected so far;
- a **region enter** and **region exit** wrap a container, a call or a leaf's retry with the node's error policy,
  retry and timeout, and a region frame holds the start, the deadline, the retry attempt and the backoff;
- a **try enter** and **try exit** open and close the parts of a `TryCatch` (try, catch and finally), with a handler
  table in the program and the active handlers in the image;
- a **call** and a **return** run another workflow: the call pushes a call frame (`RunImageCallFrame`) and the callee's
  single return pops it;
- an **end** builds the run's outputs.

Each node is addressed by a **node path** (`MachineNodePath`): the node's id, with the sub-canvas it sits in when it is
inside a container or a callee. **Liveness** says, for every instruction, which values the run state holds before and
after it, so an image keeps only values that a later instruction reads. The **fingerprint** covers the program's
versions (workflow, version, definition digest and dependency hash), its instructions and bindings, the owners of the
workflows it calls, the block shapes and its liveness. The dependency hash covers the compiler version, the type vocabulary,
the expression namespaces, the ports resolved outside the graph and the checked types of the helpers the expressions read.
An image written for one program is refused by another (`run_image_program_mismatch`), so a helper deleted or changed in
type during a park, or an upgrade that adds a type, ends a parked run.

## Regions and Try

A container node becomes an evaluation leaf, a region carrying the node's error policy, retry and timeout, the control
instructions of its kind and its bodies. A region that is retried restarts its body; its deadline is in the image. A
container that repeats an ancestor's id, or nests more than ten deep, fails its region when its body is entered.

A `TryCatch` node is lowered to its three parts. The image holds the active handlers, with the six fields the error
Catch reads and how Catch ended, which is what Finally concludes from. A failure that leaves a node under `FailWorkflow`
goes to the nearest enclosing handler or region. A handler is dropped when a region around it restarts. A Rethrow that
reaches a Try is caught by that TryCatch's Catch, and its Finally runs. A run deadline or a cancel inside Try ends the
run at once, with no Catch, no Finally and no step for the TryCatch node.

A failure that passes a loop, a branch, a container or a called workflow keeps the code and category of its cause, so
the run's outcome, a Catch around the container and the `_error` of the container name it. A Rethrow passes on the code
and category of the error its Catch is handling, and a TryCatch whose Catch or Finally fails too passes on those of the
last failure that has a code. A container's own timeout has the code `block-failed`, and a run's own timeout ends the
run `TimedOut` without a failure and without a code.

The timeouts around a Try act as follows. The TryCatch node's own timeout, firing while Try runs, also inside a TryCatch
nested in it, is the Try error: any nested handler is dropped, and Catch and Finally run with the timeout cleared for the
rest of the attempt. Firing first in Catch or Finally, it fails the node's region, which is retried under the node's
policy. A container around a Try that runs past its own timeout fails with it and is retried.

## The history

The events a transition emits are the vocabulary of the history tables, and the library turns them into rows without a
driver reading them. `MachineHistoryProjection.Project` takes the events of one commit, the `MachineHistoryCursor` the
previous commit returned (`MachineHistoryCursor.Initial` for the first) and a `MachineHistoryOptions`, and answers a
`WorkflowHistoryBatch` and the next cursor. It does no I/O. `WorkflowHistoryWriter.StageAsync` in
`ReeveWorkflow.EntityFrameworkCore` adds the batch to the caller's `WorkflowDbContext`. The batch type lives in
`ReeveWorkflow.Core`, so the persistence package does not reference the machine. The writer saves and commits
nothing: the caller opens the transaction, stages the history beside the run's image, saves and commits, so a run's
history and its state land together or not at all. A context with no open transaction is refused with
`history_writer_transaction_required` before anything is touched, and a batch whose rows belong to another run than the batch names with `history_writer_batch_inconsistent` before anything is staged.

- **One row per run.** `workflow_execution_logs.id` is the execution id. The first `RunStarted` opens it as running at
  the instant the run was admitted, with the owner, the start chain (a JSON array of workflow ids) and the start kind,
  which the options carry because the events do not; a later `RunStarted` moves its `attempt_number`. Its steps and entries carry an `AttemptNumber` column, named as the other columns of those two tables are. `RunFinished` with
  `WillRetry` false ends it: status, completion time, the message as the error message and, for a
  succeeded run, the outputs, cut per value. It never sets a failure reason, which belongs to a refused start. `WillRetry` true leaves the row running and the cursor remembers the ending. A cancel before the next attempt
  of a run that never parked emits no event; the driver calls `MachineHistoryProjection.CloseAfterCancel`, which ends the
  row as the last attempt ended, with the instant that attempt ended as the completion time. A run that has parked is
  refused (`machine_history_run_parked`): the core ends such a run with events of its own. A run that is ended by name,
  not by the core, is closed with `MachineHistoryProjection.CloseWithFailure(cursor, options, failure, at)`: the row ends
  failed at `at` with the failure's message, the wait and the pending retry are forgotten, and no step or entry is
  written. A cursor whose row was ended already is refused (`machine_history_run_ended`).
- **Steps.** One step per `NodeFinished` that the options admit, with the attempt number, and a sort order that counts
  across every attempt of the run; attempts are numbered across the run, not within a segment. A node is named by its
  own id, whether it sits in the root run, in a container or in a callee. The callee's steps and entries
  sit under the root run's row, and both tell callees apart by their `CallStackJson` column: the calls the node sits in,
  null for a node of the root workflow. `NodeStarted`, `NodeLogged` and `NodeFinished` carry it, and the events of a call
  node itself carry the calls of its caller. `NodeWaiting` of a wait that
  parks writes no step: the node writes one when it wakes, with the instants it started and ended at. A durable sleep
  writes its step at its wake too. `NodeStarted` and `CallEntered`
  write nothing. A callee replayed after a wake records its step. A cancel while a leaf waits leaves no step for it,
  and a failure after the caller cancelled records no step and no error log for the leaf and the containers it escapes.
- **Recording rules.** With trace mode `None` only a step that carries an error is written,
  and only `Full` writes a step's inputs and outputs. The inputs were masked and cut once when the event was built and are
  written as they are; the outputs are cut per value at `MaxPayloadValueBytes`. Log entries are written only when
  `RecordLogEntries` is true, and none once the run has parked. The entries
  of one transition share the instant of the transition, and the read API orders entries by that timestamp alone, so their
  order within a transition is not guaranteed on read.
  `MaxRecordedSteps` bounds the steps and the entries of one segment, and a step or entry carrying an error is admitted up
  to twice the bound. A segment begins with every attempt and when a wait that parks the run ends, whether it ended in a
  wake or a failed wake. A durable sleep is not a park for the history: it neither begins a segment nor stops the
  entries. A callee's steps count in the root run's segment.
- **The read API** (`IWorkflowCatalog`) answers each step and log entry with its attempt number, each step with its call
  stack as each entry has it, and the execution detail with `GrantedAtUtc`, the instant the run was first granted a place,
  read from the run's row in `machine_runs`. It is null for a run with no such row. The steps and entries of such a run
  have attempt number 1, and its steps no call stack.
- **The cursor** holds the next sort order, the counts of the current segment, the current attempt, whether a node waits, whether
  the wait parks the run and whether the run has ever parked, the ending of an attempt that a retry follows, and whether the row is ended. It
  round-trips through `ToJson` and `FromJson` with source-generated serialization; `FromJson` refuses text that does not
  read, names an unknown member or describes no run's cursor with `machine_history_cursor_malformed`.

| Code | Refused |
|---|---|
| `machine_history_attempt_mismatch` | An event of another attempt than the current one, or before the first `RunStarted`. |
| `machine_history_attempt_out_of_order` | A `RunStarted` that is not the first attempt of a new run or the attempt after one that ended for a retry. |
| `machine_history_run_mismatch` | A later attempt of another execution than the one the cursor follows. |
| `machine_history_run_ended` | An event, an attempt or a close (`CloseAfterCancel`, `CloseWithFailure`) after the run's row was ended. |
| `machine_history_retry_pending` | An event other than `RunStarted` while the run waits for its next attempt. |
| `machine_history_wake_without_wait` | A `NodeWoke` for a run that does not wait. |
| `machine_history_no_ending_to_close` | `CloseAfterCancel` for a run whose last attempt did not end for a retry. |
| `machine_history_run_parked` | `CloseAfterCancel` for a run that has parked. |
| `machine_history_event_unknown` | An event of a type the history does not know. |
| `machine_history_cursor_malformed` | A stored cursor that does not read. |
| `history_writer_batch_inconsistent` | The row a batch opens, or one of its steps or entries, belongs to another run than the batch names. |
| `history_writer_transaction_required` | The context has no open transaction. |
| `history_writer_run_missing` | A batch writes to the row of a run that has none, including a batch that only adds steps or entries. |
| `history_writer_run_not_running` | A batch writes to a row that something else already ended. |

The projection refuses by throwing `MachineHistoryException` and the writer `WorkflowHistoryWriteException`; each holds
the code. Every `machine_history_*` refusal and `history_writer_batch_inconsistent` is a defect of the driver, which hands
over events out of order, a cursor it did not get from the projection, or a batch it changed. `history_writer_run_missing`
means the batch that opens the run was never saved or its row was deleted, and `history_writer_run_not_running` means
something else, such as a change made by hand, already ended the row. None is repaired. For those two, ending the run by
name is refused as well, because it writes to the same row: every commit that writes history is refused and the run keeps
its row and its place, while a commit with nothing to write still goes through, so an idempotent leaf may run again.
Delete the run's row from `automation.machine_runs`: its waits go with it, its place is free at the next
reconcile, and the kernel answers `Lost` or `Missing`. For every other refusal, end the run by name.

## The run store

`IMachineRunStore` in `ReeveWorkflow.Core` and `EfMachineRunStore` in `ReeveWorkflow.EntityFrameworkCore` keep each machine
run's row. The row is the run's single source of truth and its state machine: every change of it is a conditional update
in one transaction that also writes the image, the history rows (`WorkflowHistoryWriter.StageAsync`) and the wait index.
The store decides every run and budget rule; a driver only chooses when to call it. It handles the image as UTF-8 JSON
bytes it stores as given, the history cursor as opaque text and the history as a `WorkflowHistoryBatch`, so the persistence
package does not reference the machine package. It needs PostgreSQL: the budget lock is `SELECT … FOR UPDATE`.

- **Tables**, in schema `automation`. `machine_runs` holds one row per run: the state, the parked kind, the outcome, the
  `revision`, the `wait_sequence`, `admission_order` (an identity column, the queue order), the image as `bytea` (not
  `jsonb`, which reorders keys), the history cursor, the owner, the automation, the start kind, the trace mode, whether log
  entries are recorded, and the instants it was admitted, granted, finished and last updated, and `root_version_id`, the
  version of the run's own workflow it was started with, which the store takes from the pin of that workflow; it can be null.
  `pinned_workflow_ids` and `pinned_version_ids` are two arrays of the same length: the workflow versions the run's image pins. Indexes on `(admitted_at, execution_id)` and `(workflow_id, admitted_at, execution_id)` serve the list.
  Check constraints keep the
  state, parked kind and outcome to their names, a parked kind exactly while the state is `Parked`, and an outcome exactly
  once it is `Finished`. `machine_run_budgets` has one row per workflow, created on first use: it is locked whenever a place is given out, and holds the stamp of the workflow's [book](#the-book) in `book`.
  `machine_run_waits` is the wait index.
  Deleting a workflow deletes its own runs' rows. A pin that names the workflow as a callee in another
  workflow's run stays, because nothing ties it to workflows or versions. The Editor refuses to delete a
  workflow that has a run not yet `Finished` (`WorkflowHasActiveExecutionsException`); finished
  runs do not block the delete and go with it. On PostgreSQL the delete locks the workflow's row (`FOR UPDATE`) before it
  reads or counts anything, so a start in flight commits first and is counted, and a later one waits and is refused as
  `run_store_workflow_missing`.
- **Lists.** `ListUnfinishedAsync` answers the rows that are not finished, in admission order. `ListAsync` answers one page
  of the rows that match a `MachineRunQuery`, finished ones included: by workflow, by execution ids (an empty collection
  matches nothing), by `MachineRunStatuses` and by the instant of admission, which the history calls the run's start, both
  bounds inclusive. A filter left null does not filter and the set ones all have to match. A status choice matches a run
  in any of its states, parked with any of its kinds or finished with any of its outcomes, so "running or failed" is the
  state `Running` and the outcome `Failed`; a choice with nothing in it matches nothing. The order is admission instant
  descending, then execution id descending. Pages count from 1 and hold 50 rows unless asked otherwise, at most
  `MachineRunQuery.MaxPageSize` (1000); `HasMore` says whether a later page holds any run. A page below 1, a page size
  outside that range or a page whose first row lies past `int.MaxValue` is an `ArgumentOutOfRangeException` before any
  read. A row carries `UpdatedAt` and `RootVersionId` and never the image or the history cursor. The default of
  `ListAsync` on `IMachineRunStore` throws `NotSupportedException`, so a store of a host's own, or one that wraps another,
  implements or forwards it. The two indexes serve the order, the workflow and the start time, not the statuses, so a
  status that few runs have reads through the history; for the unfinished runs of a workflow use `ListUnfinishedAsync`.
  Pages are offsets, so a run admitted between two reads shifts the rows and a page can repeat one, and a row deleted
  between two reads makes a page skip one.
- **States.** `StartAsync` decides a start against the budget and stores the run as the decision says, in one transaction:
  `Running` (granted: the history is opened), `Queued` or `RestartPending`, at revision 1. A refused start is not stored;
  the answer carries the row it would have had, for the caller's audit. `Admitted` is a run stored but not decided yet:
  `AdmitAsync` stores one, and `DecideAsync` decides it as a start is decided and deletes it when it is refused. The two
  serve a host that stores and decides in separate steps, and the default of `StartAsync` on `IMachineRunStore` calls
  them, so a store of a host's own works without it; a store that wraps another forwards both overloads of `StartAsync`. `PromoteAsync`
  grants places to `Queued` and
  `RestartPending` rows. `CancelPendingAsync` finishes an `Admitted`, `Queued` or `RestartPending` row as `Cancelled`
  without history. A granted run moves only by `CommitAsync`:

| From \ to | Running | Parked(kind) | Finished |
|---|---|---|---|
| Running | yes | yes: the wait sequence moves by one and the keys are indexed | yes |
| Parked(Sleep) | yes | only Sleep; the index is untouched | yes |
| Parked(Trigger or Recheck) | yes, if the wake rule allows | only the same kind; the index is untouched and the keys are ignored | yes |
| any other state | no | no | no |

- **Places.** A run holds a place while it is `Running` or `Parked(Sleep)`, in every mode; `Parked(Trigger)` and
  `Parked(Recheck)` hold none. The capacity is 1 in Single and Restart and `MaxConcurrentRuns` in Parallel and Queued.
  `MachineRunBudget` decides, from the workflow's settings and its other runs that hold a place, wait for one or are not decided yet:

| Mode | A start (`StartAsync`, `DecideAsync`) |
|---|---|
| Single | Granted when nothing holds a place and no row is `Queued` or `RestartPending`; otherwise skipped, as `single_mode_parked_sleep` when every holder is a parked sleep and `single_mode_already_running` otherwise. |
| Restart | Skipped as `restart_mode_superseded_by_a_newer_trigger` when a start admitted later is `RestartPending`, `Running` or `Parked(Sleep)`, which only a run stored before its decision meets. Otherwise every other `RestartPending` start stands aside (deleted, returned in `StoodAside`) and it is granted when nothing holds a place, else it becomes `RestartPending` and names the holders in `Superseding`, which the caller cancels. |
| Parallel | Granted while the holders are under capacity; otherwise overflow as `concurrency_limit_reached`. |
| Queued | Granted while the holders are under capacity and no row is `Queued`; otherwise queued while the `Queued` rows are fewer than `MaxQueuedRuns`; otherwise overflow as `queue_disabled` when `MaxQueuedRuns` is 0 and `queue_full` when not. |

  Overflow leaves no row: `Drop` and `Log` refuse it as `Dropped`, `Error` as `Errored`. `PromoteAsync` takes the
  `Queued` and `RestartPending` rows in admission order, keeps only the newest in Restart (the others stand aside) and
  grants the first `capacity − holders`. A wake (`CommitAsync` from `Parked(Trigger)` or `Parked(Recheck)` to `Running`)
  in Single is `PlaceTaken` while any row holds a place or is `Queued` or `RestartPending`; in Restart while any row holds a
  place or is `Admitted` or `RestartPending`, so a resume is held back while a newer start is pending; in Parallel and
  Queued it takes a place without waiting and may exceed the capacity. A `PlaceTaken` writes nothing and the run stays parked.
- **Lock order.** Each operation is one transaction at the default isolation. A transaction that changes the places of a
  workflow first locks the workflow's row (`FOR KEY SHARE`, which only a delete of the workflow waits for) and its budget row in
  one statement, creating the budget row when there is none and giving it a new stamp, and reads the settings and the runs in a
  statement issued after the lock returned, so it sees what earlier holders committed. Run rows are locked after that. Two processes that both believe they own a
  run, or a wake and a start, are therefore serialised by the database. A transaction that holds a run row never waits for
  a budget row, so no two wait for each other. A commit locks the budget only for a wake that takes a place back.
- **Retention.** The execution-history sweep (`AddWorkflowRetention`) deletes the rows of finished runs whose
  `finished_at` is older than its `RetentionDays`, oldest first, in batches, and their waits with them. An
  unfinished run is never deleted, however old. A partial index on `finished_at` over finished rows serves the sweep.
  The same sweep rewrites the image of a run finished longer than `ValueRetentionDays` ago without its values. That
  happens at the first sweep after the window, so an image holds them up to `SweepIntervalHours` longer, and longer
  while a backlog is worked off. Once it is cleared, the outputs, parameters and trigger of the run cannot be read
  from it; the revision does not move. A partial index on `finished_at` over
  the finished rows not yet rewritten (`image_scrubbed` false) serves it.
- **The ETag.** `revision` moves by one at every change of a run's state; the retention sweep's rewrite of a finished image
  leaves it. `CommitAsync` refuses wait keys and a history batch of another run
  before it reads anything. It decides from the row the writer holds (`MachineRunCommit.Current`) and reads the row only for
  a commit that carries none. One conditional update then writes the state and the image: it takes the row only at the
  expected revision, and, when the commit brings history for a row that is open already, only while that history row is
  `Running`. A matching revision guarantees that the state the commit was decided from is the stored one. When the update
  takes no row, the store reads why and answers `Conflict`, `Missing` or the history writer's refusal. A writer whose row
  is stale gets a `Conflict`, except for a move that its own row does not allow, which is refused as
  `run_store_transition_invalid` at once. None of its image, history rows or index rows is written.
- **Settings.** The settings a decision applies are read after the budget lock is taken, or, for a start under a book, compared
  with the workflow's row by the insert itself. A change of the settings saved while a decision waits for the lock may count
  from the next decision on.
- **An unknown outcome.** An exception of `StartAsync` means that nothing was stored, except `run_store_start_unconfirmed`:
  the commit was sent and its answer lost, so the run is stored and decided or not there at all. The default on
  `IMachineRunStore` answers the same code when its admission or its decision threw anything but a refusal of the admission.
- **Pins.** `StartAsync` and `AdmitAsync` store the run's pins, from `MachineRunAdmission.PinnedVersions`, in its row; an admission whose pins are empty or repeated is refused as `run_store_pins_invalid` before anything is written. They count while the run is
  unfinished: a finished run keeps them in its row and nothing asks for them. `FindPinnedAsync(versionIds,
  workflowIds)` reads the unfinished runs and answers one `MachineRunPinned` (execution id, workflow id, version id) per pinned version that is in
  `versionIds` or belongs to a workflow in `workflowIds`, in admission order; a null or empty list matches nothing. It is
  what `WorkflowVersionRetentionService` asks to keep the versions an unfinished run still needs, and what a host's
  plugin-uninstall check can ask; the answer is an unlocked snapshot. The sweep's delete statement repeats the check, so
  what remains is an admission that commits after that statement: for a callee version its run ends by name when it links, as
  `machine-link-callee-unavailable`; for a root version its grant fails on the history row's foreign key to the version: a start is
  then not stored, and a run that waited fails to be promoted until an operator cancels it.
- **The wait index.** Parking from `Running` moves `wait_sequence` by one and writes one `machine_run_waits` row per key;
  leaving `Parked` for `Running` or `Finished` deletes the run's rows; parking again in the same kind keeps them.
  `FindWaitersAsync` answers the runs waiting on any of some keys. A sleep has no key, a trigger at least one, and a key is
  never blank or repeated. Parking again in the same kind still checks the keys and then ignores them.
- **History at the grant.** `StartAsync`, `DecideAsync` and `PromoteAsync` call the `opening` function the caller supplies, a pure
  function of the snapshot of the run just granted (state `Running`, the new revision; the row of a start has no admission
  order yet), for every run they grant, stage the batch it
  returns and store its cursor in the grant's transaction. When it throws, the transaction rolls back and the exception
  propagates. A commit stages `MachineRunCommit.History` the same way; a batch the writer refuses rolls the commit back whole.
- **Image size.** The store records the byte length of the image of every run it stores and every commit that writes one, as
  `IWorkflowMetrics.RecordRunImageSize` (the histogram `workflow.run.image.size`, unit `By`). There is no cap and no
  warning here; the size is for an operator to watch.

| Code | Thrown |
|---|---|
| `run_store_run_exists` | `StartAsync` or `AdmitAsync` for an execution id that is stored. Nothing was written. |
| `run_store_transition_invalid` | `CommitAsync` asks, from the row the writer holds or else from the stored one, for a move the table above does not allow. A defect of the driver, which commits from a state it has not read. Nothing was written. |
| `run_store_wait_keys_invalid` | A park with blank or repeated keys, a trigger with no key or a sleep with a key, including a park in the same kind that would ignore the keys. A defect of the driver. Refused before the store reads anything; nothing was written. |
| `run_store_history_run_mismatch` | A commit, or the `opening` of a grant, carries a history batch whose `RunId` is not the run it is for. A defect of the driver or of the opening function. Refused before anything is staged; a grant rolls back. |
| `run_store_opening_not_opened` | An `opening` returned a batch with no `Opened` row for a run it was granting. A defect of the opening function. A grant rolls back. |
| `run_store_pins_invalid` | An admission with no pinned version, or the same workflow version twice. A defect of the caller; `MachineRunAdmissions.Of` fills the pins from the image. Nothing was written. |
| `run_store_workflow_missing` | `StartAsync` or `AdmitAsync` for a workflow that does not exist. Nothing was written. |
| `run_store_start_unconfirmed` | The commit of `StartAsync` was sent and its answer lost, or a store that decides in a second transaction failed there. Look the run up with `FindAsync` before starting it again; when it is there, the next reconcile decides and drives it. |

`MachineRunStoreException` holds the code. The refusals are not repaired: fix the driver. An admission that loses a race on
the same id is also `run_store_run_exists`.

### The book

Whoever gives out places can remember what the last answer about them said, so that a start that finds one free reads
nothing. `MachineWorkflowBook` is that memory: a stamp, the settings, and the runs that hold a place, wait for one or are not
decided. The decisions that grant, queue or refuse a run and the promotions of `EfMachineRunStore` carry the book after them, and the
overload of `StartAsync` that takes one uses it. One rule keeps it true:

**Whoever gives out a place does it under the current stamp or replaces the stamp.** Code that gives out a place in any other
way breaks the limit of the workflow's mode without an error.

- **Under the stamp.** A start that the book grants, with nobody waiting to stand aside, is one `INSERT … SELECT` that locks the budget row
  and stores the run only when the stamp and the workflow's settings are those of the book. The stamp stays, because the caller
  adds the run to its book. The lock is exclusive (`FOR NO KEY UPDATE`): with a shared one two transactions can wait for each other.
- **Replacing it.** Any other start, a start whose insert stored nothing, a decision, a promotion and a wake write a new stamp and then
  read the settings and the runs. Every book answered before is out of date from then on.

A book never misses a run that holds a place, or it is out of date. It may name runs that gave theirs back, since a commit
that ends or parks a run leaves the stamp alone; a start that does not fit is therefore never refused or queued from the book, only after
the stamp was replaced and the runs were read. The store cannot tell two starts under one book apart, so a book serves one call:
hand it over once and go on with the book of the answer. An exception leaves the caller without one.

| PostgreSQL store | Statements | Reads |
|---|---|---|
| A start granted under the book | 2 | 0 |
| A start granted without one | 4 | 1 |
| A refused start | 3 | 2 |
| What a wake adds to its commit | 2 | 1 |

## Linking and its refusals

`MachineLinker` builds a program. `LinkStartAsync` links a run that starts and returns the `MachineLinkedStart` that
`MachineCore.Start` takes; `LinkResumeAsync` links a run that is resumed, from the versions of the run's manifest, and
returns a program that cannot start a run. Each distinct callee is lowered once. A SubWorkflow node is a region around a
call instruction, and every callee ends in one return. At start the linker applies the start refusals of the core to the
linked program, then asks the host's `ILinkGate` once per distinct callee, last. A resume asks no gate.

A callee is read when the program is linked, so one deleted, unpublished or given import warnings afterwards does not
stop a later call of that program. A callee block type that is not registered refuses the start. The host's argument validator is not bounded by
the call's timeout and runs once per call execution, not once per retry.

| Code | Refused |
|---|---|
| `machine-container-not-lowered` | A node with sub-canvases that is not an `IfElse`, `IfPresent`, `WhileLoop`, `ForLoop`, `IterateOver` or `TryCatch`. |
| `machine-subworkflow-not-linked` | A node that calls another workflow, where the program was lowered without linking. |
| `machine-read-of-unwritten-value` | A node reads an output of a node that no earlier instruction writes. |
| `machine-value-not-fingerprintable` | A configuration value has no JSON form. |
| `machine-container-shape-unexpected` | A lowered container's block type declares other sub-canvases than the machine lowers. |
| `machine-node-id-reserved` | A node id starts with the character reserved for the inputs of a container. |
| `machine-try-layout-malformed` | The try instructions do not form handlers. |
| `machine-call-layout-malformed` | The call instructions do not form calls. |
| `subworkflow-callee-run-policy` | A callee sets its own execution timeout or run retry; refused at start, and by `MachineCalleeRunPolicies` without linking. |
| `machine-link-gate-refused` | The `ILinkGate` refused a callee. |
| `machine-link-gate-unanswered` | The gate answered nothing for a callee. |
| `machine-link-callee-unavailable` | A callee is not available, or its declared outputs differ from the ports its call node was compiled against. |

A lowering refusal is a `MachineLoweringException`, and a link refusal a `MachineLinkException`; both carry the code.

`MachineCalleeRunPolicies` answers the run-policy refusal from a stored definition, without linking: `Find` gives one
`MachineCalleeRunPolicyRefusal` for each SubWorkflow node, at every sub-canvas depth and in definition order, whose
callee sets an execution timeout above zero or a run retry policy of more than one attempt, and `Refuse` throws the
first as a `MachineLinkException` with the same code, node and callee. The caller passes the run policy of each callee
it chooses to check, by workflow id; a node whose callee is not among them, or whose reference is not a workflow id, is
skipped. The site is the `MachineNodePath` the linker gives the same node. A host calls `Find` at save, as a finding,
and `Refuse` at admission over the root definition and each pinned callee definition, before `LinkStartAsync`. The
message is the linker's, without the callee version, which the run policy does not carry. `Refuse` names the first
refusing site in definition order; when several calls refuse, `LinkStartAsync` can name another node, and the message
for each call is the same.

## The run image

`RunImageSerializer` writes an image deterministically as JSON tagged `reeve.run-image/2` and reports its size in bytes;
the machine sets no cap. It also reads an image tagged `reeve.run-image/1`: it drops the `nextCheck` of the pending wait,
reads the rest as `/2`, and the next write stores `/2`. A value in the image is in its canonical persisted form, so a value in
memory equals the one a resumed run reads. The reader refuses an unknown or repeated member, a null list entry and a
repeated entry.

| Code | Refused |
|---|---|
| `output_not_canonical` | A leaf's output has no canonical JSON form; the node fails under its policy. |
| `run_image_constant_not_canonical` | A parameter or the trigger envelope has no canonical JSON form. |
| `run_image_program_mismatch` | The image's fingerprint is not the program's: a version or its definition, an owner, a block shape, the lowering, the compiler version, the type vocabulary, the expression namespaces, a port resolved outside the graph or the checked type of a helper an expression reads differs. |
| `run_image_format_unknown` | The bytes are not JSON, the format tag is missing or unknown, or the image does not read. |
| `run_image_live_value_unknown` | A live value names a node that is not a leaf of the program, or an output the node does not write. |
| `run_image_value_unreadable` | A stored value does not read as a value of its port term. |
| `run_image_parameter_unknown` | A parameter is not one the program's input node declares. |
| `run_image_term_unresolvable` | A payload key of the stored trigger has no term, or its spelling does not resolve. |
| `run_image_entry_repeated` | A live value, a skipped node, a leaf state or a pinned version appears twice. |
| `run_image_ip_outside_program` | The instruction pointer is outside the program. |

## Decide and Apply

`Decide(program, policy, image, now, checkedAt)` answers one of five actions. `checkedAt`, null unless given, is when the
caller last asked the recheck wait the image stands at, and changes nothing for any other image. The actions:

- `InvokeLeaf`: run this node's block, with its timeout, retry attempt and whether this is a recovery;
- `Wait`: nothing runs until `WakeAt` (a retry backoff, the start of a run attempt, or a leaf's own wait);
- `ResumeLeaf`: a leaf that waits is due, because its time came, its timeout came or a recheck is due;
- `Advance`: an input that the image and the time already determine, such as a timeout, the run deadline, or the refusal
  to replay a leaf that is not idempotent, which the driver passes to `Apply`;
- `Finished`: the run's outcome, which is `Completed` with outputs, `Failed`, `Cancelled` or `TimedOut`. The
  outputs of a run whose image the retention sweep has cleared cannot be read from it, and neither can its parameters
  or trigger.

`Apply(program, policy, image, input, now)` takes one input: `LeafStarted`, `LeafCompleted`, `LeafFailed`,
`LeafTimedOut`, `LeafWaits`, `Woken`, `WaitTimedOut`, `WakeFailed`, `RegionDeadlineReached`,
`RegionRestarted`, `RunRestarted`, `RunDeadlineReached` or `Cancel`. It returns the new image and the events: `RunStarted`,
`NodeStarted`, `NodeLogged`, `NodeWaiting`, `NodeWoke`, `CallEntered`, `NodeFinished` and `RunFinished`, which carry what
`WorkflowExecutionStep` and `WorkflowExecutionLogEntry` record.

The image is **settled at rest**: after `Start` and after every `Apply`, it rests on a leaf that can run, on a wait, or on
the run's end, so a driver can persist it at any point. The core applies the four node error policies, node retry with
a doubling backoff and no jitter that waits as data, the node timeout, the absolute run deadline and the run retry policy
with its backoff. The run's execution timeout counts from the admission, so the time a run spends `Queued` or
`RestartPending` counts, and a run that gets its place after the deadline ends `TimedOut` before a leaf runs; an attempt
that a run retry begins gets a new deadline. It refuses to replay a started leaf whose block is not idempotent
(`block_not_idempotent_during_recovery`). Inputs, events and the outcome are plain data; outputs are canonical JSON
that `RunImageValues.ReadRunOutputs` reads back as typed values.

## The debugger

`MachineDebugger` is a set of pure functions over an immutable `MachineDebugState`, in the same style as `MachineCore`: no
I/O, no clock read (the time is an argument), no state of its own and no thread. A driver keeps the state in memory next to
the run image, serialises every call with its step loop, schedules the wake of a pause and applies `Cancel`. Only
`MachineDebugger` builds a state (`Begin` is the way in) and its constructors are not public, so a state that is `Paused`
with no pause cannot exist. The state is not persisted and has no serializer: a driver that loses it (a deactivation, a
lost process) continues the run without the debugger.

- `Begin(breakpointNodeIds)` makes the first state; `SetBreakpoints(state, nodeIds)` replaces the breakpoints in any
  status. Breakpoints are node ids, compared ordinally; a null or empty id is an `ArgumentException`.
- `Gate(program, image, action, state, options, now)` is asked about every action `Decide` answers, before the driver acts
  on it, and answers `Proceed`, `Paused` (with `IsNew`, true at the first gate of a pause, so a driver announces it once)
  or `Abandoned` (the pause was not answered in time). A driver never gates a stored action again: when a pause is to be looked at again it calls `Decide` and then
  `Gate`.
- `Observe(state, program, events)` follows the events of every step, the start's too. It keeps the outputs of each node
  that finished, the last of each, and drops what a node that starts makes stale (see the snapshot below). Nodes of a
  called workflow are not kept; the call node is. A `RunFinished`, whether or not the run is attempted again, ends the
  debugging: the status is `Ended`, the gate answers `Proceed` to every action and every command is `WrongState`, so a
  debug session covers the first attempt of a run.
- `Command(state, command, now)` applies `Step`, `Resume` or `Kill` and answers `Applied` (a step or a resume), `CancelRun`
  (a kill), `WrongState` (names the status) or `Expired` (a `Step` or `Resume` that arrives at or after the orphan
  deadline); nothing changes unless it is `Applied` or `CancelRun`. A command never acts on the image: it changes the
  state the driver holds (`CancelRun` also cancels the run's token) and sets the run's "pass needed" flag.
  There is no step into, no step over (a host maps them to `Step`) and no command that changes a value.

A run is `Running`, `Paused` or `Ended`: it finished, or it was killed or abandoned and the driver cancels it.

**Where a run pauses.** The gate pauses an `InvokeLeaf` when the node is a breakpoint, or when the last `Step` asked to stop
at the next node, and the visit is the first one: not a retry of the leaf (`RetryAttempt` above zero), not a recovery, and
not a leaf of a called workflow. A node is held once per visit, before it binds its inputs and before its own retries. A container node is held once, at its evaluation leaf, which a restart of its
region does not reach again; the nodes of its body are visited again when the region restarts, so
a breakpoint in the body holds them again. A node in a loop body is held in each iteration. A call node is held; nothing
inside the callee is. The boundary nodes are no leaves, and the nodes a run
skips are never invoked, so neither is held. A pause clears the stop-at-next-node flag.

**Holding.** `Paused` carries a `MachineDebugPause`: the node path, the block type, `Since`, `OrphanDeadline` (`Since` plus
`OrphanTimeout`), `WakeAt` and a `MachineDebugSnapshot`. The driver does not act on the action and does not touch the
image. `WakeAt` is the earliest of the orphan deadline, the run's deadline and the deadline of every open region, because
those keep running while the run is held. Only the held leaf is judged against the orphan deadline: while paused, the same
`InvokeLeaf` is `Paused` again until the deadline and then `Abandoned`: the state is `Ended` and the driver applies `Cancel`. Any other action means the core has
moved past the pause, for the run's deadline or a region's: the pause ends, the status is `Running`, and the action goes
through the rules of a running run, so `Advance(RunDeadlineReached)` ends the run `TimedOut` even at or after the orphan
deadline. `Decide` does not answer another `InvokeLeaf` for an image it has already answered one for, so the gate says nothing
more about that case than that the action goes through the running rules. The pause point and the snapshot cut-off come from
the node of the `InvokeLeaf`.

**The snapshot** holds the node, the block type, `Since`, the run attempt and the last outputs of the finished nodes as
canonical JSON by node path and port, with no inputs. Each node's outputs go through `PayloadSanitizer`: names the sanitizer
treats as sensitive show `***`, and a value is cut at `MachineDebugger.SnapshotValueBudgetBytes` (16,384). Cutting the
whole snapshot is a transport concern of the host. When a node starts, and
at a pause before it, the outputs of that node and of every node after it in program order are dropped, because program order
is execution order and what they hold is from an earlier iteration, an arm of an IfElse or a region attempt; every leaf,
a container's evaluation leaf and a call included, emits `NodeStarted`.

**Commands.** `Step` and `Resume` are admitted only while `Paused` and before the orphan deadline (`Expired` after it: the run is
abandoned at the next gate unless a deadline ends it first). `Step` lets the held leaf run and holds the run at the next
node, whatever the breakpoints; `Resume` lets it run to the next breakpoint. The released leaf proceeds at the next gate on that
same `InvokeLeaf`. `Kill` is the run's own cancel. It is
admitted while `Running` or `Paused`, also at and after the orphan deadline, and answers `CancelRun` with the state already
`Ended`. The run ends `Cancelled`; a kill is not a failure. Every command in `Ended` is `WrongState`, so a `Kill` that races
the last leaf of the run can find the run already `Completed`.

**What a driver keeps.** The loop and its scheduler belong to the driver; [the driver kernel](machine-drivers.md#the-driver-kernel) runs this
protocol. How a host meets what the kernel asks of it (timers, interleaving calls, keep-alive) is the host's.

- Every call on one run's debug state (`Gate`, `Observe`, `Command`, `SetBreakpoints`) reads the stored state and stores its
  result with no `await` in between.
- A command or a wake changes nothing on the image. A command changes the debug state (`CancelRun` also cancels the run-level
  token linked into every leaf's token); then the command or the wake sets the run's "pass needed" flag and starts the loop if
  no pass is running.
- At most one pass of the loop runs at a time. A pass clears the flag, then decides, gates and applies until the run parks, is
  held or ends. It never decides with a leaf in flight and checks the token after every `await`: on a cancelled token it applies
  `Cancel` (a no-op on an ended image) and then decides, which answers `Finished`, and it invokes no decided leaf after the
  cancel. A leaf result that arrived is applied, except that an `OperationCanceledException`, and a timeout or failure that
  would end or restart the run, become `Cancel`. Before it ends it checks the flag and runs again if it is set, so a command or a
  wake that arrives while a pass is running is never lost.
- Whenever `Gate` answers `Paused`, new or not, one wake is armed at `Pause.WakeAt`.
- The run's host stays alive while the run is held, at least for the orphan timeout. A driver that loses the debug state
  continues the run without the debugger.

**Refusals.** `MachineDebugOptions.OrphanTimeout` is 300 seconds unless set, and a value outside 30 to 3600 seconds is an
`ArgumentOutOfRangeException` that says the range. The API validates nothing else: a driver that gives
the gate an image that is not the one `action` was decided for gets no help from it.

## The leaf runner

`MachineLeafRunner` runs one leaf. It binds the inputs from the image and the program through the compiled node's bindings, builds the block's context, runs the block, enforces the node timeout on its `TimeProvider`, canonicalizes the
outputs and maps a failure to its code. A leaf of a callee sees the run's execution id, so a block that counts by
execution id and node keeps one count across calls.

- **Cancellation.** A cancellation raised anywhere in one leaf's run while the caller has not cancelled, in the block,
  a helper read, a namespace lookup or the sandbox, is a retryable failure under the node's error policy. The caller
  cancelling is rethrown, and the driver ends the run as cancelled.
- **`PolicyFor`.** `PolicyFor(program)` builds the `MachineBlockPolicy` from the host's block registry: for each block
  its idempotence, whether it is a durable sleep, whether it is a standard container or call, and whether it waits by
  contract (`MachineBlockFacts`). `Decide` and `Apply` read nothing else from the host.
- **Admission at start.** The policy also carries the runner's `CompilationOptions`, and `MachineCore.Start` admits
  the start through them, and within `Start` before it applies the resilience refusals (the
  linker applies those at `LinkStartAsync`, before `Start` runs). The parameters are checked against the root's
  signature, so a missing, unknown or mismatched one is refused, and the machine stores the values the check admitted.
  As for the trigger envelope, an empty payload with no trigger id gives no envelope, and a trigger
  id with no envelope gives one at the start instant with an empty payload. Each payload key is then read as the term
  the `trigger` namespace's static check gives it, and the terms are stored with the image. When the host registers a
  `trigger` namespace of one key segment, `id` and `firedAt` always get a term; without one every key is dropped. A
  key the namespace gives no term is dropped. A refusal is a `WorkflowStartFindingsException`
  (`start-arguments-invalid`) that holds the parameter findings first and the payload findings after them, with the
  texts of the argument check; a check that throws is a `WorkflowStartRefusedException` with the code `start-admission-faulted`.
  The machine writes no row for a refusal: the host that started the run records it. A runner built without
  compilation options can read neither parameters nor a payload, so a start of a workflow that declares parameters, or
  that carries arguments or a payload, is refused as `run_image_constant_not_canonical`; build the leaf runner with
  the `CompilationOptions` the host compiles with. A root start asks the host's
  `IWorkflowStartArgumentValidator`, through `MachineStartAdmission.AdmitArgumentsAsync`. A driver
  calls it before `MachineLinker.LinkStartAsync`, with the leaf runner that runs the program's leaves, the root, the
  start, the same `WorkflowStartRequest` it gave `IWorkflowStartAdmission` and the services it gives the runner's
  `RunAsync`, and so refuses arguments before anything is linked. The call reads the parameters against the root canvas's signature
  and the payload through the runner's compilation options, exactly as `Start` does. When that finds no problem, a
  validator is registered in the services and at least one argument holds a host-typed value, it asks the validator
  once. The validator's findings are refused as `WorkflowStartFindingsException` (`start-arguments-invalid`); a
  validator that throws or answers nothing is a `WorkflowStartRefusedException` with `start-admission-faulted`; the
  caller's cancellation propagates. A runner built without compilation options is refused as `Start` refuses it. A
  request that names another workflow, version or trigger than the root and the start is an `ArgumentException`
  (`ParamName` is `request`). `Start` asks no validator.
- **One clock.** The runner requires a `TimeProvider` in its options and stamps wake instants with it. The driver
  applies them with its own clock, which must be the same one (`machine_wake_asked_outside_the_wait`).
- **Driver defects are thrown before the leaf runs.** A node that is no leaf of the program is
  `machine_context_not_a_leaf`, and an image of another program is `run_image_program_mismatch`. Neither is answered as
  a failed leaf.

## The pending-leaf rule

A leaf that has started is recorded in the image (`Pending` is started) before its block runs. If the process stops
there, the resumed run finds a started leaf. If the block is idempotent, the leaf starts again and its `NodeStarted`
is marked recovered. If it is not, the run ends `Failed` with `block_not_idempotent_during_recovery` and the leaf does
not run again.

## Waits as data

A block whose plugin implements `IWorkflowLeafWaits` answers with a result or a request to wait. There are four kinds
of wait spec in the image (`RunImageWaiting` holds the node, the spec, the start and the masked inputs the step will
record):

- a **trigger** wait names keys and an optional timeout; with a check it is a predicate wait;
- an **until** wait names a time and a duration;
- a **recheck** wait names an interval, a check, keys and an optional timeout, where no interval means the interval the
  host gives the runner;
- a **sleep** is a block the host lists as a durable sleep, lowered to a wait with its outputs computed and checked when
  it parks. Its block body is never run.

When a recheck wait is next asked is not part of the image, so a check that does not hold changes nothing and is not
stored. The caller of `Decide` keeps the instant the last check began and passes it as `checkedAt`: the wait is due an
interval after it, at once when that has passed, and at once when the caller has no such instant, as after a new
activation. A timeout that is due comes first, and `WakeAt` is the earlier of the timeout and the next check. A wait's
timeout is judged at the instant the wake call began (`AskedAt`), not at the instant the driver applies it. `Since` is
when the wait began; a wake asked before it is refused (`machine_wake_asked_outside_the_wait`).

A wait is bounded by its node's timeout. A block that waits for a trigger, a condition or a property declares the input
that holds the bound in `WaitBoundFrom`, and a node of it with no bound is refused at compile as `wait-bound-required`;
a sleep is bounded by its duration. A bound fed by a wire or an expression is not checked at compile time: a run-time
value of zero or less is the host block's to refuse. Nothing is promised beyond the bound: a long wait is best effort, and ends by name
when the program changes. A trigger wait with no key, a timeout that is not positive, or host data that is not JSON or
repeats a member name is refused as `suspend-config-invalid`.

A wake takes one of three forms: `Woken`, `WaitTimedOut` or `WakeFailed`. `MachineLeafRunner.ResumeAsync` answers a
time, a timeout or a recheck that is due, and `DeliverAsync` a delivery by key. A recheck or a delivery that leaves the
wait as it is, because its check is false or its lookup failed, has no answer (`null`). Both build the wake's outputs through the block's `IWorkflowResumedOutputs` and evaluate a template or predicate
check. Nothing but the caller's token bounds that call. A delivery that arrives at the instant of the timeout is read as
timed out, without its payload. A cancellation that is not the run's own, raised while the outputs are built, fails the
node under its policy, and a resume value that does not read fails the run.

- **Deadlines.** While a leaf waits no deadline is enforced. At the wake, the run deadline and every open region's
  deadline start again at the instant the core applies the answer.
- **`WakeFailed`.** A wake whose outputs cannot be built is built once. The restart point carries the fault, and every
  attempt of the resumed segment applies it again under the node's error policy, without running the block and without
  parking it again.
- **Run retry.** A run retry after a wake restarts from that wake with a fresh attempt budget.

## The `MachineRules` codes

A step refusal is a `MachineStepException`; its code is one of these.

| Code | Refused |
|---|---|
| `machine_instruction_not_executable` | The instruction pointer is on an instruction the machine does not execute. |
| `machine_image_not_settled` | The image rests on the end instruction or on a skipped leaf. |
| `machine_image_pending_mismatch` | The node an input or the pending state names is not the leaf the instruction pointer is at. |
| `machine_input_not_expected` | The input does not fit the image's pending state. |
| `machine_leaf_not_due` | A leaf was started before its backoff or its attempt's start time. |
| `machine_timeout_not_due` | A leaf was reported timed out before its deadline. |
| `machine_deadline_not_due` | The run was reported past its deadline before it. |
| `machine_attempt_not_due` | The run's next attempt was begun before its backoff was over. |
| `machine_restart_fault_invalid` | A restart point holds a fault the machine does not write. |
| `machine_wait_not_due` | A wait was reported timed out before its timeout. |
| `machine_recovery_not_idempotent` | A leaf started before its run was resumed is not idempotent, so it cannot start again. |
| `machine_resilience_not_applicable` | A node's timeout or retry delay is longer than a day or cannot be applied; refused when the run starts. |
| `machine_block_not_registered` | A block type the program runs is not registered. |
| `machine_container_factory_not_standard` | A container's factory is not the one of the standard blocks. |
| `machine_call_factory_not_standard` | A call node's block is not the standard SubWorkflow block or derived from it. |
| `machine_secret_input_not_maskable` | A container or call node runs a block that declares an input of secret values. |
| `machine_call_vocabulary_missing` | A program that calls another workflow was given to a runner built without the host's compilation options. |
| `machine_image_frame_mismatch` | The frames of the image are not the containers the instruction pointer is inside. |
| `machine_image_handler_mismatch` | The image's active handlers are not the TryCatch nodes around the instruction pointer. |
| `machine_region_deadline_not_due` | A region was reported past its deadline before it. |
| `machine_region_not_due` | A region was restarted before its retry backoff was over, or when it is not in backoff. |
| `machine_wait_already_timed_out` | The wait has already timed out, so a later wake is refused. |
| `machine_wake_asked_outside_the_wait` | An answer to a wait says its call began before the wait began or after the instant the core applies it. |
| `machine_wait_spec_invalid` | A wait the leaf asked for is not canonical: a blank or repeated key, a timeout or interval that is not positive, or host data that is not JSON or repeats a member name. |
| `machine_block_cannot_wait` | A leaf asked to wait and its block is neither a durable sleep nor a block with the leaf wait contract. |
| `machine_wait_block_changed` | The block a run waits at lost the leaf wait contract or its place among the durable sleeps. |
| `machine_wake_key_unknown` | A delivery names a key the wait does not wait for. |
| `machine_context_not_a_leaf` | A leaf runner was asked to run a node that is not a leaf of the program. |
| `machine_wake_lookup_failed` | A host lookup failed while the outputs of a wake that is already answered were prepared. |
