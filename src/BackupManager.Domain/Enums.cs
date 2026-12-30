namespace BackupManager.Domain;

public enum TriggerType
{
    Manual,
    Scheduled
}

public enum RunStatus
{
    Queued,
    Running,
    Succeeded,
    Failed,
    Cancelled
}

public enum ScheduleKind
{
    Daily,
    Weekly
}

public enum TlsMode
{
    Disabled,
    Preferred,
    Required
}
