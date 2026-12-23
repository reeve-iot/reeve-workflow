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

    /// <summary>The steps of every attempt, and of every call.</summary>
    Steps,

    /// <summary>The log entries of every attempt.</summary>
    Log,

    /// <summary>The message each attempt's run ending carries, or none, on each side.</summary>
    Message,
}

/// <summary>A difference from the 1.x executor that is intended, passed by the caller to the differential check by name, together with what each side must show.
/// For <see cref="MachineDifferenceFacet.Outcome"/> that is the outcome line, and for <see cref="MachineDifferenceFacet.Message"/> the message lines of the attempts; for steps and log it is the lines of one node over all attempts. The check requires
/// the machine to show exactly <see cref="MachineShows"/> and 1.x exactly <see cref="OneXShows"/>, refuses the entry as stale when the two sides show the same
/// there, and compares everything else. One entry names one facet of one node; a change that touches several is several entries under one name.</summary>
/// <param name="Name">The name the DESIGN records the change under.</param>
/// <param name="Facet">What differs.</param>
/// <param name="Reason">Why the machine differs on purpose.</param>
/// <param name="MachineShows">The lines the machine produces there.</param>
/// <param name="OneXShows">The lines 1.x produces there.</param>
/// <param name="Node">The node whose lines differ; null for the outcome and the message.</param>
/// <param name="Call">The zero-based position of the call, among the calls of the whole run in the order they were entered, whose lines differ; null for the root workflow's lines. On 1.x this is the order in which the child runs were opened. An outcome or message entry takes none.</param>
[Experimental("RWMACHINE001")]
public sealed record MachineIntendedDifference(
    string Name, MachineDifferenceFacet Facet, string Reason, IReadOnlyList<string> MachineShows, IReadOnlyList<string> OneXShows, string? Node = null, int? Call = null);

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

    /// <summary>A side does not show what an intended difference says it shows.</summary>
    IntendedDifferenceNotShown,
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
/// <param name="Resumes">The resumes made: one at the cut instant for every cut, one strictly inside the wait that follows a cut, and one at a later instant for a crash in the middle of a leaf.</param>
/// <param name="SkippedLaterResumes">The crash cuts that were not resumed later, because the continuous run ended at its deadline or the deadline leaves no later instant to resume at, or because the world has deliveries, which sit on the world's absolute timeline and do not move with a later resume; what a run resumed past its deadline does is pinned by its own test.</param>
[Experimental("RWMACHINE001")]
public sealed record MachineCutReport(string Scenario, int Cuts, int CrashCuts, int Events, int Resumes, int SkippedLaterResumes);

/// <summary>What the machine showed in one run of a scenario, as text a test can keep and compare (<see cref="MachineHarness.RecordAsync"/>).</summary>
/// <param name="Scenario">The scenario.</param>
/// <param name="Attempts">The run attempts that emitted events.</param>
/// <param name="Outcome">How the run ended, with its result outputs or its failure code, node and message.</param>
/// <param name="Messages">One line per attempt, <c>attempt N: </c> and the message its ending carries, or <c>&lt;none&gt;</c>.</param>
/// <param name="Steps">The finished steps: node, block type, status, error message, error JSON, inputs and outputs, separated by <c>|</c>. The lines of the root workflow come first, attempt by attempt, each starting <c>attempt N: </c>;
/// then those of each call, each starting <c>attempt N, call K: </c>, where K is the zero-based position of the call among the calls of the whole run in the order they were entered.</param>
/// <param name="Log">The log entries (node, level, message), labelled and ordered as the steps are.</param>
[Experimental("RWMACHINE001")]
public sealed record MachineRunRecord(
    string Scenario, int Attempts, string Outcome, IReadOnlyList<string> Messages, IReadOnlyList<string> Steps, IReadOnlyList<string> Log);

/// <summary>What a passing differential check covered.</summary>
/// <param name="Scenario">The scenario.</param>
/// <param name="Attempts">The run attempts compared.</param>
/// <param name="Steps">The steps compared.</param>
/// <param name="AppliedDifferences">The intended differences that took effect.</param>
/// <param name="OneXCalls">The child runs the 1.x engine opened. It is 0 when the run was compared on the 1.x walk, which cannot open a child run.</param>
/// <param name="OneXParks">The suspension rows the 1.x waker resolved. It is 0 when the run was compared on the 1.x walk, which cannot park.</param>
[Experimental("RWMACHINE001")]
public sealed record MachineDifferentialReport(
    string Scenario, int Attempts, int Steps, IReadOnlyList<string> AppliedDifferences, int OneXCalls, int OneXParks);
