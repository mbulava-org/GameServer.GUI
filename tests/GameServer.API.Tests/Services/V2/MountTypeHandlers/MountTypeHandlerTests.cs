using GameServer.API.Interfaces;
using GameServer.API.Models;
using GameServer.API.Models.V2;
using GameServer.API.Services.V2.MountTypeHandlers;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace GameServer.API.Tests.Services.V2.MountTypeHandlers;

public class VolumeMountTypeHandlerTests
{
    private static VolumeMountTypeHandler CreateHandler()
        => new(NullLogger<VolumeMountTypeHandler>.Instance);

    private static VolumeProvisioningSpec CreateSpec(MountTypeConfig config, string volumeName = "minecraft_srv1_data")
        => new()
        {
            MountType = "volume",
            VolumeName = volumeName,
            ContainerPath = "/data",
            SourceToken = "data",
            ServerId = "srv1",
            GameTypeKey = "minecraft",
            Config = config
        };

    [Fact]
    public async Task PrepareAsync_ShouldBeNoOp()
    {
        var handler = CreateHandler();
        var spec = CreateSpec(new MountTypeConfig { Key = "volume", DisplayName = "volume" });

        await handler.PrepareAsync(spec);
    }

    [Fact]
    public void BuildDriverOptions_ShouldReturnNull_WhenNoDriverOptionsConfigured()
    {
        var handler = CreateHandler();
        var spec = CreateSpec(new MountTypeConfig { Key = "volume", DisplayName = "volume" });

        Assert.Null(handler.BuildDriverOptions(spec));
    }

    [Fact]
    public void BuildDriverOptions_ShouldSubstituteTokens()
    {
        var handler = CreateHandler();
        var config = new MountTypeConfig
        {
            Key = "volume",
            DisplayName = "volume",
            Options = new Dictionary<string, string>
            {
                ["DriverOptionsJson"] = "{\"type\":\"nfs\",\"device\":\":/exported/{Target}\"}"
            }
        };
        var spec = CreateSpec(config, volumeName: "minecraft_srv1_data");

        var json = handler.BuildDriverOptions(spec);

        Assert.NotNull(json);
        var options = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(json!);
        Assert.Equal(":/exported/minecraft_srv1_data", options!["device"]);
    }

    [Fact]
    public void BuildMount_ShouldHonorSourceTargetAndReadOnly()
    {
        var handler = CreateHandler();
        var volume = new GameServerVolume
        {
            MountType = "volume",
            VolumeName = "minecraft_srv1_data",
            ContainerPath = "/data",
            ReadOnly = true
        };

        var mount = handler.BuildMount(volume);

        Assert.Equal("volume", mount.Type);
        Assert.Equal("minecraft_srv1_data", mount.Source);
        Assert.Equal("/data", mount.Target);
        Assert.True(mount.ReadOnly);
        Assert.Null(mount.VolumeOptions);
    }

    [Fact]
    public void BuildMount_ShouldApplyDriverOptionsWhenPresent()
    {
        var handler = CreateHandler();
        var volume = new GameServerVolume
        {
            MountType = "volume",
            VolumeName = "minecraft_srv1_data",
            ContainerPath = "/data",
            DriverOptionsJson = "{\"type\":\"nfs\",\"device\":\":/exported\"}"
        };

        var mount = handler.BuildMount(volume);

        Assert.NotNull(mount.VolumeOptions?.DriverConfig?.Options);
        Assert.Equal("local", mount.VolumeOptions!.DriverConfig!.Name);
        Assert.Equal("nfs", mount.VolumeOptions.DriverConfig.Options!["type"]);
    }
}

public class NfsMountTypeHandlerTests
{
    private static NfsMountTypeHandler CreateHandler()
        => new(NullLogger<NfsMountTypeHandler>.Instance);

    private static VolumeProvisioningSpec CreateSpec(string localRoot, bool ensure)
        => new()
        {
            MountType = "nfs",
            VolumeName = "minecraft_srv1_data-worlds",
            ContainerPath = "/data/worlds",
            SourceToken = "data-worlds",
            ServerId = "srv1",
            GameTypeKey = "minecraft",
            EnsureNfsPathExists = ensure,
            Config = new MountTypeConfig
            {
                Key = "nfs",
                DisplayName = "nfs",
                Options = new Dictionary<string, string>
                {
                    ["NfsOptions"] = "addr=host.docker.internal,rw",
                    ["NfsRoot"] = "/exported/path",
                    ["DevicePathFormat"] = "{gameTypeKey}/{serverId}/{Source}",
                    ["LocalPath"] = localRoot
                }
            }
        };

    [Fact]
    public async Task PrepareAsync_ShouldCreateTargetDirectory_WhenEnsureRequested()
    {
        var localRoot = Path.Combine(Path.GetTempPath(), "nfs-handler-tests", Guid.NewGuid().ToString("N"));
        var expectedPath = $"{localRoot.Replace('\\', '/').TrimEnd('/')}/minecraft/srv1/data-worlds";
        var handler = CreateHandler();
        var spec = CreateSpec(localRoot, ensure: true);

        try
        {
            await handler.PrepareAsync(spec);

            Assert.True(Directory.Exists(expectedPath));
        }
        finally
        {
            if (Directory.Exists(localRoot))
            {
                Directory.Delete(localRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task PrepareAsync_ShouldSkip_WhenEnsureNotRequested()
    {
        var localRoot = Path.Combine(Path.GetTempPath(), "nfs-handler-tests", Guid.NewGuid().ToString("N"));
        var handler = CreateHandler();
        var spec = CreateSpec(localRoot, ensure: false);

        await handler.PrepareAsync(spec);

        Assert.False(Directory.Exists(localRoot));
    }

    [Fact]
    public void BuildDriverOptions_ShouldProduceNfsDeviceFromMountType()
    {
        var handler = CreateHandler();
        var spec = CreateSpec("/data/nfs", ensure: true);

        var json = handler.BuildDriverOptions(spec);

        Assert.NotNull(json);
        var options = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(json!);
        Assert.Equal("nfs", options!["type"]);
        Assert.Equal("addr=host.docker.internal,rw", options["o"]);
        Assert.Equal(":/exported/path/minecraft/srv1/data-worlds", options["device"]);
    }

    [Fact]
    public void BuildMount_ShouldProduceNfsMount()
    {
        var handler = CreateHandler();
        var volume = new GameServerVolume
        {
            MountType = "nfs",
            VolumeName = "minecraft_srv1_data-worlds",
            ContainerPath = "/data/worlds",
            ReadOnly = false,
            DriverOptionsJson = "{\"type\":\"nfs\",\"device\":\":/exported\"}"
        };

        var mount = handler.BuildMount(volume);

        Assert.Equal("volume", mount.Type);
        Assert.Equal("/data/worlds", mount.Target);
        Assert.Equal("minecraft_srv1_data-worlds", mount.Source);
        Assert.NotNull(mount.VolumeOptions?.DriverConfig?.Options);
        Assert.Equal("nfs", mount.VolumeOptions!.DriverConfig!.Options!["type"]);
    }
}

public class GlusterFsMountTypeHandlerTests
{
    private readonly Mock<INodeAgentDiscovery> _mockNodeAgentDiscovery;
    private readonly Mock<IHttpClientFactory> _mockHttpClientFactory;

    public GlusterFsMountTypeHandlerTests()
    {
        _mockNodeAgentDiscovery = new Mock<INodeAgentDiscovery>();
        _mockHttpClientFactory = new Mock<IHttpClientFactory>();
    }

    private GlusterFsMountTypeHandler CreateHandler()
        => new(
            _mockNodeAgentDiscovery.Object,
            _mockHttpClientFactory.Object,
            NullLogger<GlusterFsMountTypeHandler>.Instance);

    private static VolumeProvisioningSpec CreateSpec(
        string containerPath = "/data",
        bool isFileBind = false,
        string? basePath = null,
        string? group = null,
        string? nodeLabel = null)
    {
        var options = new Dictionary<string, string>();
        if (!string.IsNullOrWhiteSpace(basePath))
        {
            options["BasePath"] = basePath;
        }
        if (!string.IsNullOrWhiteSpace(group))
        {
            options["Group"] = group;
        }
        if (!string.IsNullOrWhiteSpace(nodeLabel))
        {
            options["NodeLabel"] = nodeLabel;
        }

        return new VolumeProvisioningSpec
        {
            MountType = "glusterfs",
            VolumeName = "/gluster/gv0/gameservers/minecraft/srv1/folders/data",
            ContainerPath = containerPath,
            SourceToken = "data",
            ServerId = "srv1",
            GameTypeKey = "minecraft",
            TargetType = isFileBind ? "File" : "Folder",
            Config = new MountTypeConfig
            {
                Key = "glusterfs",
                DisplayName = "GlusterFS",
                Options = options
            }
        };
    }

    [Fact]
    public void ResolveHostPath_ShouldRouteFolderMountToFoldersSubdirectory()
    {
        var spec = CreateSpec(containerPath: "/data/worlds", isFileBind: false);

        var hostPath = GlusterFsMountTypeHandler.ResolveHostPath(spec);

        Assert.Equal("/gluster/gv0/gameservers/minecraft/srv1/folders/data-worlds", hostPath);
    }

    [Fact]
    public void ResolveHostPath_ShouldRouteFileBindToFilesSubdirectory()
    {
        var spec = CreateSpec(containerPath: "/data/server.properties", isFileBind: true);

        var hostPath = GlusterFsMountTypeHandler.ResolveHostPath(spec);

        Assert.Equal("/gluster/gv0/gameservers/minecraft/srv1/files/data/server.properties", hostPath);
    }

    [Fact]
    public void ResolveHostPath_ShouldHonorCustomBasePath()
    {
        var spec = CreateSpec(containerPath: "/config", isFileBind: false, basePath: "/mnt/storage/gv1");

        var hostPath = GlusterFsMountTypeHandler.ResolveHostPath(spec);

        Assert.Equal("/mnt/storage/gv1/gameservers/minecraft/srv1/folders/config", hostPath);
    }

    [Fact]
    public void BuildDriverOptions_ShouldSerializeExpectedMetadata()
    {
        var handler = CreateHandler();
        var spec = CreateSpec(containerPath: "/data/server.properties", isFileBind: true, group: "Group2", nodeLabel: "custom_gluster");

        var json = handler.BuildDriverOptions(spec);

        Assert.NotNull(json);
        var options = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(json!);
        Assert.Equal("Group2", options!["group"]);
        Assert.Equal("custom_gluster", options["nodeLabel"]);
        Assert.Equal("File", options["targetType"]);
        Assert.Equal("/data/server.properties", options["containerPath"]);
        Assert.Equal("/gluster/gv0/gameservers/minecraft/srv1/files/data/server.properties", options["hostPath"]);
    }

    [Fact]
    public void BuildMount_ShouldProduceBindMountWithRPrivatePropagation()
    {
        var handler = CreateHandler();
        var volume = new GameServerVolume
        {
            MountType = "glusterfs",
            VolumeName = "/gluster/gv0/gameservers/minecraft/srv1/folders/data",
            ContainerPath = "/data",
            ReadOnly = true,
            DriverOptionsJson = "{\"hostPath\":\"/gluster/gv0/gameservers/minecraft/srv1/folders/data\"}"
        };

        var mount = handler.BuildMount(volume);

        Assert.Equal("bind", mount.Type);
        Assert.Equal("/gluster/gv0/gameservers/minecraft/srv1/folders/data", mount.Source);
        Assert.Equal("/data", mount.Target);
        Assert.True(mount.ReadOnly);
        Assert.NotNull(mount.BindOptions);
        Assert.Equal("rprivate", mount.BindOptions.Propagation);
    }

    [Fact]
    public async Task PrepareAsync_WhenNoAgent_ExecutesLocalFallback()
    {
        var localTemp = Path.Combine(Path.GetTempPath(), "glusterfs-tests-" + Guid.NewGuid().ToString("N"));
        var handler = CreateHandler();
        _mockNodeAgentDiscovery
            .Setup(d => d.GetAgentForNodeLabelAsync(It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync((NodeAgentEndpoint?)null);

        var spec = CreateSpec(containerPath: "/data/settings.json", isFileBind: true, basePath: localTemp);

        try
        {
            await handler.PrepareAsync(spec);

            var expectedFile = GlusterFsMountTypeHandler.ResolveHostPath(spec);
            Assert.True(File.Exists(expectedFile));
        }
        finally
        {
            if (Directory.Exists(localTemp))
            {
                Directory.Delete(localTemp, recursive: true);
            }
        }
    }

    [Fact]
    public async Task PrepareAsync_WhenAgentReturnsError_ThrowsInvalidOperationException()
    {
        var handler = CreateHandler();
        _mockNodeAgentDiscovery
            .Setup(d => d.GetAgentForNodeLabelAsync("glusterfs", "Group1"))
            .ReturnsAsync(new NodeAgentEndpoint
            {
                NodeId = "node-1",
                NodeName = "worker-1",
                InternalUrl = "http://agent-1:8080"
            });

        var testHandler = new TestDelegatingHandler(req => new HttpResponseMessage
        {
            StatusCode = System.Net.HttpStatusCode.InternalServerError,
            Content = new StringContent("{\"error\":\"Directory '/gluster/gv0/test' is not writable\"}")
        });

        _mockHttpClientFactory
            .Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(new HttpClient(testHandler));

        var spec = CreateSpec(containerPath: "/data", isFileBind: false);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => handler.PrepareAsync(spec));
        Assert.Contains("GlusterFS provisioning failed", ex.Message);
        Assert.Contains("not writable", ex.Message);
    }

    [Fact]
    public async Task PrepareAsync_WhenAgentReturnsSuccess_CompletesSuccessfully()
    {
        var handler = CreateHandler();
        _mockNodeAgentDiscovery
            .Setup(d => d.GetAgentForNodeLabelAsync("glusterfs", "Group1"))
            .ReturnsAsync(new NodeAgentEndpoint
            {
                NodeId = "node-1",
                NodeName = "worker-1",
                InternalUrl = "http://agent-1:8080"
            });

        var testHandler = new TestDelegatingHandler(req => new HttpResponseMessage
        {
            StatusCode = System.Net.HttpStatusCode.OK
        });

        _mockHttpClientFactory
            .Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(new HttpClient(testHandler));

        var spec = CreateSpec(containerPath: "/data", isFileBind: false);

        await handler.PrepareAsync(spec);
    }

    private sealed class TestDelegatingHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }
}
