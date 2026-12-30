namespace BackupManager.Domain;

public sealed class BackupRun
{
    public Guid Id { get; set; }
    public Guid ProfileId { get; set; }
    public TriggerType TriggerType { get; set; }
    public RunStatus Status { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? StartedAtUtc { get; set; }
    public DateTime? FinishedAtUtc { get; set; }
    public long? DurationMs { get; set; }
    public string? OutputPath { get; set; }
    public string? PartialPath { get; set; }
    public long OutputBytes { get; set; }
    public string? ErrorCode { get; set; }
    public string? SafeErrorMessage { get; set; }
    public string? ToolVersion { get; set; }
    public string TablesSnapshotJson { get; set; } = "[]";
}
