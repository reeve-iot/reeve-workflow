using System.Collections;
using System.Collections.ObjectModel;
using System.Dynamic;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace ReeveWorkflow.Blocks.Tests;

public sealed class BlockValueShapeTests
{
    public sealed record Row(string Name, int N);

    private sealed record Shape(Func<object?> Make);

    private const string ItemsJson = """[{"Name":"a","N":1},{"Name":"b","N":2}]""";

    private static readonly Dictionary<string, Shape> Collections = new()
    {
        ["records"] = new(() => new List<Row> { new("a", 1), new("b", 2) }),
        ["record array"] = new(() => new[] { new Row("a", 1), new Row("b", 2) }),
        ["dictionaries"] = new(() => new List<object?> { Map("a", 1), Map("b", 2) }),
        ["read-only dictionaries"] = new(() => new List<IReadOnlyDictionary<string, object?>>
            { new ReadOnlyDictionary<string, object?>(Map("a", 1)), new ReadOnlyDictionary<string, object?>(Map("b", 2)) }),
        ["expando objects"] = new(() => new List<object> { Expando("a", 1), Expando("b", 2) }),
        ["read-only maps"] = new(() => new List<object> { new ReadOnlyMap(Map("a", 1)), new ReadOnlyMap(Map("b", 2)) }),
        ["hashtables"] = new(() => new List<object> { new Hashtable { ["Name"] = "a", ["N"] = 1 }, new Hashtable { ["Name"] = "b", ["N"] = 2 } }),
        ["json array"] = new(() => Element(ItemsJson)),
        ["list of json objects"] = new(() => Element(ItemsJson).EnumerateArray().Select(e => e.Clone()).ToList()),
        ["dictionaries with json members"] = new(() => new List<object?>
        {
            new Dictionary<string, object?> { ["Name"] = Element("\"a\""), ["N"] = Element("1") },
            new Dictionary<string, object?> { ["Name"] = Element("\"b\""), ["N"] = Element("2") },
        }),
    };

    private static readonly Dictionary<string, (Shape Shape, string Message)> RefusedCollections = new()
    {
        ["text"] = (new(() => "ab"), "Input 'Collection' must be a collection, not text."),
        ["json text"] = (new(() => ItemsJson), "Input 'Collection' must be a collection, not text."),
        ["json string"] = (new(() => Element("\"ab\"")), "Input 'Collection' must be a collection, not text."),
        ["object"] = (new(() => Map("a", 1)), "Input 'Collection' must be a collection, not an object."),
        ["json object"] = (new(() => Element("""{"Name":"a","N":1}""")), "Input 'Collection' must be a collection, not an object."),
        ["expando object"] = (new(() => Expando("a", 1)), "Input 'Collection' must be a collection, not an object."),
        ["read-only map"] = (new(() => new ReadOnlyMap(Map("a", 1))), "Input 'Collection' must be a collection, not an object."),
        ["record"] = (new(() => new Row("a", 1)), "Input 'Collection' is required and must be an IEnumerable."),
        ["number"] = (new(() => 5), "Input 'Collection' is required and must be an IEnumerable."),
    };

    private static readonly Dictionary<string, Shape> HeaderShapes = new()
    {
        ["string map"] = new(() => new Dictionary<string, string> { ["X-Key"] = "k", ["X-Num"] = "5" }),
        ["read-only string map"] = new(() => new ReadOnlyDictionary<string, string>(new Dictionary<string, string> { ["X-Key"] = "k", ["X-Num"] = "5" })),
    };

    private const string NotAMap = "Input 'Headers' must be a map of field names to values.";

    private static readonly Dictionary<string, (Shape Shape, string Message)> RefusedHeaders = new()
    {
        ["object map"] = (new(() => new Dictionary<string, object?> { ["X-Key"] = "k" }), NotAMap),
        ["json object"] = (new(() => Element("""{"X-Key":"k"}""")), NotAMap),
        ["json text"] = (new(() => """{"X-Key":"k"}"""), NotAMap),
        ["json array"] = (new(() => Element("""["X-Key: k"]""")), NotAMap),
        ["list of text"] = (new(() => new List<string> { "X-Key: k" }), NotAMap),
        ["record"] = (new(() => new Row("a", 1)), NotAMap),
        ["key that is no token"] = (new(() => new Dictionary<string, string> { ["X-Key"] = "k", ["X Key"] = "k" }),
            "Input 'Headers' key 'X...' is not a field name; a name is a token, and its character 2 is not a token character."),
        ["transport field"] = (new(() => new Dictionary<string, string> { ["Transfer-Encoding"] = "gzip" }),
            "Input 'Headers' key 'Transfer-Encoding' is a field the block takes from the Url, the Body or the connection, so an entry cannot set it."),
        ["value beyond ASCII"] = (new(() => new Dictionary<string, string> { ["X-Key"] = "k\u00a0" + "l" }),
            "Input 'Headers' key 'X-Key' has a value with a character other than visible ASCII, a space or a tab, which a field value cannot hold."),
    };

    public static TheoryData<string> CollectionCases => [.. Collections.Keys];
    public static TheoryData<string> RefusedCollectionCases => [.. RefusedCollections.Keys];
    public static TheoryData<string> HeaderCases => [.. HeaderShapes.Keys];
    public static TheoryData<string> RefusedHeaderCases => [.. RefusedHeaders.Keys];

    [Theory]
    [MemberData(nameof(CollectionCases))]
    public void IterateOver_reads_each_item_whatever_shape_the_collection_arrives_in(string shape)
    {
        var items = ContainerRules.ReadCollection(new Dictionary<string, object?> { ["Collection"] = Collections[shape].Make() }, "Collection");

        items.Cast<object?>().Select(Canonical).Should().Equal(["""{"N":1,"Name":"a"}""", """{"N":2,"Name":"b"}"""]);
    }

    [Theory]
    [MemberData(nameof(RefusedCollectionCases))]
    public void IterateOver_refuses_a_value_that_is_not_a_collection_naming_Collection(string shape)
    {
        var (value, message) = RefusedCollections[shape];

        var read = () => ContainerRules.ReadCollection(new Dictionary<string, object?> { ["Collection"] = value.Make() }, "Collection");

        read.Should().Throw<ArgumentException>().WithMessage(message);
    }

    [Theory]
    [MemberData(nameof(HeaderCases))]
    public async Task HttpRequest_sends_the_same_headers_from_any_map_of_text(string shape)
    {
        var probe = new Probe();

        await Send(probe, HeaderShapes[shape].Make());

        probe.Sent.Should().ContainSingle().Which.Should().Equal(new Dictionary<string, string> { ["X-Key"] = "k", ["X-Num"] = "5" });
    }

    [Theory]
    [MemberData(nameof(RefusedHeaderCases))]
    public async Task HttpRequest_refuses_headers_it_cannot_send_naming_Headers(string shape)
    {
        var probe = new Probe();
        var (value, message) = RefusedHeaders[shape];

        var run = () => Send(probe, value.Make());

        (await run.Should().ThrowAsync<ArgumentException>()).Which.Message.Should().Be(message);
        probe.Sent.Should().BeEmpty("a request whose headers are refused is never sent");
    }

    private static Task<IReadOnlyDictionary<string, object?>> Send(Probe probe, object? headers) =>
        new CapturingHttpRequestBlock(probe).ExecuteAsync(
            new Dictionary<string, object?> { ["Url"] = "http://headers.test/", ["Headers"] = headers },
            new WorkflowBlockContext
            {
                ExecutionId = Guid.NewGuid(), UserId = Guid.NewGuid(), Logger = NullLogger.Instance, Services = EmptyServices.Instance,
            },
            CancellationToken.None);

    private static string Canonical(object? value)
    {
        var node = JsonSerializer.SerializeToNode(value, WorkflowGraphHelpers.JsonOptions);
        return node is JsonObject o
            ? new JsonObject(o.OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone()))).ToJsonString()
            : node?.ToJsonString() ?? "null";
    }

    private static Dictionary<string, object?> Map(string name, int n) => new() { ["Name"] = name, ["N"] = n };

    private static IDictionary<string, object?> Expando(string name, int n)
    {
        IDictionary<string, object?> expando = new ExpandoObject();
        expando["Name"] = name;
        expando["N"] = n;
        return expando;
    }

    private static JsonElement Element(string json) => JsonElement.Parse(json);


    private sealed class ReadOnlyMap(Dictionary<string, object?> entries) : IReadOnlyDictionary<string, object?>
    {
        public object? this[string key] => entries[key];
        public IEnumerable<string> Keys => entries.Keys;
        public IEnumerable<object?> Values => entries.Values;
        public int Count => entries.Count;
        public bool ContainsKey(string key) => entries.ContainsKey(key);
        public bool TryGetValue(string key, out object? value) => entries.TryGetValue(key, out value);
        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => entries.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class Probe
    {
        public List<Dictionary<string, string>> Sent { get; } = [];
    }

    private sealed class CapturingHttpRequestBlock(Probe probe) : HttpRequestBlock
    {
        protected override HttpClientLease ResolveHttpClient(WorkflowBlockContext context) =>
            new(new HttpClient(new Capture(probe)), CallerOwnsClient: true);

        private sealed class Capture(Probe probe) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                probe.Sent.Add(request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value)));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("") });
            }
        }
    }

    private sealed class EmptyServices : IServiceProvider
    {
        public static readonly EmptyServices Instance = new();
        public object? GetService(Type serviceType) => null;
    }
}
