namespace GameServer.Windows.Agent.Models;

public sealed class BepInExInstallRequest
{
    public string? ServerId { get; set; }
    public string? InstallDirectory { get; set; }
    public bool Enabled { get; set; } = true;
    public string? DownloadUrl { get; set; }
    public bool ForceReinstall { get; set; }
}

public sealed class BepInExInstallResult
{
    public bool Success { get; set; }
    public bool Installed { get; set; }
    public bool SkippedDownload { get; set; }
    public bool Enabled { get; set; }
    public string InstallDirectory { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
}
