using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting.Defaults;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Blocks.Tests;

internal static class CompiledGraph
{
    public static RegisteredWorkflowBlocks Blocks(params IWorkflowBlockFactory[] extra)
    {
        var services = new ServiceCollection();
        services.AddStandardWorkflowBlocks();
        foreach (var factory in extra)
            services.AddSingleton(factory);
        return new RegisteredWorkflowBlocks(services.BuildServiceProvider().GetServices<IWorkflowBlockFactory>());
    }

    public static WorkflowDefinition Read(string json) =>
        StoredWorkflowDocument.Read(json, out var fault)?.Definition ?? throw new InvalidOperationException(fault!.Describe());

    public static CompilationResult Compile(WorkflowDefinition definition, IWorkflowBlocks blocks) =>
        WorkflowCompiler.Compile(definition, new CatalogueBlockShapeSource(blocks), CanvasSignature.Empty);

    public static string[] Refusals(WorkflowDefinition definition, IWorkflowBlocks blocks) =>
        [.. Compile(definition, blocks).Diagnostics.Select(d => $"{d.RuleId}@{d.NodeId}.{d.PortName}")];

    public static async Task<Dictionary<string, IReadOnlyDictionary<string, object?>>> RunAsync(
        WorkflowDefinition definition, IWorkflowBlocks blocks)
    {
        var result = Compile(definition, blocks);
        result.Diagnostics.Should().BeEmpty(string.Join("; ", result.Diagnostics.Select(d => d.RuleId + ": " + d.Message)));
        return (await MachineGraph.RunAsync(definition, blocks)).Completed().Outputs;
    }

    public static JsonElement Json<T>(T value) => JsonSerializer.SerializeToElement(value);
}
