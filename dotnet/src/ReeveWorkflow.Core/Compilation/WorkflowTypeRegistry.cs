using System.Collections.Immutable;
using ReeveWorkflow.Abstractions;

namespace ReeveWorkflow.Core.Compilation;

/// <summary>Where the port type vocabulary lives: the library's built-in atoms, the records a host registered at
/// startup and the records plugins register and withdraw while the process runs. Every change is atomic and
/// moves <see cref="Generation"/>; the compile service keys what it remembers on it.</summary>
/// <remarks><para>A record references only types the library, the host or its own owner registered: a widening row's
/// target, and an allowed argument of a constructor. A reference to any other type refuses the record, so a reference
/// never outlives the type it names: the host's types never leave, and <see cref="Unregister"/> removes all of an
/// owner's records at once.</para></remarks>
public interface IWorkflowTypeRegistry
{
    /// <summary>Registers <paramref name="records"/> under <paramref name="owner"/>. One refused record refuses the
    /// call: nothing applies, the generation stays, and <see cref="WorkflowTypeRegistrationResult.Refusals"/> names each
    /// record with <c>port-type-name-clash</c>, <c>port-type-registration-invalid</c> or <c>capability-claim-invalid</c>. A plugin loader declines the load.</summary>
    /// <param name="owner"><c>plugin:&lt;id&gt;</c>; a host registers at startup through <c>Seams.PortTypes</c>.</param>
    /// <param name="records">Atom and constructor records. A row or an allowed argument may name a type registered in the
    /// same call or before it, owned by the library, the host or <paramref name="owner"/>; it is judged against the state
    /// this call would make.</param>
    /// <exception cref="ArgumentException"><paramref name="owner"/> is not <c>plugin:</c> followed by an id.</exception>
    WorkflowTypeRegistrationResult Register(string owner, IReadOnlyCollection<WorkflowTypeRegistrationRecord> records);

    /// <summary>Removes every record <paramref name="owner"/> registered. A stored term naming a removed type is
    /// <c>port-type-unregistered</c> at its next compile.</summary>
    /// <returns>False, with the generation unchanged, when the owner registered nothing.</returns>
    bool Unregister(string owner);

    /// <summary>Moves by one with each accepted registration and each unregistration; 0 until the first.</summary>
    long Generation { get; }

    /// <summary>The vocabulary at the current <see cref="Generation"/>. Hold the instance for one compile.</summary>
    WorkflowTypeVocabulary Current { get; }
}

/// <summary>The library's <see cref="IWorkflowTypeRegistry"/>.</summary>
public sealed class WorkflowTypeRegistry : IWorkflowTypeRegistry
{
    private const string PluginPrefix = "plugin:";

    private readonly Lock gate = new();
    private ImmutableList<(string Owner, WorkflowTypeRegistrationRecord Record)> entries;
    private WorkflowTypeVocabulary current;

    /// <summary>A registry holding the library's built-in atoms and <c>Collection</c>, and the records a host
    /// registers at startup, as generation 0.</summary>
    /// <param name="hostRecords">The host's atoms and constructors; none for a host that adds no type.</param>
    /// <exception cref="WorkflowTypeRegistrationException">A record is refused: a host defect, so startup stops.</exception>
    public WorkflowTypeRegistry(IEnumerable<WorkflowTypeRegistrationRecord>? hostRecords = null)
    {
        var hosted = ImmutableList.CreateBuilder<(string Owner, WorkflowTypeRegistrationRecord Record)>();
        foreach (var record in hostRecords ?? [])
        {
            ArgumentNullException.ThrowIfNull(record, nameof(hostRecords));
            hosted.Add((VocabularyBuild.HostOwner, record));
        }

        entries = hosted.ToImmutable();
        var refusals = new List<WorkflowRegistrationRefusal>();
        current = Build(entries, generation: 0, refusals) ?? throw new WorkflowTypeRegistrationException(refusals);
    }

    /// <inheritdoc />
    public long Generation => Current.Generation;

    /// <inheritdoc />
    public WorkflowTypeVocabulary Current => Volatile.Read(ref current);

    /// <inheritdoc />
    public WorkflowTypeRegistrationResult Register(string owner, IReadOnlyCollection<WorkflowTypeRegistrationRecord> records)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(records);
        if (!owner.StartsWith(PluginPrefix, StringComparison.Ordinal) || owner.Length == PluginPrefix.Length)
            throw new ArgumentException($"A run-time registration is owned by '{PluginPrefix}<id>', not '{owner}'.", nameof(owner));
        foreach (var record in records)
            ArgumentNullException.ThrowIfNull(record, nameof(records));

        lock (gate)
        {
            var proposed = entries.AddRange(records.Select(r => (owner, r)));
            var refusals = new List<WorkflowRegistrationRefusal>();
            var built = Build(proposed, current.Generation + 1, refusals);
            if (built is null)
                return new WorkflowTypeRegistrationResult(refusals, current.Generation);
            entries = proposed;
            Volatile.Write(ref current, built);
            return new WorkflowTypeRegistrationResult([], built.Generation);
        }
    }

    /// <inheritdoc />
    public bool Unregister(string owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (!owner.StartsWith(PluginPrefix, StringComparison.Ordinal) || owner.Length == PluginPrefix.Length)
            throw new ArgumentException($"A run-time registration is owned by '{PluginPrefix}<id>', not '{owner}'.", nameof(owner));

        lock (gate)
        {
            var remaining = entries.RemoveAll(e => e.Owner == owner);
            if (remaining.Count == entries.Count)
                return false;
            var built = Build(remaining, current.Generation + 1, [])
                ?? throw new InvalidOperationException("Removing records cannot make the rest invalid.");
            entries = remaining;
            Volatile.Write(ref current, built);
            return true;
        }
    }

    private static WorkflowTypeVocabulary? Build(
        IReadOnlyList<(string Owner, WorkflowTypeRegistrationRecord Record)> entries, long generation,
        List<WorkflowRegistrationRefusal> refusals) =>
        new VocabularyBuild(entries, generation, refusals).Run();
}
