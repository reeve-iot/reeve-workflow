using System.Diagnostics.CodeAnalysis;

namespace ReeveWorkflow.Machine.Testing;

/// <summary>One invocation of a recording block.</summary>
/// <param name="NodeId">The node the block runs as.</param>
/// <param name="Number">Which invocation of the node this is in its run, from 1.</param>
/// <param name="Inputs">The inputs the block was given.</param>
/// <param name="Token">The token the block was given.</param>
/// <param name="ExecutionId">The run.</param>
[Experimental("RWMACHINE001")]
public sealed record RecordingCall(string NodeId, int Number, IReadOnlyDictionary<string, object?> Inputs, CancellationToken Token, Guid ExecutionId = default);

/// <summary>The effects recording blocks have in the world outside any process. A crashed process does not lose it, which is why a harness can count what a resumed run repeated.</summary>
[Experimental("RWMACHINE001")]
public sealed class RecordingLedger
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, SemaphoreSlim> entered = [];
    private readonly List<string> calls = [];
    private readonly Dictionary<(Guid Run, string Node), int> effects = [];
    private int hanging;
    private TaskCompletionSource hangingChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>What a node does when it runs, in place of the default behaviour. It runs after the effect is recorded.</summary>
    public Dictionary<string, Func<RecordingCall, Task<IReadOnlyDictionary<string, object?>>>> Behaviours { get; } = [];

    /// <summary>The inputs of the latest invocation of each node.</summary>
    public Dictionary<string, IReadOnlyDictionary<string, object?>> LastInputs { get; } = [];

    /// <summary>The nodes whose block does not return until its token is cancelled.</summary>
    public HashSet<string> Hangs { get; } = [];

    /// <summary>The nodes of every invocation, in the order they happened.</summary>
    public IReadOnlyList<string> CallLog()
    {
        lock (gate)
            return [.. calls];
    }

    /// <summary>The number of effects per node, summed over the runs that happened.</summary>
    public IReadOnlyDictionary<string, int> EffectCounts()
    {
        lock (gate)
            return effects.GroupBy(entry => entry.Key.Node).ToDictionary(group => group.Key, group => group.Sum(entry => entry.Value), StringComparer.Ordinal);
    }

    /// <summary>How many times <paramref name="node"/> ran, over every run.</summary>
    public int CallsOf(string node)
    {
        lock (gate)
            return calls.Count(call => call == node);
    }

    /// <summary>How many times <paramref name="node"/> ran in <paramref name="run"/>.</summary>
    public int EffectsOf(Guid run, string node)
    {
        lock (gate)
            return effects.GetValueOrDefault((run, node));
    }

    internal SemaphoreSlim Entered(string node)
    {
        lock (entered)
        {
            if (!entered.TryGetValue(node, out var signal))
                entered[node] = signal = new SemaphoreSlim(0);
            return signal;
        }
    }

    /// <summary>Makes the block of <paramref name="node"/> wait for its token to be cancelled, through a registration on the token, which completes on the thread that cancels it.</summary>
    public void Hang(string node)
    {
        Hangs.Add(node);
        Behaviours[node] = async call => await HangUntilCancelledAsync(call.Token).ConfigureAwait(false);
    }

    internal int Hanging
    {
        get
        {
            lock (gate)
                return hanging;
        }
    }

    internal Action? HangingChanging { get; set; }

    internal Task HangingChanged
    {
        get
        {
            lock (gate)
                return hangingChanged.Task;
        }
    }

    internal async Task<IReadOnlyDictionary<string, object?>> HangUntilCancelledAsync(CancellationToken token)
    {
        var cancelled = new TaskCompletionSource();
        SetHanging(1);
        using var registration = token.Register(() =>
        {
            SetHanging(-1);
            cancelled.TrySetResult();
        });
        await cancelled.Task.ConfigureAwait(false);
        throw new TaskCanceledException(null, null, token);
    }

    private void SetHanging(int change)
    {
        HangingChanging?.Invoke();
        TaskCompletionSource previous;
        lock (gate)
        {
            hanging += change;
            previous = hangingChanged;
            hangingChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        previous.TrySetResult();
    }

    /// <summary>Scripts the failures of <paramref name="node"/>: the exception to throw on invocation <c>n</c>, or null to run the default behaviour.</summary>
    public void Throw(string node, Func<int, Exception?> exception) =>
        Behaviours[node] = call => exception(call.Number) is { } thrown
            ? throw thrown
            : Task.FromResult<IReadOnlyDictionary<string, object?>>(RecordingBlock.Default(call));

    /// <summary>Scripts the outputs of <paramref name="node"/>.</summary>
    public void Output(string node, Func<RecordingCall, IReadOnlyDictionary<string, object?>> outputs) =>
        Behaviours[node] = call => Task.FromResult(outputs(call));

    internal RecordingCall Record(string node, Guid run, IReadOnlyDictionary<string, object?> inputs, CancellationToken token)
    {
        int number;
        lock (gate)
        {
            calls.Add(node);
            effects[(run, node)] = effects.GetValueOrDefault((run, node)) + 1;
            number = effects[(run, node)];
            LastInputs[node] = inputs;
        }

        return new RecordingCall(node, number, inputs, token, run);
    }
}
