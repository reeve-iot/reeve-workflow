using Microsoft.Extensions.Logging;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;

namespace ReeveWorkflow.Machine;

internal sealed record MachineLeafHost(
    IWorkflowBlocks Blocks, ILogger BlockLogger, WorkflowGraphExecutorOptions Options, IWorkflowBlockSandbox? Sandbox,
    IHelperResolver? Helpers = null)
{
    public IHelperResolver HelperResolver => Helpers ?? NullHelperResolver.Instance;

    public TimeProvider Clock => Options.TimeProvider ?? TimeProvider.System;
}
