namespace ReeveWorkflow.Core.Hosting;

/// <summary>The name a host passes to its OpenTelemetry builder. Published as a constant because that is
/// the whole integration: <c>.AddMeter(WorkflowTelemetry.MeterName)</c>, no adapter.</summary>
public static class WorkflowTelemetry
{
    /// <summary>The meter every instrument this library records is created on.</summary>
    /// <remarks>A host that renames it through <see cref="WorkflowMetricsOptions.MeterName"/> has to pass its
    /// own string here instead; this constant is what an unconfigured host gets.</remarks>
    public const string MeterName = "ReeveWorkflow";
}
