using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Http;

internal static partial class HttpJson
{
    private static readonly ConditionalWeakTable<JsonSerializerOptions, JsonSerializerOptions> Derived = new();

    private static readonly JsonSerializerOptions Unconfigured = new(JsonSerializerDefaults.Web);

    private static partial IJsonTypeInfoResolver Library { get; }

    internal static HttpJsonResult<T> Ok<T>(T value) => new(value, StatusCodes.Status200OK, null);

    internal static HttpJsonResult<T> Json<T>(T value, int statusCode) => new(value, statusCode, null);

    internal static HttpJsonResult<T> Created<T>(string location, T value) => new(value, StatusCodes.Status201Created, location);

    internal static HttpProblemResult Problem(string detail, int statusCode) =>
        new(TypedResults.Problem(detail, statusCode: statusCode));

    internal static JsonTypeInfo<T> Info<T>(HttpContext context) => (JsonTypeInfo<T>)Options(context).GetTypeInfo(typeof(T));

    private static JsonSerializerOptions Options(HttpContext context) =>
        Derived.GetValue(
            context.RequestServices.GetService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>()?.Value.SerializerOptions ?? Unconfigured,
            Derive);

    private static JsonSerializerOptions Derive(JsonSerializerOptions host)
    {
        var derived = new JsonSerializerOptions(host) { AllowDuplicateProperties = false, TypeInfoResolver = null };
        derived.Converters.Add(new PortValueJsonConverter());
        if (host.TypeInfoResolver is { } own)
            derived.TypeInfoResolverChain.Add(own);
        derived.TypeInfoResolverChain.Add(Library);
        derived.MakeReadOnly();
        return derived;
    }
}

internal sealed class HttpProblemResult(ProblemHttpResult problem)
    : IResult, IStatusCodeHttpResult, IValueHttpResult, IValueHttpResult<ProblemDetails>, IContentTypeHttpResult
{
    public ProblemDetails Value => problem.ProblemDetails;

    object? IValueHttpResult.Value => problem.ProblemDetails;

    public int? StatusCode => problem.StatusCode;

    public string? ContentType => problem.ContentType;

    public Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        return httpContext.RequestServices.GetService<IProblemDetailsService>() is not null
            ? problem.ExecuteAsync(httpContext)
            : TypedResults.Json(problem.ProblemDetails, HttpJson.Info<ProblemDetails>(httpContext), problem.ContentType, problem.StatusCode)
                .ExecuteAsync(httpContext);
    }
}

internal sealed class HttpJsonResult<T>(T value, int statusCode, string? location)
    : IResult, IStatusCodeHttpResult, IValueHttpResult, IValueHttpResult<T>, IContentTypeHttpResult
{
    public T Value => value;

    object? IValueHttpResult.Value => value;

    public int StatusCode => statusCode;

    int? IStatusCodeHttpResult.StatusCode => statusCode;

    public string? ContentType => null;

    public Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        if (location is not null)
            httpContext.Response.Headers.Location = location;
        return TypedResults.Json(value, HttpJson.Info<T>(httpContext), statusCode: statusCode).ExecuteAsync(httpContext);
    }
}
