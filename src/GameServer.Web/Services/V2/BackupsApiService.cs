using System.Net.Http.Headers;
using GameServer.API.Client;
using GameServer.Web.Configurations;
using GameServer.Web.Models.V2;
using Microsoft.Extensions.Options;

namespace GameServer.Web.Services.V2;

public sealed class BackupsApiService(
    IHttpClientFactory httpClientFactory,
    IOptions<GameServerDockerApi> apiOptions,
    Services.Auth.JwtAuthenticationStateProvider? authStateProvider = null,
    IBackupsApi? backupsApi = null) : IBackupsApiService
{
    private async Task<IBackupsApi> ResolveClientAsync()
    {
        if (backupsApi is not null)
        {
            return backupsApi;
        }

        var client = httpClientFactory.CreateClient("GameServerApi");
        var baseUri = apiOptions.Value.BaseUri?.TrimEnd('/') ?? "http://localhost:5164";
        client.BaseAddress = new Uri(baseUri + "/");

        if (authStateProvider is not null)
        {
            var token = await authStateProvider.GetTokenAsync().ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(token))
            {
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
        }

        return new BackupsApi(client);
    }

    public async Task<GameServerBackup> CreateBackupAsync(
        string serverId,
        CreateBackupRequest request,
        CancellationToken cancellationToken = default)
    {
        var api = await ResolveClientAsync().ConfigureAwait(false);
        var dto = await api.CreateAsync(
            serverId,
            new CreateBackupRequestDto
            {
                VolumePath = request.VolumePath,
                SubPath = request.SubPath,
                IsSharedWithGroups = request.IsSharedWithGroups
            },
            cancellationToken).ConfigureAwait(false);

        return MapToModel(dto);
    }

    public async Task<IReadOnlyList<GameServerBackup>> GetBackupsAsync(
        string? serverId = null,
        CancellationToken cancellationToken = default)
    {
        var api = await ResolveClientAsync().ConfigureAwait(false);
        var items = await api.GetAllAsync(serverId ?? string.Empty, cancellationToken).ConfigureAwait(false);
        return items?.Select(MapToModel).ToList() ?? [];
    }

    public async Task<GameServerBackup?> GetBackupByIdAsync(
        string backupId,
        CancellationToken cancellationToken = default)
    {
        var api = await ResolveClientAsync().ConfigureAwait(false);
        var id = ParseBackupId(backupId);
        try
        {
            var dto = await api.GetByIdAsync(id, cancellationToken).ConfigureAwait(false);
            return dto is null ? null : MapToModel(dto);
        }
        catch (BackupsApiException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    public async Task<byte[]> DownloadBackupAsync(
        string backupId,
        CancellationToken cancellationToken = default)
    {
        var api = await ResolveClientAsync().ConfigureAwait(false);
        return await api.DownloadBytesAsync(ParseBackupId(backupId), cancellationToken).ConfigureAwait(false);
    }

    public async Task<GameServerBackup> ExtendBackupAsync(
        string backupId,
        ExtendBackupRequest request,
        CancellationToken cancellationToken = default)
    {
        var api = await ResolveClientAsync().ConfigureAwait(false);
        var dto = await api.ExtendAsync(
            ParseBackupId(backupId),
            new ExtendBackupRequestDto { AdditionalDays = request.AdditionalDays },
            cancellationToken).ConfigureAwait(false);

        return MapToModel(dto);
    }

    public async Task<GameServerBackup> UpdateSharingAsync(
        string backupId,
        UpdateBackupSharingRequest request,
        CancellationToken cancellationToken = default)
    {
        var api = await ResolveClientAsync().ConfigureAwait(false);
        var dto = await api.UpdateSharingAsync(
            ParseBackupId(backupId),
            new UpdateBackupSharingRequestDto { IsSharedWithGroups = request.IsSharedWithGroups },
            cancellationToken).ConfigureAwait(false);

        return MapToModel(dto);
    }

    public async Task DeleteBackupAsync(
        string backupId,
        CancellationToken cancellationToken = default)
    {
        var api = await ResolveClientAsync().ConfigureAwait(false);
        await api.DeleteAsync(ParseBackupId(backupId), cancellationToken).ConfigureAwait(false);
    }

    private static int ParseBackupId(string backupId)
    {
        if (!int.TryParse(backupId, out var id))
        {
            throw new ArgumentException($"Invalid backup ID '{backupId}'.", nameof(backupId));
        }

        return id;
    }

    private static GameServerBackup MapToModel(GameServerBackupDto dto)
    {
        return new GameServerBackup
        {
            Id = dto.Id,
            BackupId = dto.BackupId ?? dto.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ServerId = dto.ServerId ?? string.Empty,
            ServerName = dto.ServerName ?? string.Empty,
            VolumePath = dto.VolumePath ?? string.Empty,
            SourceSubPath = dto.SourceSubPath,
            IsDirectory = dto.IsDirectory,
            FileName = dto.FileName ?? string.Empty,
            FileSizeBytes = dto.FileSizeBytes,
            CreatedByUserId = dto.CreatedByUserId,
            CreatedByUsername = dto.CreatedByUsername ?? string.Empty,
            CreatedAt = dto.CreatedAt.UtcDateTime,
            ExpiresAt = dto.ExpiresAt.UtcDateTime,
            ExtensionDaysAdded = dto.ExtensionDaysAdded,
            CanExtend = dto.CanExtend,
            IsSharedWithGroups = dto.IsSharedWithGroups,
            IsOwner = dto.IsOwner
        };
    }
}
