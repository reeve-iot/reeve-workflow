# Testing the machine

`ReeveWorkflow.Machine.Testing` proves a program shape of the [machine core](machine.md). It is experimental
(`RWMACHINE001`), for tests only, and takes no test framework: a failed check throws a `MachineHarnessException` that names
the scenario, the cut and the step and shows the first difference. It persists nothing, owns nothing and wakes nothing
by itself.

## The world

A `MachineWorld` holds a compiled workflow, a fake clock, the run's start and factories for the block registry, the
helper resolver, the service provider and the executor options. The factories are called again for every process, so
nothing a block holds crosses a crash. A world also takes the effects of its recording blocks
(`RecordingLedger`), a sandbox, a recheck interval (five seconds unless set), a `Cancellation` token that stands for the
caller cancelling the run, and its `MachineDelivery`s: events from outside the run at an instant of the world's clock, each
naming a key and the data or variables it carries. `WithCallees` gives a world the workflows its root calls, and the
harness follows a callee node by the chain of call sites. A scenario (`MachineScenario`) is a name and a factory that
builds a new, independent world each time it is called.

A workflow whose expressions read helper paths is compiled with `MachineCompiledWorkflow.CompileAsync` (or
`CompileCallingAsync`), which checks them with `CompilationOptions.HelperResolver`; the synchronous `Compile` refuses such
a graph. The world's helper factory should return the same kind of resolver, because compilation checks the paths with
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

**Pumped** is the default. Every leaf runs on the harness's thread. A queue-owning
synchronization context is current while a run starts; then the harness drains the queue and, while the run has not
completed, moves the clock to the next due timer of any kind. A block must complete synchronously, wait on the world's
`TimeProvider`, or wait on its own token through a registration. Before the clock moves, the harness refuses a run with
`machine_driver_left_the_pump` if it has seen a callback posted or sent from another thread, a world timer created,
changed or disposed from another thread, the world's clock read from another thread, or the run complete on another
thread. A wait with no timer due is refused with `machine_driver_leaf_stuck`. Any other hop
to the thread pool (`Task.Yield`, `Task.Run`, `WaitAsync`, a service that does I/O) gives an undefined result, possibly a
spurious timeout, and pooled or I/O-backed blocks cannot run under it. It is the mode for a program that exercises a node
or run timeout.

**Awaited** is for blocks that do real asynchronous work. The driver starts each leaf on the calling thread with no
synchronization context and awaits it normally. The clock never moves while a
leaf runs; it moves between steps, to the wake time of a wait. Awaited mode never fires a node or run timeout: a
wait that reaches the run's or a region's deadline is refused with `machine_driver_awaited_timeout_needed`. The harness also
refuses:

- a timer of the world's clock with a due time, created by anything that runs in a leaf other than the runner's node-timeout
  timer (`machine_driver_awaited_leaf_waits_on_the_clock`), even if
  the timer was disposed and the leaf completed; the options factory may use the `TimeProvider` it receives only as the
  options' `TimeProvider`, and a factory that does not read it is an `ArgumentException`;
- a timer created while no leaf runs, between leaves or between a cut and a later resume
  (`machine_driver_awaited_timer_outside_a_leaf`);
- a clock move past a live timer that the runner did not create
  (`machine_driver_awaited_advance_fires_a_timer`), checked before every move;
- a leaf that moves the clock (`machine_driver_awaited_clock_moved`);
- a block that `CanSuspend` and does not implement the leaf wait contract (`machine_driver_awaited_block_can_suspend`).

A leaf is accepted only once it has completed and no operation on a world timer is in progress, so the verdict never depends
on thread timing. Under awaited mode a host service's timestamps are frozen unless it follows the world's clock: a service
that leaves use takes a pinned `FakeTimeProvider`, which is not the world's, for its own guards and timeouts. A service that
needs timestamps that follow the world's clock and guards of its own takes two providers, for example `MachineWorld.Time` as
the plain `TimeProvider` service and the pinned one as a keyed service. Not detected: a leaf that waits for its node timeout
on its own token (it hangs until the test's hang guard), and a block that reads a clock other than `MachineWorld.Time`.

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

## Recorded histories

`MachineHarness.RecordAsync` runs a scenario once on the machine, without a break, and returns what it showed as a
`MachineRunRecord`, so a test can keep the record and compare a later run with it:

- `Scenario`, the scenario's name;
- `Attempts`, the run attempts that emitted events;
- `Outcome`, how the run ended, with its result outputs or its failure code, node and message;
- `Messages`, one line per attempt: `attempt N: ` and the message its ending carries, or `<none>`;
- `Steps`, the finished steps: node, block type, status, error message, error JSON, inputs and outputs, separated by `|`;
- `Log`, the log entries: node, level and message.

In `Steps` and `Log` the lines of the root workflow come first, attempt by attempt, each starting `attempt N: `; the lines
of each call follow, each starting `attempt N, call K: `, where K is the zero-based position of the call among the calls of
the run in the order they were entered. Outputs over the world's payload cap or under a sensitive name appear as the
sanitizer leaves them. The record depends only on the world the scenario builds, and every instant in it comes from the
world's clock. It holds no event instants, neither when a step started or ended nor when a run finished: an instant appears
only as part of a value, such as the `timestampUtc` of an `_error`. A callee that a later attempt restarts at a wake inside
it keeps the number of its call. Compare two records by their content or as JSON, not with `==`. The harness compares
nothing itself; keeping the record and deciding that a difference from it is intended is the test's job.
