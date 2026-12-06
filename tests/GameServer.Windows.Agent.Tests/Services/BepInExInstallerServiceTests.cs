using System.IO.Compression;
using System.Net;
using GameServer.Windows.Agent.Configurations;
using GameServer.Windows.Agent.Models;
using GameServer.Windows.Agent.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Moq.Protected;

namespace GameServer.Windows.Agent.Tests.Services;

public sealed class BepInExInstallerServiceTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _instancesDir;

    public BepInExInstallerServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"bepinex-tests-{Guid.NewGuid():N}");
        _instancesDir = Path.Combine(_tempRoot, "instances");
        Directory.CreateDirectory(_instancesDir);
    }

    [Fact]
    public async Task InstallOrConfigureAsync_FlatZip_DownloadsExtractsCachesAndTogglesDoorstop()
    {
        var zipBytes = CreateZipBytes(new Dictionary<string, string>
        {
            ["winhttp.dll"] = "loader-v1",
            ["doorstop_config.ini"] = "[General]\nenabled = false\ntarget_assembly = BepInEx\\core\\BepInEx.Unity.IL2CPP.dll\n",
            ["BepInEx/core/BepInEx.Unity.IL2CPP.dll"] = "core-v1"
        });

        int downloadCount = 0;
        var service = CreateService(_ =>
        {
            downloadCount++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) };
        });

        var request = new BepInExInstallRequest
        {
            ServerId = "aska-01",
            Enabled = true,
            DownloadUrl = "https://example.test/BepInEx-Unity.IL2CPP-win-x64-6.0.0-pre.2.zip"
        };

        var first = await service.InstallOrConfigureAsync(request);
        var second = await service.InstallOrConfigureAsync(request);

        var serverDir = Path.Combine(_instancesDir, "aska-01");
        Assert.True(first.Success);
        Assert.True(first.Installed);
        Assert.False(first.SkippedDownload);
        Assert.True(second.Success);
        Assert.True(second.SkippedDownload);
        Assert.Equal(1, downloadCount);

        Assert.True(File.Exists(Path.Combine(serverDir, "winhttp.dll")));
        Assert.True(File.Exists(Path.Combine(serverDir, "BepInEx", "core", "BepInEx.Unity.IL2CPP.dll")));
        Assert.True(Directory.Exists(Path.Combine(serverDir, "BepInEx", "plugins")));
        Assert.True(Directory.Exists(Path.Combine(serverDir, "BepInEx", "config")));

        var doorstopEnabled = await File.ReadAllTextAsync(Path.Combine(serverDir, "doorstop_config.ini"));
        Assert.Contains("enabled = true", doorstopEnabled);

        // Toggle off without deleting installed files
        var disabled = await service.InstallOrConfigureAsync(new BepInExInstallRequest
        {
            ServerId = "aska-01",
            Enabled = false
        });

        Assert.True(disabled.Success);
        Assert.False(disabled.Enabled);
        var doorstopDisabled = await File.ReadAllTextAsync(Path.Combine(serverDir, "doorstop_config.ini"));
        Assert.Contains("enabled = false", doorstopDisabled);
    }

    [Fact]
    public async Task InstallOrConfigureAsync_NestedBepInExPackZip_UnwrapsAndPreservesExistingPlugins()
    {
        var serverDir = Path.Combine(_instancesDir, "aska-02");
        Directory.CreateDirectory(Path.Combine(serverDir, "BepInEx", "plugins"));
        Directory.CreateDirectory(Path.Combine(serverDir, "BepInEx", "config"));
        await File.WriteAllTextAsync(Path.Combine(serverDir, "BepInEx", "plugins", "CustomMod.dll"), "user-mod-bytes");
        await File.WriteAllTextAsync(Path.Combine(serverDir, "BepInEx", "config", "BepInEx.cfg"), "user-config-content");

        var zipBytes = CreateZipBytes(new Dictionary<string, string>
        {
            ["manifest.json"] = "{\"name\":\"BepInExPack_IL2CPP\"}",
            ["BepInExPack/winhttp.dll"] = "loader-v2",
            ["BepInExPack/doorstop_config.ini"] = "[General]\nenabled = true\n",
            ["BepInExPack/BepInEx/core/BepInEx.Unity.IL2CPP.dll"] = "core-v2",
            ["BepInExPack/BepInEx/config/BepInEx.cfg"] = "default-config-should-not-overwrite",
            ["BepInExPack/BepInEx/plugins/CustomMod.dll"] = "should-not-overwrite"
        });

        var service = CreateService(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) });

        var result = await service.InstallOrConfigureAsync(new BepInExInstallRequest
        {
            ServerId = "aska-02",
            Enabled = true,
            DownloadUrl = "https://example.test/BepInExPack_IL2CPP.zip"
        });

        Assert.True(result.Success);
        Assert.True(File.Exists(Path.Combine(serverDir, "winhttp.dll")));
        Assert.False(Directory.Exists(Path.Combine(serverDir, "BepInExPack")));
        Assert.Equal("core-v2", await File.ReadAllTextAsync(Path.Combine(serverDir, "BepInEx", "core", "BepInEx.Unity.IL2CPP.dll")));
        Assert.Equal("user-mod-bytes", await File.ReadAllTextAsync(Path.Combine(serverDir, "BepInEx", "plugins", "CustomMod.dll")));
        Assert.Equal("user-config-content", await File.ReadAllTextAsync(Path.Combine(serverDir, "BepInEx", "config", "BepInEx.cfg")));
    }

    [Fact]
    public async Task InstallOrConfigureAsync_ZipSlipEntry_ThrowsInvalidOperationException()
    {
        var zipBytes = CreateZipBytes(new Dictionary<string, string>
        {
            ["../../escape.dll"] = "evil"
        });

        var service = CreateService(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) });

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.InstallOrConfigureAsync(new BepInExInstallRequest
        {
            ServerId = "aska-03",
            Enabled = true,
            DownloadUrl = "https://example.test/bad.zip"
        }));
    }

    [Fact]
    public async Task InstallFromArchiveStreamAsync_ExtractsAndCachesBySourceKey()
    {
        var zipBytes = CreateZipBytes(new Dictionary<string, string>
        {
            ["BepInExPack/winhttp.dll"] = "loader",
            ["BepInExPack/doorstop_config.ini"] = "[General]\nenabled = false\n",
            ["BepInExPack/BepInEx/core/BepInEx.Unity.IL2CPP.dll"] = "core"
        });

        var service = CreateService(_ => throw new InvalidOperationException("HTTP should not be called for uploaded archives"));
        var request = new BepInExInstallRequest
        {
            ServerId = "aska-upload-01",
            Enabled = true,
            DownloadUrl = "/api/v2/gametypes/assets/aska-window/aska-bepinex-windows.zip"
        };

        using var ms1 = new MemoryStream(zipBytes);
        var first = await service.InstallFromArchiveStreamAsync(request, ms1);

        using var ms2 = new MemoryStream(zipBytes);
        var second = await service.InstallFromArchiveStreamAsync(request, ms2);

        Assert.True(first.Success);
        Assert.False(first.SkippedDownload);
        Assert.True(second.Success);
        Assert.True(second.SkippedDownload);

        var serverDir = Path.Combine(_instancesDir, "aska-upload-01");
        Assert.True(File.Exists(Path.Combine(serverDir, "winhttp.dll")));
        Assert.Contains("enabled = true", await File.ReadAllTextAsync(Path.Combine(serverDir, "doorstop_config.ini")));
    }

    [Fact]
    public async Task InstallOrConfigureAsync_LocalZipPath_InstallsWithoutHttpDownload()
    {
        var localZipPath = Path.Combine(_tempRoot, "aska-bepinex-local.zip");
        await File.WriteAllBytesAsync(localZipPath, CreateZipBytes(new Dictionary<string, string>
        {
            ["winhttp.dll"] = "local-loader",
            ["doorstop_config.ini"] = "[General]\nenabled = true\n",
            ["BepInEx/core/BepInEx.Unity.IL2CPP.dll"] = "local-core"
        }));

        var service = CreateService(_ => throw new InvalidOperationException("HTTP should not be called for local zip paths"));
        var result = await service.InstallOrConfigureAsync(new BepInExInstallRequest
        {
            ServerId = "aska-local-01",
            Enabled = true,
            DownloadUrl = localZipPath
        });

        Assert.True(result.Success);
        Assert.True(result.Installed);
        Assert.True(File.Exists(Path.Combine(_instancesDir, "aska-local-01", "winhttp.dll")));
    }

    private BepInExInstallerService CreateService(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var handlerMock = new Mock<HttpMessageHandler>();
        handlerMock.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage req, CancellationToken _) => responder(req));

        var httpFactoryMock = new Mock<IHttpClientFactory>();
        httpFactoryMock.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(handlerMock.Object, disposeHandler: false));

        var options = Options.Create(new WindowsAgentOptions
        {
            Storage = new StorageOptions { BaseInstancesDirectory = _instancesDir }
        });

        return new BepInExInstallerService(httpFactoryMock.Object, NullLogger<BepInExInstallerService>.Instance, options);
    }

    private static byte[] CreateZipBytes(Dictionary<string, string> entries)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in entries)
            {
                var entry = archive.CreateEntry(path);
                using var writer = new StreamWriter(entry.Open());
                writer.Write(content);
            }
        }
        return ms.ToArray();
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup
        }
    }
}
