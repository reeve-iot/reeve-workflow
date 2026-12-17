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
    private readonly object gate = new();
    private readonly Dictionary<string, SemaphoreSlim> entered = [];
    private readonly List<string> calls = [];
    private readonly Dictionary<(Guid Run, string Node), int> effects = [];
    private int hangsEntered;
    private TaskCompletionSource hangEntry = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>What a node does when it runs, in place of the default behaviour. It runs after the effect is recorded.</summary>
    public Dictionary<string, Func<RecordingCall, Task<IReadOnlyDictionary<string, object?>>>> Behaviours { get; } = [];

    /// <summary>The inputs of the latest invocation of each node.</summary>
    public Dictionary<string, IReadOnlyDictionary<string, object?>> LastInputs { get; } = [];

    /// <summary>The nodes whose block does not return until its token is cancelled.</summary>
    public HashSet<string> Hangs { get; } = [];

    /// <summary>The nodes of every invocation, in the order they happened.</summary>
    public IReadOnlyList<string> Calls
    {
        get
        {
            lock (gate)
                return [.. calls];
        }
    }

    /// <summary>The number of effects per node, summed over the runs that happened.</summary>
    public IReadOnlyDictionary<string, int> Effects
    {
        get
        {
            lock (gate)
                return effects.GroupBy(entry => entry.Key.Node).ToDictionary(group => group.Key, group => group.Sum(entry => entry.Value), StringComparer.Ordinal);
        }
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

    /// <summary>Released each time the block of <paramref name="node"/> begins to run.</summary>
    public SemaphoreSlim Entered(string node)
    {
        lock (entered)
        {
            if (!entered.TryGetValue(node, out var signal))
                entered[node] = signal = new SemaphoreSlim(0);
            return signal;
        }
    }

    /// <summary>Makes the block of <paramref name="node"/> wait for its token to be cancelled.</summary>
    public void Hang(string node)
    {
        Hangs.Add(node);
        Behaviours[node] = async call =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, call.Token);
            return new Dictionary<string, object?>();
        };
    }

    /// <summary>Scripts the failures of <paramref name="node"/>: the exception to throw on invocation <c>n</c>, or null to run the default behaviour.</summary>
    public void Throw(string node, Func<int, Exception?> exception) =>
        Behaviours[node] = call => exception(call.Number) is { } thrown
            ? throw thrown
            : Task.FromResult<IReadOnlyDictionary<string, object?>>(RecordingBlock.Default(call));

    /// <summary>Scripts the outputs of <paramref name="node"/>.</summary>
    public void Output(string node, Func<RecordingCall, IReadOnlyDictionary<string, object?>> outputs) =>
        Behaviours[node] = call => Task.FromResult(outputs(call));

    /// <summary>The default for <see cref="MachineWorld.Stall"/>: waits until a hanging node has begun to run and answers true; answers false for any other node.</summary>
    public async Task<bool> Stalls(InvokeLeaf invoke)
    {
        ArgumentNullException.ThrowIfNull(invoke);
        if (!Hangs.Contains(invoke.Node.NodeId))
            return false;
        await Entered(invoke.Node.NodeId).WaitAsync().ConfigureAwait(false);
        return true;
    }

    internal int HangsEntered
    {
        get
        {
            lock (gate)
                return hangsEntered;
        }
    }

    internal Task NextHangEntry
    {
        get
        {
            lock (gate)
                return hangEntry.Task;
        }
    }

    internal RecordingCall Record(string node, Guid run, IReadOnlyDictionary<string, object?> inputs, CancellationToken token)
    {
        int number;
        TaskCompletionSource? entry = null;
        lock (gate)
        {
            if (Hangs.Contains(node))
            {
                hangsEntered++;
                entry = hangEntry;
                hangEntry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            calls.Add(node);
            effects[(run, node)] = effects.GetValueOrDefault((run, node)) + 1;
            number = effects[(run, node)];
            LastInputs[node] = inputs;
        }

        entry?.TrySetResult();
        return new RecordingCall(node, number, inputs, token, run);
    }
}
