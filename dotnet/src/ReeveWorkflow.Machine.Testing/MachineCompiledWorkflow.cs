using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine.Testing;

/// <summary>A workflow compiled once, from which every process of a test lowers its own program.</summary>
/// <param name="Program">The compiled canvases, which the 1.x executor walks and the machine lowers.</param>
/// <param name="Verdict">The compilation verdict the program is pinned to.</param>
/// <param name="WorkflowId">The workflow's id.</param>
/// <param name="Signature">The parameters and outputs the workflow declares.</param>
[Experimental("RWMACHINE001")]
public sealed record MachineCompiledWorkflow(WorkflowProgram Program, CompilationVerdict Verdict, Guid WorkflowId, CanvasSignature Signature)
{
    private static readonly Guid FixedWorkflowId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private static readonly Guid FixedVersionId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    /// <summary>Lowers the workflow to a machine program. Each call returns a new, equal program.</summary>
    public MachineProgram Lower() => MachineLowering.Lower(Program, WorkflowId, Verdict);

    /// <summary>Compiles <paramref name="graph"/> against <paramref name="blocks"/> and pins it to a verdict.</summary>
    /// <exception cref="InvalidOperationException">The graph does not compile.</exception>
    public static MachineCompiledWorkflow Compile(
        WorkflowDefinition graph, IBlockShapeSource blocks, CanvasSignature signature, CompilationOptions? options = null, string? digest = null,
        Guid? workflowId = null, Guid? versionId = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(blocks);
        ArgumentNullException.ThrowIfNull(signature);
        options ??= new CompilationOptions();
        var result = WorkflowCompiler.Compile(graph, blocks, signature, options);
        if (!result.Succeeded)
            throw new InvalidOperationException(
                "The workflow does not compile: " + string.Join("; ", result.Diagnostics.Select(d => $"{d.RuleId} {d.Message}")));

        var verdict = new CompilationVerdict(
            versionId ?? FixedVersionId,
            digest ?? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(graph.ToJson()))),
            DependencyFingerprint.Compute(result.BoundShapes.Values, options, NodePortEnvironment.Empty),
            true, [], [], DependencyFingerprint.CompilerVersion, DateTimeOffset.UnixEpoch);
        return new MachineCompiledWorkflow(result.Program, verdict, workflowId ?? FixedWorkflowId, signature);
    }
}
