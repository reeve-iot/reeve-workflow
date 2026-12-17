namespace ReeveWorkflow.Machine.Testing;

internal static class MachineQuiescence
{
    private const int ParkedAfterYields = 20_000;
    private const int GiveUpAfterTurns = 60_000;

    public static async Task PumpAsync(Task task, MachineWorld world, string stuckCode, string what)
    {
        while (!task.IsCompleted)
        {
            if (!await StaysIncompleteAsync(task, world.Tracking, ParkedAfterYields).ConfigureAwait(false))
                return;
            var now = world.Clock.GetUtcNow();
            if (world.Tracking.NextDue() is { } due && due > now)
            {
                world.Clock.SetUtcNow(due);
                continue;
            }

            throw new MachineDriverException(
                stuckCode,
                $"{what} is waiting at {world.Clock.GetUtcNow():O} and no timer is due: it waits for something other than the clock, so no instant the fake clock can reach ends the wait.");
        }
    }

    private static async Task<bool> StaysIncompleteAsync(Task task, TrackingTimeProvider time, int yields)
    {
        var version = time.Version;
        var stable = 0;
        for (var turns = 0; turns < GiveUpAfterTurns && stable < yields; turns++)
        {
            await Task.Yield();
            if (task.IsCompleted)
                return false;
            if (time.Version != version || OtherWorkerIsBusy())
            {
                version = time.Version;
                stable = 0;
            }
            else
                stable++;
        }

        return true;
    }

    private static bool OtherWorkerIsBusy()
    {
        ThreadPool.GetMaxThreads(out var max, out _);
        ThreadPool.GetAvailableThreads(out var available, out _);
        return max - available > 1 || ThreadPool.PendingWorkItemCount != 0;
    }
}
