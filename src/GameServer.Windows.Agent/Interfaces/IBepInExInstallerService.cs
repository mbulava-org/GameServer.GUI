using GameServer.Windows.Agent.Models;

namespace GameServer.Windows.Agent.Interfaces;

public interface IBepInExInstallerService
{
    Task<BepInExInstallResult> InstallOrConfigureAsync(
        BepInExInstallRequest request,
        CancellationToken cancellationToken = default);

    Task<BepInExInstallResult> InstallFromArchiveStreamAsync(
        BepInExInstallRequest request,
        Stream archiveStream,
        CancellationToken cancellationToken = default);
}
