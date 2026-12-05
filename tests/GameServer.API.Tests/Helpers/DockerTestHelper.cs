using DotNet.Testcontainers.Builders;
using Testcontainers.MySql;

namespace GameServer.API.Tests.Helpers;

/// <summary>
/// Shared helper for Testcontainers-backed tests so they run normally whenever Docker
/// is available (e.g. CI or local Docker Desktop) and skip cleanly when Docker is not running.
/// </summary>
internal static class DockerTestHelper
{
    private static readonly SemaphoreSlim ProbeLock = new(1, 1);
    private static bool _probed;
    private static string? _unavailableReason;

    public static async Task<(MySqlContainer? Container, string? SkipReason)> TryStartMySqlContainerAsync(
        string databaseName,
        string username,
        string password,
        CancellationToken cancellationToken = default)
    {
        MySqlContainer? container;

        await ProbeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_probed && _unavailableReason is not null)
            {
                return (null, _unavailableReason);
            }

            try
            {
                container = new MySqlBuilder("mysql:8.4")
                    .WithDatabase(databaseName)
                    .WithUsername(username)
                    .WithPassword(password)
                    .Build();

                _probed = true;
            }
            catch (DockerUnavailableException ex)
            {
                _probed = true;
                _unavailableReason = $"Docker is unavailable locally; skipping MySQL container test. ({ex.Message})";
                return (null, _unavailableReason);
            }
        }
        finally
        {
            ProbeLock.Release();
        }

        try
        {
            await container.StartAsync(cancellationToken).ConfigureAwait(false);
            return (container, null);
        }
        catch (DockerUnavailableException ex)
        {
            _unavailableReason = $"Docker is unavailable locally; skipping MySQL container test. ({ex.Message})";
            await container.DisposeAsync().ConfigureAwait(false);
            return (null, _unavailableReason);
        }
    }
}
