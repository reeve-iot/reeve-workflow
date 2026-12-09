using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting.Defaults;

namespace ReeveWorkflow.AspNetCore.Tests;

public sealed class HostJsonWithoutReflectionTests
{
    public static TheoryData<string, string, string?> Requests() => new()
    {
        { "GET", "/api/blocks", null },
        { "POST", "/api/expressions/preview", """{"expression":"2 * 2.5","contextScope":"global"}""" },
        { "POST", "/api/expressions/preview", """{"expression":"1 + true","contextScope":"global"}""" },
        { "POST", "/api/expressions/preview", """{"contextScope":"global"}""" },
        { "POST", "/api/expressions/preview", """{"expression":"1","expression":"2"}""" },
        { "POST", "/api/expressions/preview", $$"""{"expression":"{{new string('1', ExpressionLimits.MaxExpressionLength + 1)}}","contextScope":"global"}""" },
        { "POST", "/api/expressions/preview", $$"""{"expression":"1","contextScope":"{{new string('s', ExpressionLimits.MaxContextScopeLength + 1)}}"}""" },
    };

    [Theory]
    [MemberData(nameof(Requests))]
    public async Task An_endpoint_answers_a_host_whose_json_knows_none_of_its_types_as_it_answers_a_reflecting_host(
        string method, string path, string? body)
    {
        var reflecting = await SendAsync(method, path, body, configure: null);

        var generatedOnly = await SendAsync(method, path, body,
            options => options.SerializerOptions.TypeInfoResolver = JsonTypeInfoResolver.Combine());

        generatedOnly.Should().Be(reflecting);
        reflecting.Body.Should().NotBeEmpty();
    }

    [Fact]
    public async Task A_host_without_a_preview_service_is_answered_with_the_same_problem_whatever_its_json_knows()
    {
        const string body = """{"expression":"1","contextScope":"global"}""";

        var reflecting = await SendAsync("POST", "/api/expressions/preview", body, configure: null, previews: false);
        var generatedOnly = await SendAsync("POST", "/api/expressions/preview", body,
            options => options.SerializerOptions.TypeInfoResolver = JsonTypeInfoResolver.Combine(), previews: false);

        generatedOnly.Should().Be(reflecting);
        reflecting.Status.Should().Be(StatusCodes.Status500InternalServerError);
        JsonDocument.Parse(reflecting.Body).RootElement.GetProperty("detail").GetString().Should().StartWith("No ExpressionPreviewService is registered");
    }

    [Fact]
    public async Task A_host_naming_policy_still_names_what_the_endpoint_writes()
    {
        var answer = await SendAsync("GET", "/api/blocks", null, options =>
        {
            options.SerializerOptions.TypeInfoResolver = JsonTypeInfoResolver.Combine();
            options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
        });

        using var written = JsonDocument.Parse(answer.Body);
        written.RootElement[0].GetProperty("block_type_id").GetString().Should().Be("probe");
    }

    private static async Task<(int Status, string? ContentType, string Body)> SendAsync(
        string method, string path, string? body, Action<Microsoft.AspNetCore.Http.Json.JsonOptions>? configure, bool previews = true)
    {
        var builder = WebApplication.CreateBuilder();
        if (configure is not null)
            builder.Services.ConfigureHttpJsonOptions(configure);
        builder.Services.AddSingleton<IWorkflowBlocks>(new RegisteredWorkflowBlocks([new Probe()]));
        if (previews)
            builder.Services.AddSingleton(new ExpressionPreviewService());
        await using var app = builder.Build();
        app.MapWorkflowBlockApi("/api/blocks").AllowAnonymous();
        app.MapWorkflowExpressionApi("/api/expressions").AllowAnonymous();
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText == path);

        var context = new DefaultHttpContext { RequestServices = app.Services };
        context.Request.Method = method;
        if (body is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            context.Features.Set<IHttpRequestBodyDetectionFeature>(new HasBody());
            context.Request.ContentType = "application/json";
            context.Request.Body = new MemoryStream(bytes);
            context.Request.ContentLength = bytes.Length;
        }

        var response = new MemoryStream();
        context.Response.Body = response;
        await endpoint.RequestDelegate!(context);
        return (context.Response.StatusCode, context.Response.ContentType, WithoutTiming(Encoding.UTF8.GetString(response.ToArray())));
    }

    private static string WithoutTiming(string body)
    {
        if (JsonNode.Parse(body) is not JsonObject answer || !answer.Remove("elapsedMicroseconds"))
            return body;
        return answer.ToJsonString();
    }

    private sealed class HasBody : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody => true;
    }

    private sealed class Probe : IWorkflowBlockFactory
    {
        public string BlockTypeId => "probe";

        public string DisplayName => "Probe";

        public string Description => "a block";

        public string Category => "Testing";

        public IReadOnlyCollection<BlockPortDefinition> Inputs => [new("in", "In", PortValueType.String, true, ["a", "b"])];

        public IReadOnlyCollection<BlockPortDefinition> Outputs => [new("out", "Out", PortValueType.OfDeclaration("Map<String,Number>"), false)];

        public IWorkflowBlockPlugin Create() => throw new NotSupportedException("described, never run");
    }
}
