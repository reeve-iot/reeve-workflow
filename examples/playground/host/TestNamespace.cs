using System.Text.Json;
using ReeveWorkflow.Core.Expressions;

namespace Playground.Host;

internal sealed class TestNamespaceStaticCheck : IExpressionNamespaceStaticCheck
{
    public string Namespace => "e2e";

    public NamespacePathCheckAnswer CheckWithKeyType(IReadOnlyList<string> segments) => segments switch
    {
        ["known"] => new(NamespacePathCheck.Yes, "Boolean"),
        ["document"] => new(NamespacePathCheck.Yes, "Json"),
        _ => NamespacePathCheckAnswer.No,
    };
}

internal sealed class TestNamespaceResolver : IExpressionNamespaceResolver
{
    public string Namespace => "e2e";
    public ResolveResult Resolve(string[] segments) => segments switch
    {
        ["document"] => ResolveResult.Resolved(JsonSerializer.SerializeToElement(
            new Dictionary<string, object?> { ["a"] = new Dictionary<string, object?> { ["b"] = new object?[] { true } } })),
        _ => ResolveResult.Resolved(segments is ["known"]),
    };
}
