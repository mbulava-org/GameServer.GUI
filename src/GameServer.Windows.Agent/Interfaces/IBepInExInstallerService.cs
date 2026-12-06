using GameServer.Windows.Agent.Models;

namespace GameServer.Windows.Agent.Interfaces;

public interface IBepInExInstallerService
{
    Task<BepInExInstallResult> InstallOrConfigureAsync(
        BepInExInstallRequest request,
        CancellationToken cancellationToken = default);
}
