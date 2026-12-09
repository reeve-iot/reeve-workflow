using System.Text.Json.Serialization;

namespace ReeveWorkflow.EntityFrameworkCore;

[JsonSerializable(typeof(IReadOnlyDictionary<string, string>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class PersistenceJsonContext : JsonSerializerContext;

internal static class WorkflowPersistenceRequirements
{
    internal const string Reason =
        "The workflow persistence runs on EF Core, which needs a compiled model and precompiled queries under NativeAOT. "
        + "Those are bound to one database provider, and the workflow packages are provider-agnostic, so their queries are "
        + "not precompiled: run the workflow persistence in a process that can generate code at run time.";

    internal const string NoMigrationsWithoutDynamicCode =
        "This process cannot generate code at run time (NativeAOT), and EF Core cannot read or apply migrations there. "
        + "Apply the workflow migrations from a process that can, with a migration bundle or the SQL script, and start "
        + "this one with WorkflowDatabaseMode.None.";
}
