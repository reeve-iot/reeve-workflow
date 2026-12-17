namespace ReeveWorkflow.Machine.Testing;

internal sealed class MachinePump : SynchronizationContext
{
    private readonly Lock gate = new();
    private readonly Queue<(SendOrPostCallback Callback, object? State)> queue = new();
    private readonly Thread owner = Thread.CurrentThread;
    private string? escape;

    public int OwnerId { get; } = Environment.CurrentManagedThreadId;

    public bool OnOwnerThread => Thread.CurrentThread == owner;

    public void Escaped(string how)
    {
        lock (gate)
            escape ??= how;
    }

    public override void Post(SendOrPostCallback d, object? state)
    {
        lock (gate)
        {
            queue.Enqueue((d, state));
            if (!OnOwnerThread)
                escape ??= "a continuation was posted back from another thread";
        }
    }

    public override void Send(SendOrPostCallback d, object? state)
    {
        if (OnOwnerThread)
        {
            d(state);
            return;
        }

        Escaped("a callback was sent from another thread");
        throw new MachineDriverException(MachineDriverRules.LeftThePump, "A callback was sent to the harness's thread from another thread.");
    }

    public static Task<T> Run<T>(MachineWorld world, Func<Task<T>> start, string stuckCode, string what)
    {
        var pump = new MachinePump();
        var previous = Current;
        SetSynchronizationContext(pump);
        world.Tracking.Pump = pump;
        try
        {
            var task = start();
            SetSynchronizationContext(null);
            var completion = new Completion(pump.OwnerId);
            if (task.IsCompleted)
                completion.Seen.Set();
            else
                task.ContinueWith(static (_, state) => ((Completion)state!).Record(), completion, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            while (true)
            {
                pump.Drain();
                if (pump.TakeEscape() is { } how)
                    throw Left(what, how);
                if (task.IsCompleted)
                {
                    completion.Seen.Wait(CancellationToken.None);
                    if (completion.On != pump.OwnerId)
                        throw Left(what, "the run completed on another thread");
                    return task;
                }

                if (world.Tracking.NextDue() is { } due && due > world.Clock.GetUtcNow())
                {
                    world.Clock.SetUtcNow(due);
                    continue;
                }

                throw new MachineDriverException(
                    stuckCode,
                    $"{what} is waiting at {world.Clock.GetUtcNow():O} and no timer is due: it waits for something other than the clock, so no instant the fake clock can reach ends the wait.");
            }
        }
        finally
        {
            world.Tracking.Pump = null;
            SetSynchronizationContext(previous);
        }
    }

    private static MachineDriverException Left(string what, string how) => new(
        MachineDriverRules.LeftThePump,
        $"{what} left the harness's thread: {how}. A block run by the harness must complete synchronously, wait on the world's TimeProvider, or wait on its own token through a registration.");

    private string? TakeEscape()
    {
        lock (gate)
            return escape;
    }

    private void Drain()
    {
        while (true)
        {
            (SendOrPostCallback Callback, object? State) next;
            lock (gate)
            {
                if (!queue.TryDequeue(out next))
                    return;
            }

            next.Callback(next.State);
        }
    }

    private sealed class Completion(int fallback)
    {
        public ManualResetEventSlim Seen { get; } = new();

        public int On { get; private set; } = fallback;

        public void Record()
        {
            On = Environment.CurrentManagedThreadId;
            Seen.Set();
        }
    }
}
