using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.Json.Serialization.Metadata;

namespace ReeveWorkflow.Abstractions;

internal static class WorkflowCapabilityClaims
{
    internal const DynamicallyAccessedMemberTypes ClaimedMembers =
        DynamicallyAccessedMemberTypes.Interfaces | DynamicallyAccessedMemberTypes.PublicMethods | DynamicallyAccessedMemberTypes.NonPublicMethods;

    public static IEnumerable<WorkflowRegistrationRefusal> Verify(
        string subject, string? name, [DynamicallyAccessedMembers(ClaimedMembers)] Type? clrType, IReadOnlySet<WorkflowCapability>? claims, JsonTypeInfo? jsonTypeInfo)
    {
        var refusals = new List<WorkflowRegistrationRefusal>();
        foreach (var claim in (claims ?? new HashSet<WorkflowCapability>()).OrderBy(c => c))
        {
            if (Fault(claim, clrType, jsonTypeInfo) is { } fault)
                refusals.Add(new WorkflowRegistrationRefusal(
                    fault.Code, name ?? "", $"{subject} '{name}' cannot be registered: {fault.Why}."));
        }

        return refusals;
    }

    private static (string Code, string Why)? Fault(
        WorkflowCapability claim, [DynamicallyAccessedMembers(ClaimedMembers)] Type? clrType, JsonTypeInfo? jsonTypeInfo)
    {
        if (!Enum.IsDefined(claim))
            return (WorkflowRegistrationCodes.CapabilityClaimInvalid, $"it claims '{claim}', which is not a capability");

        var capability = PortCapabilities.NameOf(claim);
        if (!PortCapabilities.HostMayClaim(claim))
        {
            return (WorkflowRegistrationCodes.CapabilityClaimInvalid, claim == WorkflowCapability.Iterable
                ? $"{capability} is the library's: only Collection implements it"
                : $"{capability} is the library's: only Int and Number implement it");
        }

        return clrType is null ? null : ClrTypeFault(claim, capability, clrType, jsonTypeInfo);
    }

    private static (string Code, string Why)? ClrTypeFault(
        WorkflowCapability claim, string capability, [DynamicallyAccessedMembers(ClaimedMembers)] Type clrType, JsonTypeInfo? jsonTypeInfo)
    {
        switch (claim)
        {
            case WorkflowCapability.Comparable when !Implements(clrType, typeof(IComparable<>)):
                return (WorkflowRegistrationCodes.CapabilityClaimInvalid,
                    $"{capability} claimed, but {clrType.Name} does not implement IComparable<{clrType.Name}>");
            case WorkflowCapability.Equatable when !Implements(clrType, typeof(IEquatable<>)) && !IsRecord(clrType):
                return (WorkflowRegistrationCodes.CapabilityClaimInvalid,
                    $"{capability} claimed, but {clrType.Name} is not a record and does not implement IEquatable<{clrType.Name}>");
            case WorkflowCapability.JsonSerializable when jsonTypeInfo is null:
                return (WorkflowRegistrationCodes.PortTypeRegistrationInvalid,
                    $"{nameof(WorkflowCapability.JsonSerializable)} claimed, but the record has no JsonTypeInfo");
            default:
                return null;
        }
    }

    private static bool Implements([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.Interfaces)] Type type, Type definition) =>
        type.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == definition && i.GetGenericArguments()[0] == type);

    private static bool IsRecord([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods | DynamicallyAccessedMemberTypes.NonPublicMethods)] Type type) =>
        type.GetMethod("<Clone>$", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) is not null
        || (type.IsValueType && type.GetMethod("PrintMembers", BindingFlags.NonPublic | BindingFlags.Instance) is not null);
}
