using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.FileProviders;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Editor;

namespace Playground.Host;

internal static class TestPage
{
    public static void MapTestPage(this WebApplication app, string root)
    {
        app.MapGet("/catalogue-refusal/api/workflow-blocks", () => TypedResults.Ok(RefusedCatalogue())).AllowAnonymous();
        app.MapGet("/catalogue-refusal/api/workflows/port-types", ([FromServices] CompilationOptions options, [FromServices] IServiceProvider services) =>
            TypedResults.Ok(PortTypeVocabularyResponse.From(options.Vocabulary, services))).AllowAnonymous();
        app.MapGet("/catalogue-refusal/api/workflows", () => TypedResults.Ok(Array.Empty<WorkflowSummaryResponse>())).AllowAnonymous();

        app.MapGet("/e2e-echo/{name}", (string name, HttpRequest request) => TypedResults.Text(request.Headers[name].ToString())).AllowAnonymous();

        var files = new PhysicalFileProvider(root);
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
        app.UseStaticFiles(new StaticFileOptions { FileProvider = files });
    }

    private static WorkflowBlockTypeResponse[] RefusedCatalogue()
    {
        var port = new BlockPortResponse("Out", "Out", "String", false, null);
        var plain = new WorkflowBlockTypeResponse(
            "unique-catalogue", "Plain block", "", "Catalogue refusals", [],
            [port], [], [],
            new Dictionary<string, IReadOnlyCollection<BlockPortResponse>>(),
            new Dictionary<string, IReadOnlyCollection<BlockPortResponse>>(),
            HasDynamicPorts: false);
        return
        [
            plain,
            plain with
            {
                BlockTypeId = "unparseable-term-catalogue", DisplayName = "Unparseable term",
                Inputs = [port with { Name = "Payload", Type = "Int??" }], Outputs = [],
            },
        ];
    }
}
