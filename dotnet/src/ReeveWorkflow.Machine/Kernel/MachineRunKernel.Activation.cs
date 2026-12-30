using ReeveWorkflow.Core.Hosting;

namespace ReeveWorkflow.Machine.Kernel;

public sealed partial class MachineRunKernel
{
    /// <summary>Reads the run's row and rebuilds the kernel's memory from it: the image, the history cursor and options, and the program linked again from the versions the image pins. It arms the schedule the stored state needs, because every run ensures its own reminders when it is activated; a run that never parked needs none but a wake it decides, and the kernel takes it that nothing is armed for it.
    /// An image that does not read, a program that is not the one the image was written for (<see cref="RunImageRules.ProgramMismatch"/>), a callee that is no longer available or a lowering refusal ends the run by name, <see cref="MachineRunActivation.Ended"/>, failed with that refusal's code.</summary>
    /// <exception cref="InvalidOperationException">The kernel was activated already.</exception>
    /// <exception cref="ObjectDisposedException">The kernel was disposed.</exception>
    public Task<MachineRunActivation> ActivateAsync(CancellationToken cancellationToken) => ActivateFromAsync(null, cancellationToken);

    /// <summary>Activates the kernel of a run that was just given a place from <paramref name="granted"/>, as <see cref="MachineWorkflowActions.Snapshots"/> answered it, instead of reading the row. When the start stored the first leaf as started (<see cref="MachineRunAdmissions.Of(MachineStep, MachineProgram, MachineBlockPolicy, MachineRunColumns)"/>), the first step runs that leaf without a commit before it.
    /// The snapshot may be out of date, because another activation drove the run meanwhile: the first commit is conditional on its revision and answers <see cref="MachineRunStep.Lost"/>, and the host activates the run again with <see cref="ActivateAsync(CancellationToken)"/>, which reads the row. Until that commit at most one leaf ran, one that may run again. An activation for any other reason reads the row.</summary>
    /// <exception cref="ArgumentException">The snapshot is of another run or of one that is not running.</exception>
    /// <exception cref="InvalidOperationException">The kernel was activated already.</exception>
    /// <exception cref="ObjectDisposedException">The kernel was disposed.</exception>
    public Task<MachineRunActivation> ActivateAsync(MachineRunSnapshot granted, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(granted);
        if (granted.Row.ExecutionId != executionId || granted.Row.State != MachineRunState.Running)
            throw new ArgumentException(
                $"The kernel of run {executionId} was handed run {granted.Row.ExecutionId} in state {granted.Row.State}. Hand it the snapshot of its own run as the grant answered it, or activate it without one.",
                nameof(granted));
        return ActivateFromAsync(granted, cancellationToken);
    }

    private async Task<MachineRunActivation> ActivateFromAsync(MachineRunSnapshot? granted, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(phase == Phase.Disposed, this);
            if (stepRunning || row is not null || phase != Phase.Fresh)
                throw new InvalidOperationException("A kernel is activated once. Create a kernel for the next activation of the run.");
            stepRunning = true;
            activating = true;
        }

        try
        {
            var activation = await ActivateCoreAsync(granted, cancellationToken).ConfigureAwait(false);
            return activation with { Failures = TakeFailures(), ReleasedRevision = releasedRevision };
        }
        finally
        {
            lock (gate)
            {
                if (activating)
                {
                    stepRunning = false;
                    activating = false;
                }
            }
        }
    }

    private async Task<MachineRunActivation> ActivateCoreAsync(MachineRunSnapshot? granted, CancellationToken cancellationToken)
    {
        var snapshot = granted ?? await services.Store.FindAsync(executionId, cancellationToken).ConfigureAwait(false);
        if (snapshot is null)
        {
            Close();
            await DisarmAsync(cancellationToken).ConfigureAwait(false);
            return new MachineRunActivation.Missing();
        }

        lock (gate)
        {
            row = snapshot.Row;
            imageBytes = snapshot.Image;
        }

        switch (snapshot.Row.State)
        {
            case MachineRunState.Finished:
                Close();
                await DisarmAsync(cancellationToken).ConfigureAwait(false);
                return new MachineRunActivation.Ended(snapshot.Row, false);
            case MachineRunState.Running or MachineRunState.Parked:
                return await LoadAsync(snapshot, granted is not null, cancellationToken).ConfigureAwait(false);
            default:
                Close();
                await DisarmAsync(cancellationToken).ConfigureAwait(false);
                return new MachineRunActivation.NotGranted(snapshot.Row);
        }
    }

    private async Task DisarmAsync(CancellationToken cancellationToken) =>
        await schedule.DisarmAsync(false, null, cancellationToken).ConfigureAwait(false);

    private async Task<MachineRunActivation> LoadAsync(MachineRunSnapshot snapshot, bool granted, CancellationToken cancellationToken)
    {
        if (snapshot.Row.WaitSequence == 0)
            schedule.AssumeNothingArmed();
        historyOptions = MachineRunOpenings.OptionsOf(snapshot.Row, services.Runner.Options.MaxRecordedSteps, services.Runner.Options.MaxPayloadValueBytes);
        cursor = CursorOf(snapshot.HistoryCursorJson, out var cursorRefusal);
        var refusal = await TryLoadImageAsync(snapshot, cancellationToken).ConfigureAwait(false) ?? cursorRefusal;
        if (refusal is not null)
            return await EndedByNameAsync(refusal, cancellationToken).ConfigureAwait(false);
        if (granted && MachineFirstLeaf.Withdrawn(program, policy, image!) is { } withdrawn)
        {
            image = withdrawn;
            firstLeafIsStored = true;
        }

        return await ArmActivatedAsync(cancellationToken).ConfigureAwait(false);
    }

    private static MachineHistoryCursor? CursorOf(string json, out MachineFailure? refusal)
    {
        try
        {
            refusal = null;
            return MachineHistoryCursor.FromJson(json);
        }
        catch (MachineHistoryException ex)
        {
            refusal = MachineRunEndings.Named(ex.Code, ex.Message);
            return null;
        }
    }

    private async Task<MachineFailure?> TryLoadImageAsync(MachineRunSnapshot snapshot, CancellationToken cancellationToken)
    {
        try
        {
            image = RunImageSerializer.Deserialize(snapshot.Image);
            var root = await services.Programs.RootForResumeAsync(image, cancellationToken).ConfigureAwait(false);
            program = await MachineLinker.LinkResumeAsync(root, cancellationToken).ConfigureAwait(false);
            RunImageValues.Verify(image, program);
            policy = services.Runner.PolicyFor(program);
            return null;
        }
        catch (RunImageException ex)
        {
            return MachineRunEndings.Named(ex.Code, ex.Message);
        }
        catch (MachineLinkException ex)
        {
            return MachineRunEndings.Named(ex.Code, ex.Message);
        }
        catch (MachineLoweringException ex)
        {
            return MachineRunEndings.Named(ex.Code, ex.Message);
        }
    }

    private async Task<MachineRunActivation> ArmActivatedAsync(CancellationToken cancellationToken)
    {
        var current = image!;
        var target = MachineRunTargets.Of(current);
        var now = Now();
        MachineAction action;
        try
        {
            action = MachineCore.Decide(program, policy, current, now);
        }
        catch (MachineStepException ex) when (MachineRunEndings.RefusesTheImage(ex))
        {
            return await EndedByNameAsync(MachineRunEndings.Named(ex.Code, ex.Message), cancellationToken).ConfigureAwait(false);
        }
        catch (RunImageException ex)
        {
            return await EndedByNameAsync(MachineRunEndings.Named(ex.Code, ex.Message), cancellationToken).ConfigureAwait(false);
        }

        var wake = WakeOf(action, target, now, true);
        await ArmCurrentAsync(target, wake, null, now, cancellationToken).ConfigureAwait(false);
        lock (gate)
        {
            MoveTo(Phase.Active);
            activating = false;
            stepRunning = false;
            if (row!.State == MachineRunState.Parked && action is Wait && !passNeeded)
                return new MachineRunActivation.Idle();
            chainActive = true;
            return new MachineRunActivation.Step();
        }
    }

    private async Task<MachineRunActivation> EndedByNameAsync(MachineFailure failure, CancellationToken cancellationToken)
    {
        var committed = await EndByNameAsync(failure, cancellationToken).ConfigureAwait(false);
        return committed.Kind switch
        {
            CommitKind.Committed => new MachineRunActivation.Ended(committed.Row!, Released),
            _ => new MachineRunActivation.Lost(committed.Row, Released),
        };
    }
}
