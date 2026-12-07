using Bunit;
using GameServer.Web.Components.Server;
using GameServer.Web.Models.V2;
using GameServer.Web.Services;
using GameServer.Web.Services.V2;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Radzen;
using Xunit;

namespace GameServer.Web.Tests.Components.Servers.V2;

public class ServerFileManagerTests : BunitContext
{
    private readonly Mock<IGameServerFilesApiService> _filesApiMock;
    private readonly Mock<IBackupsApiService> _backupsApiMock;

    public ServerFileManagerTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        _filesApiMock = new Mock<IGameServerFilesApiService>();
        _backupsApiMock = new Mock<IBackupsApiService>();

        Services.AddSingleton<NotificationService>();
        Services.AddSingleton<DialogService>();
        Services.AddScoped<IOperationDialogService, OperationDialogService>();
        Services.AddSingleton<IGameServerFilesApiService>(_filesApiMock.Object);
        Services.AddSingleton<IBackupsApiService>(_backupsApiMock.Object);
        Services.AddScoped<IUserTimeZoneService, UserTimeZoneService>();
    }

    [Fact]
    public void ServerFileManager_WhenNoVolumes_ShowsNoVolumesAlert()
    {
        var cut = Render<ServerFileManager>(parameters => parameters
            .Add(p => p.ServerId, "srv-1")
            .Add(p => p.Volumes, []));

        Assert.Contains("No storage volumes are configured", cut.Markup);
    }

    [Fact]
    public void ServerFileManager_WhenVolumesProvided_RendersVolumeSelectorAndFileList()
    {
        var volumes = new List<GameServerResolvedVolume>
        {
            new() { ContainerPath = "/data", Usage = "Game Data", VolumeName = "vol-data" }
        };

        _filesApiMock.Setup(api => api.ListFilesAsync("srv-1", "/data", "", It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedFileList
            {
                Items =
                [
                    new FileItem { Name = "server.properties", Path = "server.properties", Size = 512, IsDirectory = false, LastModified = DateTime.UtcNow }
                ],
                TotalCount = 1,
                Page = 1,
                PageSize = 250
            });

        var cut = Render<ServerFileManager>(parameters => parameters
            .Add(p => p.ServerId, "srv-1")
            .Add(p => p.Volumes, volumes));

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Storage Volume", cut.Markup);
            Assert.Contains("server.properties", cut.Markup);
        });
    }

    [Fact]
    public void ServerFileManager_WhenClickingDirectory_NavigatesToSubPathAndRendersBreadcrumb()
    {
        var volumes = new List<GameServerResolvedVolume>
        {
            new() { ContainerPath = "/data", Usage = "Game Data", VolumeName = "vol-data" }
        };

        _filesApiMock.Setup(api => api.ListFilesAsync("srv-1", "/data", "", It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedFileList
            {
                Items =
                [
                    new FileItem { Name = "plugins", Path = "plugins", IsDirectory = true, LastModified = DateTime.UtcNow }
                ],
                TotalCount = 1,
                Page = 1,
                PageSize = 250
            });

        _filesApiMock.Setup(api => api.ListFilesAsync("srv-1", "/data", "plugins", It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedFileList
            {
                Items =
                [
                    new FileItem { Name = "mod.jar", Path = "plugins/mod.jar", IsDirectory = false, Size = 1024, LastModified = DateTime.UtcNow }
                ],
                TotalCount = 1,
                Page = 1,
                PageSize = 250
            });

        var cut = Render<ServerFileManager>(parameters => parameters
            .Add(p => p.ServerId, "srv-1")
            .Add(p => p.Volumes, volumes));

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("plugins", cut.Markup);
        });

        var dirLink = cut.Find("a.fw-bold");
        dirLink.Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("mod.jar", cut.Markup);
            Assert.Contains("plugins", cut.Markup);
            _filesApiMock.Verify(api => api.ListFilesAsync("srv-1", "/data", "plugins", It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
        });
    }

    [Fact]
    public async Task ServerFileManager_ChunkedDropBatch_CreatesDirectoriesAcrossMultipleChunks()
    {
        var volumes = new List<GameServerResolvedVolume>
        {
            new() { ContainerPath = "/data", Usage = "Game Data", VolumeName = "vol-data" }
        };

        _filesApiMock.Setup(api => api.ListFilesAsync("srv-1", "/data", "", It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedFileList { Items = [], TotalCount = 0, Page = 1, PageSize = 250 });

        var cut = Render<ServerFileManager>(parameters => parameters
            .Add(p => p.ServerId, "srv-1")
            .Add(p => p.Volumes, volumes));

        await cut.InvokeAsync(async () =>
        {
            await cut.Instance.OnDropBatchStart(3);
            await cut.Instance.OnDropBatchChunk(
            [
                new ServerFileManager.DroppedItem { Name = "BepInEx", RelativePath = "BepInEx", IsDirectory = true },
                new ServerFileManager.DroppedItem { Name = "plugins", RelativePath = "BepInEx/plugins", IsDirectory = true }
            ]);
            await cut.Instance.OnDropBatchChunk(
            [
                new ServerFileManager.DroppedItem { Name = "config", RelativePath = "BepInEx/config", IsDirectory = true }
            ]);
            await cut.Instance.OnDropBatchComplete();
        });

        _filesApiMock.Verify(api => api.CreateDirectoryAsync("srv-1", "/data", "BepInEx", It.IsAny<CancellationToken>()), Times.Once);
        _filesApiMock.Verify(api => api.CreateDirectoryAsync("srv-1", "/data", "BepInEx/plugins", It.IsAny<CancellationToken>()), Times.Once);
        _filesApiMock.Verify(api => api.CreateDirectoryAsync("srv-1", "/data", "BepInEx/config", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ServerFileManager_DropBatchCancel_DiscardsPendingChunks()
    {
        var volumes = new List<GameServerResolvedVolume>
        {
            new() { ContainerPath = "/data", Usage = "Game Data", VolumeName = "vol-data" }
        };

        _filesApiMock.Setup(api => api.ListFilesAsync("srv-1", "/data", "", It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedFileList { Items = [], TotalCount = 0, Page = 1, PageSize = 250 });

        var cut = Render<ServerFileManager>(parameters => parameters
            .Add(p => p.ServerId, "srv-1")
            .Add(p => p.Volumes, volumes));

        await cut.InvokeAsync(async () =>
        {
            await cut.Instance.OnDropBatchStart(1);
            await cut.Instance.OnDropBatchChunk(
            [
                new ServerFileManager.DroppedItem { Name = "aborted", RelativePath = "aborted", IsDirectory = true }
            ]);
            await cut.Instance.OnDropBatchCancel();
            await cut.Instance.OnDropBatchComplete();
        });

        _filesApiMock.Verify(api => api.CreateDirectoryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ServerFileManager_OnDropPreparing_ShowsSpinnerAndStatusUntilCancelled()
    {
        var volumes = new List<GameServerResolvedVolume>
        {
            new() { ContainerPath = "/data", Usage = "Game Data", VolumeName = "vol-data" }
        };

        _filesApiMock.Setup(api => api.ListFilesAsync("srv-1", "/data", "", It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedFileList { Items = [], TotalCount = 0, Page = 1, PageSize = 250 });

        var cut = Render<ServerFileManager>(parameters => parameters
            .Add(p => p.ServerId, "srv-1")
            .Add(p => p.Volumes, volumes));

        await cut.InvokeAsync(() => cut.Instance.OnDropPreparing("Scanning dropped files..."));

        Assert.Contains("Scanning dropped files...", cut.Markup);
        Assert.Contains("file-manager-upload-panel", cut.Markup);

        await cut.InvokeAsync(() => cut.Instance.OnDropBatchCancel());

        Assert.DoesNotContain("Scanning dropped files...", cut.Markup);
        Assert.DoesNotContain("file-manager-upload-panel", cut.Markup);
    }
}
