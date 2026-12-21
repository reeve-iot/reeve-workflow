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
using ReeveWorkflow.Core.Execution;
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
        starter.Observations.Should().ContainSingle().Which.Should().BeNull();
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

    [Fact]
    public async Task With_a_starter_and_an_engine_both_registered_only_the_starter_runs_the_start()
    {
        var starter = new RecordingStarter();
        var engine = new RecordingEngine();
        await using var host = await Host.StartAsync(services =>
        {
            services.AddSingleton<IWorkflowExecuteStarter>(starter);
            services.AddSingleton<IWorkflowEngine>(engine);
        });

        using var response = await host.PostAsync(Known, null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        starter.Starts.Should().ContainSingle();
        engine.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Without_a_starter_the_endpoint_runs_the_start_on_the_engine_with_the_requests_observation()
    {
        var engine = new RecordingEngine();
        await using var host = await Host.StartAsync(services => services.AddSingleton<IWorkflowEngine>(engine));

        using var response = await host.PostAsync(Known, """{"inputParameters":{"Count":3},"debugMode":false}""");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("engine").GetBoolean().Should().BeTrue();
        engine.WorkflowId.Should().Be(Known);
        engine.Fire.Should().BeNull();
        engine.InputParameters.Should().ContainSingle().Which.Key.Should().Be("Count");
        engine.Observation.Should().NotBeNull();
        engine.Observation!.RecordLogEntries.Should().BeFalse();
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

        public List<WorkflowRunObservation?> Observations { get; } = [];

        public IReadOnlyDictionary<string, object?> Outputs { get; init; } = new Dictionary<string, object?>();

        public Exception? Failure { get; init; }

        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(WorkflowExecuteStart start, CancellationToken cancellationToken)
        {
            Starts.Add(start);
            Observations.Add(WorkflowRunObservationScope.Consume());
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

    private sealed class RecordingEngine : IWorkflowEngine
    {
        public int Calls { get; private set; }

        public Guid WorkflowId { get; private set; }

        public WorkflowFire? Fire { get; private set; }

        public IReadOnlyDictionary<string, object?>? InputParameters { get; private set; }

        public WorkflowRunObservation? Observation { get; private set; }

        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            Guid workflowId,
            WorkflowFire? fire,
            IReadOnlyDictionary<string, object?>? inputParameters,
            Guid? parentExecutionId = null,
            int? iterationIndex = null,
            string? callStackJson = null,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            WorkflowId = workflowId;
            Fire = fire;
            InputParameters = inputParameters;
            Observation = WorkflowRunObservationScope.Consume();
            return Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?> { ["engine"] = true });
        }

        public Task ResumeAsync(Guid executionId, Guid workflowId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> IsBlockIdempotentAsync(Guid workflowId, string blockPath, Guid? versionId = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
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
