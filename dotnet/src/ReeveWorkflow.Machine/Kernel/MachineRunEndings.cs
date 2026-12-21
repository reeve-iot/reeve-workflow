namespace ReeveWorkflow.Machine.Kernel;

internal static class MachineRunEndings
{
    public static RunImage FailedBy(RunImage image, MachineFailure failure) => image with
    {
        LiveValues = [],
        Skipped = [],
        LeafStates = [],
        Frames = [],
        Handlers = [],
        Noted = [],
        Pending = new RunImageNotPending(),
        Restart = null,
        Ending = new RunImageEnding(RunImageEndingKind.Failed, new RunImageFailure(failure.Code, failure.Category, failure.Message, failure.NodeId, failure.BlockTypeId, failure.ExceptionType)),
    };

    public static bool RefusesTheImage(MachineStepException exception) => exception.Code is
        MachineRules.BlockNotRegistered or MachineRules.ImageNotSettled or MachineRules.ImagePendingMismatch or MachineRules.ImageFrameMismatch or MachineRules.ImageHandlerMismatch;

    public static MachineFailure Named(string code, string message) => new(code, null, message, null, null, null);
}
