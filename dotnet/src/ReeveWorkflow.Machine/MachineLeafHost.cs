using Microsoft.Extensions.Logging;
using ReeveWorkflow.Core.Execution;

namespace ReeveWorkflow.Machine;

internal sealed record MachineLeafHost(
    IWorkflowBlocks Blocks, ILogger BlockLogger, WorkflowGraphExecutorOptions Options, IWorkflowBlockSandbox? Sandbox)
{
    public TimeProvider Clock => Options.TimeProvider ?? TimeProvider.System;
}
