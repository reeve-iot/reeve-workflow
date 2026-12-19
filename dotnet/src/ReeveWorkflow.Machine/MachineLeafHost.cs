using Microsoft.Extensions.Logging;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;

namespace ReeveWorkflow.Machine;

internal sealed record MachineLeafHost(
    IWorkflowBlocks Blocks, ILogger BlockLogger, WorkflowGraphExecutorOptions Options, IWorkflowBlockSandbox? Sandbox,
    IHelperResolver HelperResolver, WorkflowTypeVocabulary? Vocabulary = null)
{
    public TimeProvider Clock => Options.TimeProvider ?? TimeProvider.System;
}
