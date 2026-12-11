using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using ReeveWorkflow.Core.Expressions;
using Xunit;

namespace ReeveWorkflow.Core.Tests.Expressions;

public sealed class ExpressionPreviewFailureTests
{
    private static readonly IServiceProvider Services = new ServiceCollection().BuildServiceProvider();

    [Fact]
    public async Task A_host_namespace_that_cannot_be_resolved_fails_the_preview_without_a_rule()
    {
        var registration = new WorkflowExpressionNamespace(
            "device", 1, new DeviceCheck(),
            (_, _) => Task.FromException<IExpressionNamespaceResolver>(new InvalidOperationException("no device")));

        var result = await new ExpressionPreviewService(null, [registration]).PreviewAsync("${device.kitchen}", "global", Services);

        result.Ok.Should().BeFalse();
        result.Value.Should().BeNull();
        result.Type.Should().BeNull();
        result.Error!.Message.Should().Be("Could not resolve host expression namespaces: no device");
        result.Error.Position.Should().Be(0);
        result.Error.RuleId.Should().BeNull();
    }

    [Fact]
    public async Task A_cancelled_namespace_resolution_cancels_the_preview()
    {
        var registration = new WorkflowExpressionNamespace(
            "device", 1, new DeviceCheck(),
            (_, _) => Task.FromException<IExpressionNamespaceResolver>(new OperationCanceledException()));

        var act = () => new ExpressionPreviewService(null, [registration]).PreviewAsync("${device.kitchen}", "global", Services);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_namespace_set_on_the_context_and_registered_by_the_host_fails_the_preview()
    {
        var registration = new WorkflowExpressionNamespace(
            "device", 1, new DeviceCheck(), (_, _) => Task.FromResult<IExpressionNamespaceResolver>(new DeviceResolver()));
        var preview = new ExpressionPreviewService(null, [registration]);
        preview.SetContext("scope", new ExpressionContext.Builder().Namespace(new DeviceResolver(), 1, new DeviceCheck()).Build());

        var result = await preview.PreviewAsync("${device.kitchen}", "scope", Services);

        result.Ok.Should().BeFalse();
        result.Error!.Message.Should().Be(
            "Namespace 'device' is both set on this scope's preview context and registered by the host; keep one.");
        result.Error.Position.Should().Be(0);
        result.Error.RuleId.Should().BeNull();
    }

    [Fact]
    public async Task A_helper_read_that_throws_fails_the_preview_with_the_runtime_error_rule()
    {
        var result = await new ExpressionPreviewService(new ThrowingReadResolver()).PreviewAsync("${helper.x}", "global", Services);

        result.Ok.Should().BeFalse();
        result.Error!.Message.Should().Be("Reading helper values failed: read failed");
        result.Error.Position.Should().Be(0);
        result.Error.RuleId.Should().Be("expression-runtime-error");
    }

    private sealed record DeviceCheck : IExpressionNamespaceStaticCheck
    {
        public string Namespace => "device";

        public NamespacePathCheckAnswer CheckWithKeyType(IReadOnlyList<string> segments) => new(NamespacePathCheck.Yes, "Number");
    }

    private sealed class DeviceResolver : IExpressionNamespaceResolver
    {
        public string Namespace => "device";

        public ResolveResult Resolve(string[] segments) => ResolveResult.Resolved(21.5);
    }

    private sealed class ThrowingReadResolver : IHelperResolver
    {
        public ValueTask<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>> CheckAsync(
            IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>>(
                paths.ToDictionary(path => path, _ => new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "Int")));

        public ValueTask<IReadOnlyDictionary<HelperPath, object?>> ReadAsync(
            IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            ValueTask.FromException<IReadOnlyDictionary<HelperPath, object?>>(new InvalidOperationException("read failed"));
    }
}
