using System.Diagnostics.CodeAnalysis;

namespace ReeveWorkflow.Machine.Testing;

/// <summary>A program shape to prove: a name and a factory that builds a new, independent world each time it is called, so every cut and every comparison starts from the same state.</summary>
/// <param name="Name">What the report calls the scenario.</param>
/// <param name="Create">Builds a world with a new clock and new ledger.</param>
[Experimental("RWMACHINE001")]
public sealed record MachineScenario(string Name, Func<MachineWorld> Create);

/// <summary>What a named exclusion of the differential check leaves out.</summary>
[Experimental("RWMACHINE001")]
public enum MachineDifferenceFacet
{
    /// <summary>How the run ended, its result outputs, and how many attempts it took.</summary>
    Outcome,

    /// <summary>The steps of every attempt.</summary>
    Steps,

    /// <summary>The log entries of every attempt.</summary>
    Log,
}

/// <summary>A difference from the 1.x executor that is intended, passed by the caller to the differential check by name. A facet without a node is left out entirely;
/// with a node, the lines of that node are left out of both sides. An intended difference that the machine and 1.x do not show is refused as stale.</summary>
/// <param name="Name">The name the DESIGN records the change under.</param>
/// <param name="Facet">What differs.</param>
/// <param name="Reason">Why the machine differs on purpose.</param>
/// <param name="Nodes">The node ids whose lines differ, or none for the whole facet.</param>
[Experimental("RWMACHINE001")]
public sealed record MachineIntendedDifference(string Name, MachineDifferenceFacet Facet, string Reason, params string[] Nodes);

/// <summary>What the harness found wrong.</summary>
[Experimental("RWMACHINE001")]
public enum MachineHarnessFailure
{
    /// <summary>A resumed run did not end as the continuous run did.</summary>
    CutMismatch,

    /// <summary>The machine's history or outcome differs from the 1.x executor's.</summary>
    DifferentialMismatch,

    /// <summary>An intended difference shows no difference.</summary>
    StaleIntendedDifference,
}

/// <summary>The first mismatch a harness check found, with the scenario, the cut and the step, and a diff in the message. The harness takes no test framework, so a failed check is this exception.</summary>
[Experimental("RWMACHINE001")]
public sealed class MachineHarnessException(MachineHarnessFailure kind, string scenario, int? cut, string message, Exception? inner = null) : Exception(message, inner)
{
    public MachineHarnessFailure Kind { get; } = kind;

    public string Scenario { get; } = scenario;

    /// <summary>The persist point the run was cut at, when the failure belongs to one.</summary>
    public int? Cut { get; } = cut;
}

/// <summary>What a passing cut-anywhere check covered.</summary>
/// <param name="Scenario">The scenario.</param>
/// <param name="Cuts">The persist points a run was cut at and resumed from.</param>
/// <param name="CrashCuts">How many of them were a crash in the middle of a leaf.</param>
/// <param name="Events">The events of the continuous run.</param>
[Experimental("RWMACHINE001")]
public sealed record MachineCutReport(string Scenario, int Cuts, int CrashCuts, int Events);

/// <summary>What a passing differential check covered.</summary>
/// <param name="Scenario">The scenario.</param>
/// <param name="Attempts">The run attempts compared.</param>
/// <param name="Steps">The steps compared.</param>
/// <param name="AppliedDifferences">The intended differences that took effect.</param>
[Experimental("RWMACHINE001")]
public sealed record MachineDifferentialReport(string Scenario, int Attempts, int Steps, IReadOnlyList<string> AppliedDifferences);
