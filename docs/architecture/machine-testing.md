# Testing the machine

`ReeveWorkflow.Machine.Testing` proves a program shape of the [machine core](machine.md). It is experimental
(`RWMACHINE001`), for tests only, and takes no test framework: a failed check throws a `MachineHarnessException` that names
the scenario, the cut and the step and shows the first difference. It persists nothing, owns nothing and wakes nothing
by itself.

## The world

A `MachineWorld` holds a compiled workflow, a fake clock, the run's start and factories for the block registry, the
helper resolver, the service provider and the executor options. The factories are called again for every process and for
the 1.x executor, so nothing a block holds crosses a crash. A world also takes the effects of its recording blocks
(`RecordingLedger`), a sandbox, a recheck interval (five seconds unless set), a `Cancellation` token that stands for the
caller cancelling the run, and its `MachineDelivery`s: events from outside the run at an instant of the world's clock, each
naming a key and the data or variables it carries. `WithCallees` gives a world the workflows its root calls, and the
harness follows a callee node by the chain of call sites. A scenario (`MachineScenario`) is a name and a factory that
builds a new, independent world each time it is called.

A workflow whose expressions read helper paths is compiled with `MachineCompiledWorkflow.CompileAsync` (or
`CompileCallingAsync`), which checks them with `CompilationOptions.HelperResolver`; the synchronous `Compile` refuses such
a graph. The world's helper factory should return the same kind of resolver, because the 1.x compiler checks the paths with
the resolver of the compilation options and values are read through the world's factory.

## The reference driver

`MachineReferenceDriver` loops Decide, the leaf runner and Apply in memory over the fake clock. A backoff or attempt wait
moves the clock to its wake time. It holds waits and deliveries in memory, applies `Cancel` for a world's cancellation
(in place of a leaf's failure only when that failure would end or restart the run), bounds a run by a step limit
(`machine_driver_step_limit`) and refuses a wait with no wake time (`machine_driver_wait_never_ends`) or a wake time before
the clock (`machine_driver_wake_in_the_past`). A `Cancelled` ending for a cancel while a wake's outputs are built is not the
contract: a host stop or a cancel at that point must leave the run parked.

The reference driver and `MachineWorld` model no host admission, so they do not call `MachineStartAdmission`; a test
that needs the host's start-argument validator asks it itself before the world links.

## Leaf modes

A world runs its leaves in one of two modes, chosen by the world (`MachineWorld.LeafMode`) and never entered by fallback.
An undefined value is an `ArgumentOutOfRangeException`.

**Pumped** is the default. Every leaf, and on 1.x the whole walk, runs on the harness's thread. A queue-owning
synchronization context is current while a run starts; then the harness drains the queue and, while the run has not
completed, moves the clock to the next due timer of any kind. A block must complete synchronously, wait on the world's
`TimeProvider`, or wait on its own token through a registration. Before the clock moves, the harness refuses a run with
`machine_driver_left_the_pump` if it has seen a callback posted or sent from another thread, a world timer created,
changed or disposed from another thread, the world's clock read from another thread, or the run complete on another
thread. A wait with no timer due is refused with `machine_driver_leaf_stuck` or `machine_driver_one_x_stuck`. Any other hop
to the thread pool (`Task.Yield`, `Task.Run`, `WaitAsync`, a service that does I/O) gives an undefined result, possibly a
spurious timeout, and pooled or I/O-backed blocks cannot run under it. It is the mode for a program that exercises a node
or run timeout.

**Awaited** is for blocks that do real asynchronous work. The driver starts each leaf on the calling thread with no
synchronization context and awaits it normally, and the 1.x walk is awaited the same way. The clock never moves while a
leaf runs; it moves between steps, on the machine to the wake time of a wait, and on 1.x to the due time of the earliest
live delay timer the executor created through its own view of the clock. Awaited mode never fires a node or run timeout: a
wait that reaches the run's or a region's deadline is refused with `machine_driver_awaited_timeout_needed`. The harness also
refuses:

- a timer of the world's clock with a due time, created by anything that runs in a leaf other than the runner's node-timeout
  timer and the executor's retry delays, timeouts and run deadline (`machine_driver_awaited_leaf_waits_on_the_clock`), even if
  the timer was disposed and the leaf completed; the options factory may use the `TimeProvider` it receives only as the
  options' `TimeProvider`, and a factory that does not read it is an `ArgumentException`;
- a timer created while no leaf runs, between leaves, between 1.x attempts or between a cut and a later resume
  (`machine_driver_awaited_timer_outside_a_leaf`);
- a clock move past a live timer that neither the runner nor the executor created
  (`machine_driver_awaited_advance_fires_a_timer`), checked before every move;
- a leaf that moves the clock (`machine_driver_awaited_clock_moved`);
- a 1.x delay cancelled from another thread after the harness chose to move the clock to it
  (`machine_driver_awaited_wait_cancelled`);
- a block that `CanSuspend` and does not implement the leaf wait contract (`machine_driver_awaited_block_can_suspend`).

A leaf is accepted only once it has completed and no operation on a world timer is in progress, so the verdict never depends
on thread timing. Under awaited mode a host service's timestamps are frozen unless it follows the world's clock: a service
that leaves use takes a pinned `FakeTimeProvider`, which is not the world's, for its own guards and timeouts. A service that
needs timestamps that follow the world's clock and guards of its own takes two providers, for example `MachineWorld.Time` as
the plain `TimeProvider` service and the pinned one as a keyed service. Polly's jitter on 1.x against the machine's
un-jittered delay can turn a wait that reaches a deadline on one side only into a one-sided
`machine_driver_awaited_timeout_needed`; run such a program pumped. Not detected: a leaf that waits for its node timeout on
its own token (it hangs until the test's hang guard), a resolver that waits on the executor's view, and a block that reads a
clock other than `MachineWorld.Time`.

## The cut-anywhere harness

`MachineHarness.CutAnywhereAsync` runs a scenario once without a break and then again for every persist point, which is
every applied input, including the point after a leaf is started and before its block runs. Each time it writes the image
to JSON, drops everything else, boots a fresh process (the program lowered again, a new block registry, helper resolver,
runner, policy, service provider and core) and drives the run to its end from the image alone. A cut is resumed at the
instant it was cut; a cut that the continuous run follows with a wait is also resumed strictly inside that wait; a crash in
the middle of a leaf is also resumed one second later, or half the time left to the run's deadline when that is less, and
that variant is skipped when the continuous run ended at its deadline, or the world has deliveries, which sit on the
world's timeline. The outcome, the events, the final image and the effects each recording block counted must equal the
continuous run's. At a crash in the middle of an idempotent leaf the events gain exactly one `NodeStarted` with `Recovered`
set; a leaf that is not idempotent must end the run `block_not_idempotent_during_recovery`.

## The differential check

`MachineHarness.DifferentialAsync` runs a scenario on the machine and on 1.x and compares the outcome, the run-ending
message, the steps and the log. A difference that is intended is named in a `MachineIntendedDifference` that states the
lines each side shows for one node, and for a call, one call (`Call`, the zero-based position of the call among the calls
of the run in the order they were entered; on 1.x, the order its child runs were opened). The check refuses an entry the
machine does not show, one 1.x does not show, and one that shows no difference. An outcome or message entry takes no
`Call`. The report counts the compared lines and two numbers that show which side ran: `OneXCalls`, the child runs the 1.x
engine opened, and `OneXParks`, the suspension rows its waker resolved. Both are 0 on the walk path.

### Which 1.x side runs

The **engine path** runs when any of these holds:

- the world has deliveries;
- the linked program has a call;
- a leaf's block can park (it implements `IWorkflowLeafWaits`, or its factory can suspend).

Otherwise the **walk path** runs. It compares every attempt, labelled `attempt N:`, and ends a parked run with an
exception. 1.x runs with Polly's retry randomizer fixed at 0.5, so a jittered retry delay is repeatable; the machine applies
the un-jittered delay, so a program whose run deadline falls between the two schedules must name the difference. A program
in which the run's deadline cancels a 1.x retry delay or a 1.x durable sleep has an undefined 1.x result and is left out.
Both paths refuse a world that starts with a start chain, because 1.x has none.

The engine path runs the 1.x engine with its run scope, stores, waker and resumer. The world's block registry, helper
resolver, services, sandbox and compilation options are wired into the first segment and into every resumed one, the
waker reads the expression namespaces of the world's executor options, resolved over a scope of the world's services, and
the world's payload cap applies to both. The run starts as the workflow's owner, so a scenario starts as
`MachineCompiledWorkflow.OwnerId`.

Each run scope has its own view of the run journal, as each scope of a host has its own database context. A scope that
loads a run holds its own copy, and another scope sees a change to it only once the first scope has saved. What the
comparison reads is the saved state.

### What the engine path refuses

Each of these is an `ArgumentException` that names the cause and the remedy, raised before either side runs:

- a `Cancellation` token that can be cancelled, because resumed 1.x segments never see it;
- a start as a user other than the owner;
- executor options with `ParkSleepWhenAtLeast` set, because a parked 1.x sleep reads the wall clock;
- a start the stored workflow would refuse: a written `MaxAttempts` below 1, a backoff strategy other than `fixed` or
  `exponential`, or a run timeout of 0 or less;
- a run retry that waits between attempts (any backoff above 0 ms), because the 1.x backoff is a real delay during which the
  world's clock stands still, so the two clocks would drift apart; write `InitialDelayMs = 0`;
- a program that calls its own root, directly or through a callee, when its start sets a run timeout or a run retry,
  because 1.x applies both to the called root as well and the machine does not.

A delivery is checked when it is due: more than one parked wait that is not a sub-workflow wait, a key the parked wait does
not have, variables sent to a wait that is not a predicate wait (or none to one that is), and any delivery to a sleep are
each an `ArgumentException`.

### Instants, deliveries and passes

The schedule comes from the rows 1.x parked, not from the machine's events. The harness starts at the instant the first
segment left the clock, and handles each instant in turn: it delivers what is due, then runs waker passes until a pass moves
nothing. A row is due when its `TimeoutAtUtc` is not after now.

- A delivery reaches 1.x only when the parked row was written before it and it is not later than now; any other delivery is
  dropped, as the reference driver drops one outside the wait. A delivery with no parked wait is dropped too.
- A delivery goes to the one parked wait whose kind is not sub-workflow, by its suspension id, with the reason taken from
  the row's kind: `Trigger` and the data for a trigger wait, `Poll` and the variables for a predicate wait, `HelperChange`
  and nothing for a template wait.
- The next instant is the earliest instant strictly after now among the next delivery, a parked wait's timeout, and, for a
  template wait, the next multiple of the world's recheck interval after it parked. A sub-workflow row is skipped, because
  its timeout is the maximum time and its child's rows give the instant.
- 1.x reads no recheck interval of the block's own, so it rechecks a template wait at the world's `RecheckInterval`. A
  recheck wait whose own interval differs from the world's shows a difference, which the scenario either names or avoids by
  setting the world's interval to the block's.
- A row due at the instant and still parked after the passes, and a parked run with no next instant, end the run with
  `machine_driver_one_x_stuck`.

### The clock and the blocks of the engine path

The 1.x engine always runs on the thread pool, so the thread contract of pumped mode binds the machine side only. The
engine's clock is a view of the world's tracked clock, so an engine timer and a block's timer on `MachineWorld.Time` sit in
one registry. The harness moves the clock to the earliest non-periodic timer of the registry, deadlines included, whenever
one of these is pending: an engine wait (a backoff, a sleep), a live block wait on the world's time, or, with a ledger, a
hanging block. The engine's own periodic timers never count. A move to a timer that is not ahead of the clock is refused
with `machine_driver_left_the_pump`.

- A block creates **one world-time timer per await**, awaits it at once and reads no clock in between, because a timer
  created on the registry wakes the harness at once. A second live timer of a block while one is live ends the run with
  `machine_driver_one_x_second_world_timer`; this also refuses two parallel branches that wait on world time and a block that
  puts a world-time deadline on its own world-time delay.
- A block that waits on its own cancellation token needs the world's `RecordingLedger`, or the run ends in
  `machine_driver_one_x_stuck`, because without a ledger the harness cannot see it hang. More than one hanging block at once is
  `machine_driver_one_x_more_than_one_hang`.
- The one wall-clock bound of the harness is a watchdog of 30 s of real time. It ends the run with
  `machine_driver_one_x_stuck` when the 1.x engine has neither finished nor changed a timer in that time.
- In awaited mode a live block wait does not start a move, a move whose target is a deadline is refused with
  `machine_driver_awaited_timeout_needed`, and every move of the clock, including a jump between two instants of the schedule,
  is refused with `machine_driver_awaited_advance_fires_a_timer` when a live timer of a block is due at or before its target.
  The guards of a leaf window apply to the machine side only.

A host wait block must take its row's timeout from the injected `TimeProvider`, which is the world's clock, and not from the
wall clock.

### The record projection

The engine path compares what 1.x records and the same projection of the machine's events.

- **Which 1.x logs are whose.** A `Failed` log with no saved details is an admission refusal and is dropped. The **root
  logs** are the remaining logs of the root workflow in the order they were opened: one for each attempt of the first
  segment, and resumed segments write into the last of them. The **call logs** are the rest in open order; the n-th is call
  n. 1.x admits one call of the root workflow by itself, and that run's log is a call log. Any other root
  attempt out of sequence, whose attempt number does not run 1, 2, and so on, is refused with an `ArgumentException`.
- **Where a run ended.** A run ended in a resumed segment exactly when its last root log has a suspension row.
- **Outcome.** A run that ended in the first segment is compared by what 1.x returned or threw; a timed-out run and a
  cancelled one read `timed_out` and `cancelled` from the last root log's status. A run that ended in a resumed segment is
  compared by the last root log: `succeeded:` and its sanitized outputs, `failed`, `timed_out` or `cancelled`; the machine's
  outputs go through the same sanitizer with the world's payload cap.
- **Message.** One line: the last root log's final error message, or none, against the last run-ending message of the
  machine.
- **Lines.** The steps and log lines of each log in the order they were saved, over every segment and attempt, and a
  callee's lines likewise, scoped by call. A park step stands for the step written at its wake and its outputs are masked; the
  park step of a wait whose wake faulted is dropped; the first record of a parked call and its `requested suspension` log line
  are dropped; and the two debug lines a child run forces are dropped. None of these is listed as an applied difference.

The projection cannot compare:

- the attempt in which a line was written, and the attempt count;
- the message of any attempt but the last;
- the failure code and node of a run that ended in a resumed segment;
- an output whose types differ but whose sanitized JSON is the same;
- in a run that ended in a resumed segment, an output over the payload cap or under a sensitive name, which are compared only
  after the sanitizer has cut or masked them.

The walk path covers the first three and the last for every program it can run.
