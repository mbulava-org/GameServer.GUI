using Docker.DotNet;
using GameServer.Docker.Agent.Controllers;
using GameServer.Docker.Agent.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;

namespace GameServer.Docker.Agent.Tests.Controllers;

public sealed class HostFilesControllerTests : IDisposable
{
    private readonly Mock<IDockerClient> _mockDockerClient;
    private readonly Mock<ILogger<HostFilesController>> _mockLogger;
    private readonly string _tempDir;

    public HostFilesControllerTests()
    {
        _mockDockerClient = new Mock<IDockerClient>();
        _mockLogger = new Mock<ILogger<HostFilesController>>();
        _tempDir = Path.Combine(Path.GetTempPath(), "gs-hostfiles-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Best effort cleanup
        }
    }

    private HostFilesController CreateController()
    {
        return new HostFilesController(_mockDockerClient.Object, _mockLogger.Object);
    }

    [Fact]
    public async Task EnsureDirectory_WhenPathEmpty_ReturnsBadRequest()
    {
        var controller = CreateController();
        var result = await controller.EnsureDirectory(new EnsureHostDirectoryRequest { Path = "" }, CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task EnsureDirectory_WhenPathValid_CreatesDirectoryAndReturnsOk()
    {
        var controller = CreateController();
        var targetPath = Path.Combine(_tempDir, "subfolder", "nested");

        var result = await controller.EnsureDirectory(new EnsureHostDirectoryRequest { Path = targetPath }, CancellationToken.None);

        Assert.IsType<OkResult>(result);
        Assert.True(Directory.Exists(targetPath));
    }

    [Fact]
    public async Task EnsureFile_WhenPathEmpty_ReturnsBadRequest()
    {
        var controller = CreateController();
        var result = await controller.EnsureFile(new EnsureHostFileRequest
        {
            HostTargetPath = "",
            ContainerFilePath = "/data/server.properties"
        }, CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task EnsureFile_WhenExistingFile_PreservesContentAndReturnsOk()
    {
        var controller = CreateController();
        var targetFile = Path.Combine(_tempDir, "existing.txt");
        await File.WriteAllTextAsync(targetFile, "original content");

        var result = await controller.EnsureFile(new EnsureHostFileRequest
        {
            HostTargetPath = targetFile,
            ContainerFilePath = "/data/existing.txt",
            ImageReference = null
        }, CancellationToken.None);

        Assert.IsType<OkResult>(result);
        var content = await File.ReadAllTextAsync(targetFile);
        Assert.Equal("original content", content);
    }

    [Fact]
    public async Task EnsureFile_WhenFileDoesNotExistAndNoImage_CreatesPlaceholderFile()
    {
        var controller = CreateController();
        var targetFile = Path.Combine(_tempDir, "nested", "placeholder.txt");

        var result = await controller.EnsureFile(new EnsureHostFileRequest
        {
            HostTargetPath = targetFile,
            ContainerFilePath = "/data/placeholder.txt",
            ImageReference = null
        }, CancellationToken.None);

        Assert.IsType<OkResult>(result);
        Assert.True(File.Exists(targetFile));
        var content = await File.ReadAllBytesAsync(targetFile);
        Assert.Empty(content);
    }

    [Fact]
    public void ListFiles_WhenPathEmpty_ReturnsBadRequest()
    {
        var controller = CreateController();
        var result = controller.ListFiles("");

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public void ListFiles_WhenDirectoryDoesNotExist_ReturnsNotFound()
    {
        var controller = CreateController();
        var nonExistent = Path.Combine(_tempDir, "missing-dir");

        var result = controller.ListFiles(nonExistent);

        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public async Task ListFiles_WhenDirectoryExists_ReturnsFilesAndFolders()
    {
        var controller = CreateController();
        Directory.CreateDirectory(Path.Combine(_tempDir, "sub"));
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "file1.json"), "{}");

        var result = controller.ListFiles(_tempDir);

        var okResult = Assert.IsType<OkObjectResult>(result);
        var items = Assert.IsAssignableFrom<List<ContainerFileItemResponse>>(okResult.Value);
        Assert.Contains(items, i => i.Name == "sub" && i.IsDirectory);
        Assert.Contains(items, i => i.Name == "file1.json" && !i.IsDirectory);
    }

    [Fact]
    public async Task GetFileContent_WhenFileExists_ReturnsFileStreamResult()
    {
        var controller = CreateController();
        var filePath = Path.Combine(_tempDir, "hello.txt");
        await File.WriteAllTextAsync(filePath, "world");

        var result = controller.GetFileContent(filePath);

        var fileResult = Assert.IsType<FileStreamResult>(result);
        Assert.Equal("application/octet-stream", fileResult.ContentType);
        Assert.Equal("hello.txt", fileResult.FileDownloadName);
        fileResult.FileStream.Dispose();
    }

    [Fact]
    public void GetFileContent_WhenFileDoesNotExist_ReturnsNotFound()
    {
        var controller = CreateController();
        var missingFile = Path.Combine(_tempDir, "nonexistent.txt");

        var result = controller.GetFileContent(missingFile);

        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public async Task SaveFileContent_SavesTextContent()
    {
        var controller = CreateController();
        var filePath = Path.Combine(_tempDir, "saved.txt");

        var result = await controller.SaveFileContent(
            filePath,
            new SaveFileRequest { Content = "new text content" },
            CancellationToken.None);

        Assert.IsType<OkResult>(result);
        Assert.True(File.Exists(filePath));
        var content = await File.ReadAllTextAsync(filePath);
        Assert.Equal("new text content", content);
    }

    [Fact]
    public void CreateDirectory_CreatesDirectory()
    {
        var controller = CreateController();
        var dirPath = Path.Combine(_tempDir, "new-directory");

        var result = controller.CreateDirectory(dirPath);

        Assert.IsType<OkResult>(result);
        Assert.True(Directory.Exists(dirPath));
    }

    [Fact]
    public void DeleteFile_DeletesFileOrDirectory()
    {
        var controller = CreateController();
        var filePath = Path.Combine(_tempDir, "delete-me.txt");
        File.WriteAllText(filePath, "bye");

        var result = controller.DeleteFile(filePath);

        Assert.IsType<OkResult>(result);
        Assert.False(File.Exists(filePath));
    }
}
