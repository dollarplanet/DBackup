namespace BackupManager.Domain;

public static class RunStateMachine
{
    private static readonly Dictionary<RunStatus, RunStatus[]> Allowed = new()
    {
        [RunStatus.Queued] = [RunStatus.Running, RunStatus.Cancelled],
        [RunStatus.Running] = [RunStatus.Succeeded, RunStatus.Failed, RunStatus.Cancelled],
        [RunStatus.Succeeded] = [],
        [RunStatus.Failed] = [],
        [RunStatus.Cancelled] = []
    };

    public static bool CanTransition(RunStatus from, RunStatus to)
        => Allowed.TryGetValue(from, out var targets) && targets.Contains(to);

    public static bool IsActive(RunStatus status) => status is RunStatus.Queued or RunStatus.Running;

    public static bool IsTerminal(RunStatus status) => status is RunStatus.Succeeded or RunStatus.Failed or RunStatus.Cancelled;

    public static void Transition(BackupRun run, RunStatus to)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (!CanTransition(run.Status, to))
        {
            throw new InvalidOperationException($"Transisi status run tidak valid: {run.Status} -> {to}.");
        }

        run.Status = to;
    }
}
