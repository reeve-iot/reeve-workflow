using System;
using System.Collections.Generic;
using System.Threading;

namespace ReeveWorkflow.Core.Hosting;

/// <summary>Signals this process's waker after a run has completed parking its suspension.</summary>
public sealed class WorkflowSuspensionParkSignal
{
    private readonly Lock gate = new();
    private readonly List<Action> subscribers = [];

    /// <summary>Subscribes a process-local waker to successful parks and returns its subscription.</summary>
    public IDisposable Subscribe(Action onParked)
    {
        ArgumentNullException.ThrowIfNull(onParked);
        lock (gate)
        {
            subscribers.Add(onParked);
        }

        return new Subscription(this, onParked);
    }

    /// <summary>Wakes subscribers after a suspension has been parked successfully.</summary>
    public void Publish()
    {
        Action[] handlers;
        lock (gate)
        {
            if (subscribers.Count == 0) return;
            handlers = [.. subscribers];
        }

        foreach (var handler in handlers)
        {
            try { handler(); }
            catch (Exception) { }
        }
    }

    private sealed class Subscription(WorkflowSuspensionParkSignal owner, Action callback) : IDisposable
    {
        private Action? callback = callback;

        public void Dispose()
        {
            var current = Interlocked.Exchange(ref callback, null);
            if (current is null) return;
            lock (owner.gate)
            {
                owner.subscribers.Remove(current);
            }
        }
    }
}
