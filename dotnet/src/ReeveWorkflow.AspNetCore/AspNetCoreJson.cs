using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Mvc;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;

namespace ReeveWorkflow.Http;

[JsonSerializable(typeof(object))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(Guid))]
[JsonSerializable(typeof(DateTimeOffset))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(List<object?>))]
[JsonSerializable(typeof(Dictionary<string, object?>))]
[JsonSerializable(typeof(IReadOnlyDictionary<string, object?>))]
[JsonSerializable(typeof(ProblemDetails))]
[JsonSerializable(typeof(CompilationProblemDetails))]
[JsonSerializable(typeof(IReadOnlyCollection<WorkflowSummaryResponse>))]
[JsonSerializable(typeof(WorkflowResponse))]
[JsonSerializable(typeof(PagedWorkflowExecutionsResponse))]
[JsonSerializable(typeof(WorkflowExecutionDetailResponse))]
[JsonSerializable(typeof(IReadOnlyCollection<WorkflowExecutionStepResponse>))]
[JsonSerializable(typeof(IReadOnlyCollection<WorkflowVersionSummaryResponse>))]
[JsonSerializable(typeof(WorkflowVersionResponse))]
[JsonSerializable(typeof(WorkflowDiffResponse))]
[JsonSerializable(typeof(WorkflowImportValidationResult))]
[JsonSerializable(typeof(WorkflowExportDto))]
[JsonSerializable(typeof(ExecuteWorkflowRequest))]
[JsonSerializable(typeof(WorkflowConcurrencyConflictResponse))]
[JsonSerializable(typeof(IReadOnlyCollection<WorkflowBlockTypeResponse>))]
[JsonSerializable(typeof(ExpressionPreviewRequest))]
[JsonSerializable(typeof(ExpressionPreviewResponse))]
internal sealed partial class AspNetCoreJsonContext : JsonSerializerContext;

internal static partial class HttpJson
{
    private static partial IJsonTypeInfoResolver Library => AspNetCoreJsonContext.Default;
}
