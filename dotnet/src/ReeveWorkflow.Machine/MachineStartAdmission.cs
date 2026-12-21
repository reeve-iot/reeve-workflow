using System.Diagnostics.CodeAnalysis;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine;

/// <summary>The one question of a root start that <see cref="MachineCore.Start"/> cannot answer: whether the host's <see cref="IWorkflowStartArgumentValidator"/> accepts the arguments of the parameters whose type holds a host atom or constructor.
/// <see cref="MachineCore.Start"/> is pure and synchronous, so it reads the parameters and the trigger payload and asks no one; a driver asks the validator here, before <see cref="MachineLinker.LinkStartAsync"/>, as the 1.x admission asks it before the node validator, the callee run-policy refusal and the link gate.</summary>
[Experimental("RWMACHINE001")]
public static class MachineStartAdmission
{
    private const string StartUnanswered = "Whether this workflow may start could not be answered.";

    /// <summary>Reads the parameters and the trigger payload of <paramref name="start"/> as <see cref="MachineCore.Start"/> reads them, and asks the host's validator once about the host-typed arguments, as the 1.x admission does.
    /// The parameters are checked against the signature of the root canvas of the program in <paramref name="root"/> and the payload against the trigger namespace of the compilation options of <paramref name="runner"/>, which are the options its policy carries into <see cref="MachineCore.Start"/>.
    /// The validator is the <see cref="IWorkflowStartArgumentValidator"/> registered in <paramref name="services"/>, resolved as the call path resolves it; none registered asks no one. It is asked only when the read finds no problem and at least one argument holds a host-typed value, and its findings are refused together.
    /// A driver calls this once per root start, before <see cref="MachineLinker.LinkStartAsync"/>, with the same <see cref="WorkflowStartRequest"/> it gave <see cref="IWorkflowStartAdmission"/>, so that arguments are refused in the order 1.x refuses them. <see cref="MachineCore.Start"/>, which follows, reads them again and asks no validator.</summary>
    /// <param name="runner">The leaf runner that runs the program's leaves.</param>
    /// <param name="root">The root workflow the run starts, as given to <see cref="MachineLinker.LinkStartAsync"/>.</param>
    /// <param name="start">The start, as given to <see cref="MachineCore.Start"/>.</param>
    /// <param name="request">What the host gave <see cref="IWorkflowStartAdmission"/> for this start. The validator is asked with it.</param>
    /// <param name="services">The services the driver gives the runner's <c>RunAsync</c>.</param>
    /// <param name="cancellationToken">The caller's token, which is passed to the validator.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="request"/> names another workflow, another version or another trigger than <paramref name="root"/> and <paramref name="start"/>, or the compiled program holds no root canvas.</exception>
    /// <exception cref="WorkflowStartFindingsException">A required parameter is missing (<see cref="WorkflowStartArgumentCodes.Missing"/>), an argument is not a parameter (<see cref="WorkflowStartArgumentCodes.Unknown"/>), a parameter or a payload field does not read as its declared type or term (<see cref="WorkflowStartArgumentCodes.TypeMismatch"/>), or the validator gave findings; the reason is <see cref="WorkflowFailureReasons.StartArgumentsInvalid"/>. The validator is not asked when the read already has findings.</exception>
    /// <exception cref="WorkflowStartRefusedException">The trigger namespace's check threw while the payload was read, the validator threw, or the validator answered nothing (<see cref="WorkflowStartRefusalCodes.AdmissionFaulted"/>); a throw is the inner exception.</exception>
    /// <exception cref="RunImageException">The runner was built without compilation options and the workflow declares parameters, the start carries arguments or the envelope carries a payload, so that no type or term reads them (<see cref="RunImageRules.ConstantNotCanonical"/>), as <see cref="MachineCore.Start"/> refuses them.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled while the validator was asked.</exception>
    public static async Task AdmitArgumentsAsync(
        MachineLeafRunner runner, MachineLinkRoot root, MachineRunStart start, WorkflowStartRequest request, IServiceProvider services,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(root.Program);
        ArgumentNullException.ThrowIfNull(root.Verdict);
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(start.Parameters);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(services);
        RefuseForeign(root, start, request);

        var signature = (root.Program.Canvases.FirstOrDefault(canvas => canvas.CanvasPath.IsRoot)
            ?? throw new ArgumentException("The compiled program holds no root canvas.", nameof(root))).Signature;
        if (runner.Compilation is not { } compilation)
        {
            MachineTriggerAdmission.RefuseWithoutCompilation(start, signature);
            return;
        }

        var read = MachineTriggerAdmission.Read(root.WorkflowId, signature, compilation, start);
        var findings = new List<WorkflowValidationFinding>(read.Findings);
        if (findings.Count == 0 && read.HostArguments.Count > 0
            && services.GetService(typeof(IWorkflowStartArgumentValidator)) is IWorkflowStartArgumentValidator validator)
            findings.AddRange(await AskAsync(root.WorkflowId, validator, new WorkflowStartArgumentsRequest(request, read.HostArguments), cancellationToken).ConfigureAwait(false));

        if (findings.Count > 0)
            throw new WorkflowStartFindingsException(root.WorkflowId, root.Verdict.WorkflowVersionId, WorkflowFailureReasons.StartArgumentsInvalid, findings);
    }

    private static async Task<IReadOnlyList<WorkflowValidationFinding>> AskAsync(
        Guid workflowId, IWorkflowStartArgumentValidator validator, WorkflowStartArgumentsRequest asked, CancellationToken cancellationToken)
    {
        try
        {
            var answer = await validator.ValidateAsync(asked, cancellationToken).ConfigureAwait(false);
            if (answer is not null)
                return answer;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception fault)
        {
            throw new WorkflowStartRefusedException(workflowId, WorkflowStartRefusalCodes.AdmissionFaulted, StartUnanswered, fault);
        }

        throw new WorkflowStartRefusedException(workflowId, WorkflowStartRefusalCodes.AdmissionFaulted, StartUnanswered);
    }

    private static void RefuseForeign(MachineLinkRoot root, MachineRunStart start, WorkflowStartRequest request)
    {
        var differs = request.WorkflowId != root.WorkflowId ? nameof(WorkflowStartRequest.WorkflowId)
            : request.VersionId != root.Verdict.WorkflowVersionId ? nameof(WorkflowStartRequest.VersionId)
            : request.TriggerId != start.TriggerId ? nameof(WorkflowStartRequest.TriggerId)
            : null;
        if (differs is not null)
            throw new ArgumentException($"The request's {differs} differs from the root's or the start's: the request must describe this start, the one the host gave the start admission.", nameof(request));
    }
}
