using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Mvc;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Editor;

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
[JsonSerializable(typeof(ProblemDetails))]
[JsonSerializable(typeof(CompilationProblemDetails))]
[JsonSerializable(typeof(WorkflowResponse))]
[JsonSerializable(typeof(CreateWorkflowRequest))]
[JsonSerializable(typeof(UpdateWorkflowRequest))]
[JsonSerializable(typeof(DraftAnalysisRequest))]
[JsonSerializable(typeof(DraftAnalysisResponse))]
[JsonSerializable(typeof(WorkflowCompilationResponse))]
[JsonSerializable(typeof(CompilationReportResponse))]
[JsonSerializable(typeof(WorkflowSaveUnpublishedProblemDetails))]
[JsonSerializable(typeof(PortTypeVocabularyResponse))]
internal sealed partial class EditorJsonContext : JsonSerializerContext;

internal static partial class HttpJson
{
    private static partial IJsonTypeInfoResolver Library => EditorJsonContext.Default;
}
