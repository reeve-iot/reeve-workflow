using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Catalog;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.AspNetCore.Tests;

public sealed class WorkflowExecuteStarterEndpointTests
{
    private static readonly Guid Caller = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Known = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid Unknown = Guid.Parse("33333333-3333-3333-3333-333333333333");

    [Fact]
    public async Task A_registered_starter_runs_the_start_and_its_outputs_are_the_answer()
    {
        var starter = new RecordingStarter { Outputs = new Dictionary<string, object?> { ["total"] = 7 } };
        await using var host = await Host.StartAsync(services => services.AddSingleton<IWorkflowExecuteStarter>(starter));

        using var response = await host.PostAsync(Known, """{"inputParameters":{"Count":3},"debugMode":false}""");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("total").GetInt32().Should().Be(7);
        var start = starter.Starts.Should().ContainSingle().Subject;
        start.WorkflowId.Should().Be(Known);
        start.CallerUserId.Should().Be(Caller);
        start.InputParameters.Should().ContainSingle().Which.Key.Should().Be("Count");
        start.RecordLogEntries.Should().BeFalse();
    }

    [Fact]
    public async Task A_start_without_a_body_records_log_entries_and_carries_no_input_parameters()
    {
        var starter = new RecordingStarter();
        await using var host = await Host.StartAsync(services => services.AddSingleton<IWorkflowExecuteStarter>(starter));

        using var response = await host.PostAsync(Known, null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var start = starter.Starts.Should().ContainSingle().Subject;
        start.RecordLogEntries.Should().BeTrue();
        start.InputParameters.Should().BeNull();
    }

    [Fact]
    public async Task A_caller_the_catalog_refuses_is_a_404_and_the_starter_is_never_called()
    {
        var starter = new RecordingStarter();
        await using var host = await Host.StartAsync(services => services.AddSingleton<IWorkflowExecuteStarter>(starter));

        using var response = await host.PostAsync(Unknown, null);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        starter.Starts.Should().BeEmpty();
    }

    [Fact]
    public async Task A_refusal_the_starter_throws_is_a_403_carrying_the_hosts_code()
    {
        var starter = new RecordingStarter { Failure = new WorkflowStartRefusedException(Known, "host_code", "not now") };
        await using var host = await Host.StartAsync(services => services.AddSingleton<IWorkflowExecuteStarter>(starter));

        using var response = await host.PostAsync(Known, null);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.GetProperty(WorkflowStartRefusedException.ProblemExtension).GetString().Should().Be("host_code");
    }

    [Fact]
    public async Task A_concurrency_refusal_the_starter_throws_is_a_409_with_the_conflict_body()
    {
        var starter = new RecordingStarter { Failure = new WorkflowConcurrencyException(Known, "Single", "Dropped", "busy") };
        await using var host = await Host.StartAsync(services => services.AddSingleton<IWorkflowExecuteStarter>(starter));

        using var response = await host.PostAsync(Known, null);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("mode").GetString().Should().Be("Single");
        body.RootElement.GetProperty("outcome").GetString().Should().Be("Dropped");
        body.RootElement.GetProperty("message").GetString().Should().Be("busy");
    }

    [Fact]
    public async Task An_exception_of_the_hosts_own_reaches_the_hosts_exception_handling()
    {
        var starter = new RecordingStarter { Failure = new HostRefusal() };
        await using var host = await Host.StartAsync(
            services =>
            {
                services.AddSingleton<IWorkflowExecuteStarter>(starter);
                services.AddProblemDetails();
                services.AddExceptionHandler<HostRefusalHandler>();
            },
            app => app.UseExceptionHandler());

        using var response = await host.PostAsync(Known, null);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await response.Content.ReadAsStringAsync()).Should().Be("host refusal");
    }

    [Fact]
    public async Task The_requests_cancellation_reaches_the_starter()
    {
        var starter = new WaitingStarter();
        await using var host = await Host.StartAsync(services => services.AddSingleton<IWorkflowExecuteStarter>(starter));
        using var caller = new CancellationTokenSource();

        var call = host.PostAsync(Known, null, caller.Token);
        await starter.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        await caller.CancelAsync();

        await starter.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        await call.Invoking(c => c).Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData("node-failed")]
    [InlineData("handled-error-rethrown")]
    [InlineData("timed-out")]
    public async Task A_run_that_ended_in_failure_answers_200_with_no_outputs(string outcome)
    {
        var starter = new RecordingStarter { Failure = outcome switch
        {
            "node-failed" => new WorkflowNodeExecutionException("it broke", "a", "noop"),
            "handled-error-rethrown" => new SubCanvasRethrowException("again"),
            _ => new WorkflowRunTimedOutException(Known, 20),
        } };
        await using var host = await Host.StartAsync(services => services.AddSingleton<IWorkflowExecuteStarter>(starter));

        using var response = await host.PostAsync(Known, null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.EnumerateObject().Should().BeEmpty();
    }

    [Theory]
    [InlineData("superseded")]
    [InlineData("cancelled")]
    public async Task A_run_stopped_by_someone_else_answers_499(string outcome)
    {
        var starter = new RecordingStarter { Failure = outcome == "superseded"
            ? new WorkflowSupersededException(Known, "Restart")
            : new WorkflowRunCancelledException(Known, null) };
        await using var host = await Host.StartAsync(services => services.AddSingleton<IWorkflowExecuteStarter>(starter));

        using var response = await host.PostAsync(Known, null);

        response.StatusCode.Should().Be((HttpStatusCode)499);
    }

    [Theory]
    [InlineData("scripting", HttpStatusCode.Forbidden)]
    [InlineData("missing", HttpStatusCode.NotFound)]
    [InlineData("invalid", HttpStatusCode.BadRequest)]
    public async Task A_refusal_of_the_start_is_answered_with_its_status(string outcome, HttpStatusCode status)
    {
        var starter = new RecordingStarter { Failure = outcome switch
        {
            "scripting" => new WorkflowScriptingPermissionException(),
            "missing" => new WorkflowNotFoundException(Known),
            _ => new WorkflowValidationException("Workflow has no published version."),
        } };
        await using var host = await Host.StartAsync(services => services.AddSingleton<IWorkflowExecuteStarter>(starter));

        using var response = await host.PostAsync(Known, null);

        response.StatusCode.Should().Be(status);
    }

    [Fact]
    public async Task A_version_that_does_not_compile_is_a_400_carrying_its_diagnostics()
    {
        var starter = new RecordingStarter
        {
            Failure = new WorkflowDoesNotCompileException([new CompilationDiagnostic("rule-x", "wrong", "gone")]),
        };
        await using var host = await Host.StartAsync(services => services.AddSingleton<IWorkflowExecuteStarter>(starter));

        using var response = await host.PostAsync(Known, null);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var diagnostic = body.RootElement.GetProperty(WorkflowDoesNotCompileException.ProblemExtension)[0];
        diagnostic.GetProperty("ruleId").GetString().Should().Be("rule-x");
        diagnostic.GetProperty("nodeId").GetString().Should().Be("gone");
    }

    [Fact]
    public async Task Findings_of_a_start_are_a_400_carrying_them_as_diagnostics()
    {
        var starter = new RecordingStarter
        {
            Failure = new WorkflowStartFindingsException(
                Known, Known, WorkflowFailureReasons.StartArgumentsInvalid, [new WorkflowValidationFinding("host_code", "not so")]),
        };
        await using var host = await Host.StartAsync(services => services.AddSingleton<IWorkflowExecuteStarter>(starter));

        using var response = await host.PostAsync(Known, null);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.GetProperty(WorkflowStartFindingsException.ProblemExtension)[0]
            .GetProperty("ruleId").GetString().Should().Be("host_code");
    }

    [Theory]
    [InlineData("unanswered")]
    [InlineData("admission-faulted")]
    public async Task A_start_that_could_not_be_judged_is_a_503_with_retry_after_and_serves_no_fault(string outcome)
    {
        var starter = new RecordingStarter { Failure = outcome == "unanswered"
            ? new WorkflowCompilationUnansweredException(Known, Known, new InvalidOperationException("check down"))
            : new WorkflowStartRefusedException(
                Known, WorkflowStartRefusalCodes.AdmissionFaulted, "could not be answered", new InvalidOperationException("db down")) };
        await using var host = await Host.StartAsync(services => services.AddSingleton<IWorkflowExecuteStarter>(starter));

        using var response = await host.PostAsync(Known, null);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        response.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(5));
        (await response.Content.ReadAsStringAsync()).Should().NotContain("down");
    }

    [Theory]
    [InlineData("{\"debugMode\":\"yes\"}", "The request body could not be read: reading stopped at $.debugMode (line 1, byte 19).")]
    [InlineData("{\"inputParameters\":", "The request body could not be read: reading stopped at $.inputParameters (line 1, byte 20).")]
    [InlineData("{\"inputParameters\":{\"Count\":1,\"Count\":2}}", "The request body could not be read: reading stopped at $.inputParameters.Count (line 1, byte 40).")]
    [InlineData("{\"debugMode\":true,\"debugMode\":false}", "The request body could not be read: reading stopped at $.debugMode (line 1, byte 31).")]
    [InlineData("{\"inputParameters\":{\"Doc\":{\"a\":{\"k\":1,\"k\":2}}}}", "The request body could not be read: reading stopped at $.inputParameters.Doc (line 1, byte 46).")]
    public async Task A_body_that_cannot_be_bound_is_a_400_in_the_compile_problem_shape_and_starts_nothing(string body, string detail)
    {
        var starter = new RecordingStarter();
        await using var host = await Host.StartAsync(services => services.AddSingleton<IWorkflowExecuteStarter>(starter));

        using var response = await host.PostAsync(Known, body);

        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, because: text);
        using var problem = JsonDocument.Parse(text);
        problem.RootElement.GetProperty("status").GetInt32().Should().Be(400);
        problem.RootElement.GetProperty("diagnostics").GetArrayLength().Should().Be(0);
        problem.RootElement.GetProperty("detail").GetString().Should().Be(detail);
        text.Should().NotContain("ReeveWorkflow.").And.NotContain(".NET");
        starter.Starts.Should().BeEmpty();
    }

    [Fact]
    public void Mapping_without_a_registered_starter_is_refused_and_says_what_to_register()
    {
        var app = WebApplication.CreateBuilder().Build();

        var mapping = () => app.MapWorkflowApi("api/workflows");

        mapping.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("IWorkflowExecuteStarter").And.Contain("AddScoped");
    }

    private sealed class HostRefusal : Exception;

    private sealed class HostRefusalHandler : IExceptionHandler
    {
        public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
        {
            if (exception is not HostRefusal)
                return false;

            httpContext.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await httpContext.Response.WriteAsync("host refusal", cancellationToken);
            return true;
        }
    }

    private sealed class RecordingStarter : IWorkflowExecuteStarter
    {
        public List<WorkflowExecuteStart> Starts { get; } = [];

        public IReadOnlyDictionary<string, object?> Outputs { get; init; } = new Dictionary<string, object?>();

        public Exception? Failure { get; init; }

        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(WorkflowExecuteStart start, CancellationToken cancellationToken)
        {
            Starts.Add(start);
            return Failure is null ? Task.FromResult(Outputs) : Task.FromException<IReadOnlyDictionary<string, object?>>(Failure);
        }
    }

    private sealed class WaitingStarter : IWorkflowExecuteStarter
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(WorkflowExecuteStart start, CancellationToken cancellationToken)
        {
            Entered.SetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Cancelled.SetResult();
                throw;
            }

            return new Dictionary<string, object?>();
        }
    }

    private sealed class KnownWorkflowCatalog : IWorkflowCatalog
    {
        public Task<WorkflowResponse> GetWorkflowAsync(Guid userId, Guid workflowId, CancellationToken cancellationToken = default)
        {
            if (workflowId != Known)
                throw new WorkflowNotFoundException(workflowId);

            return Task.FromResult(new WorkflowResponse(
                Known, "known", null, null, "{}", null, null, false, null, null, null, Caller,
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null, null));
        }

        public Task<IReadOnlyCollection<WorkflowSummaryResponse>> GetWorkflowsAsync(Guid userId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<WorkflowImportValidationResult> ValidateWorkflowImportAsync(
            string? definitionJson, string? inputParametersJson, string? outputParametersJson,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyCollection<WorkflowExecutionResponse>> GetExecutionsAsync(
            Guid userId, Guid workflowId, bool? hasErrors = null, string? status = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<PagedWorkflowExecutionsResponse> GetExecutionsPagedAsync(
            Guid userId, Guid workflowId, int skip = 0, int take = 50, bool? hasErrors = null,
            string? status = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<WorkflowExecutionDetailResponse> GetExecutionAsync(
            Guid userId, Guid workflowId, Guid executionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyCollection<WorkflowExecutionStepResponse>> GetExecutionReplayAsync(
            Guid userId, Guid workflowId, Guid executionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyCollection<WorkflowVersionSummaryResponse>> GetWorkflowVersionsAsync(
            Guid userId, Guid workflowId, int page = 1, int pageSize = 20, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<WorkflowVersionResponse> GetWorkflowVersionAsync(
            Guid userId, Guid workflowId, int versionNumber, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<WorkflowDiffResponse> DiffVersionsAsync(
            Guid userId, Guid workflowId, int versionA, int versionB, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class Host : IAsyncDisposable
    {
        private readonly WebApplication app;
        private readonly HttpClient client;

        private Host(WebApplication app, HttpClient client)
        {
            this.app = app;
            this.client = client;
        }

        public static async Task<Host> StartAsync(Action<IServiceCollection> configureServices, Action<WebApplication>? configureApp = null)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.SetMinimumLevel(LogLevel.None);
            builder.WebHost.UseSetting("urls", "http://127.0.0.1:0");
            builder.Services.AddSingleton<IWorkflowCatalog>(new KnownWorkflowCatalog());
            configureServices(builder.Services);

            var app = builder.Build();
            configureApp?.Invoke(app);
            app.Use((context, next) =>
            {
                context.User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim(ClaimTypes.NameIdentifier, Caller.ToString())], "test"));
                return next(context);
            });
            app.MapWorkflowApi("api/workflows").AllowAnonymous();
            await app.StartAsync();
            return new Host(app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
        }

        public Task<HttpResponseMessage> PostAsync(Guid id, string? json, CancellationToken cancellationToken = default) =>
            client.PostAsync(
                $"/api/workflows/{id}/execute",
                json is null ? null : new StringContent(json, Encoding.UTF8, "application/json"),
                cancellationToken);

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }
}
