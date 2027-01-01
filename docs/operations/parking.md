# Durable sleep and parked waits

A run that waits on something outside the process (a trigger, a condition, a time) is data: the wait is in its
[run image](../architecture/machine.md#waits-as-data), and the [run store](../architecture/machine.md#the-run-store)
holds its row as `Parked`. No process has to hold the run meanwhile. The library has no service that wakes parked
runs: the host's [driver](../architecture/machine-drivers.md) wakes them.

## What parks a run

A block parks its run by implementing `IWorkflowLeafWaits` and answering with a wait. A block named in
`Defaults.DurableSleepBlockTypeIds` parks too: the machine computes its wake time and outputs
(`{ Completed: true, DurationMs }`) from its inputs and never runs its body. Name only blocks that wait. A delay block
that is not named runs as any leaf does: in the process, under its node's deadline.

| Parked kind | Waits for | Woken by | Holds a place |
| --- | --- | --- | --- |
| `Sleep` | A time (a durable sleep, or an until wait). | The driver, when the time has come. | Yes. |
| `Trigger` | A delivery by key, with or without a condition, or its timeout. | A delivery the host passes on, or the timeout. | No. |
| `Recheck` | A condition asked again at an interval, or by key, or its timeout. | The driver at each interval, a delivery, or the timeout. | No. |

A recheck that finds its condition false writes nothing to the store. The time of the next check is held by the driver,
so after a restart the condition is checked at once.

Places, and what a wake does when the workflow has none free, are described under
[the run store](../architecture/machine.md#the-run-store). A sub-workflow is not a kind of its own: a callee runs inside
its caller's run.

A wait is bounded by its node's timeout, and a sleep by its duration; see
[waits as data](../architecture/machine.md#waits-as-data). A condition that reads `${now}`, and every wake time, is
judged on the leaf runner's `TimeProvider`, so keep the clocks of the replicas synchronised. While a run waits no
deadline is enforced; at the wake the run's deadline and every open region's deadline start again.

## What the host has to do

- Arm the one wake each parked run asks for, and keep it across a restart. The driver kernel says which wakes must be
  durable and arms a periodic backstop for the others. A run that never parked is covered by the periodic reconcile of
  its workflow, which the host keeps.
- Find the runs a change concerns with `IMachineRunStore.FindWaitersAsync`, by the keys the waits name, and deliver the
  event to each. An event nobody delivers is a missed event: the wait ends at its timeout.
- Keep the block types a parked run waits at registered, with the same shapes. A program that changed while a run was
  parked ends the run by name; see [the driver kernel](../architecture/machine-drivers.md#the-driver-kernel).

The image of a parked run has no size cap. `workflow.run.image.size` records what is written.
