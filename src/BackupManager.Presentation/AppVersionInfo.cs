namespace BackupManager.Presentation;

public sealed record AppVersionInfo(string Version)
{
    public string Display => $"v{Version}";
}
