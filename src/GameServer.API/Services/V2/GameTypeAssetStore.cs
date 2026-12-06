namespace GameServer.API.Services.V2;

/// <summary>
/// Resolves bundled GameType assets stored under <c>Assets/GameTypes/{gameTypeKey}/{fileName}</c>
/// within <c>GameServer.API</c> (copied to output and Docker publish directories).
/// </summary>
public static class GameTypeAssetStore
{
    public const string AssetRoutePrefix = "/api/v2/gametypes/assets/";

    public static bool TryParseAssetUri(string? urlOrPath, out string gameTypeKey, out string fileName)
    {
        gameTypeKey = string.Empty;
        fileName = string.Empty;

        if (string.IsNullOrWhiteSpace(urlOrPath))
        {
            return false;
        }

        var trimmed = urlOrPath.Trim();
        var pathPart = trimmed;

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var absoluteUri))
        {
            pathPart = absoluteUri.AbsolutePath;
        }
        else
        {
            var queryIdx = pathPart.IndexOf('?');
            if (queryIdx >= 0)
            {
                pathPart = pathPart[..queryIdx];
            }
        }

        if (!pathPart.StartsWith(AssetRoutePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var remainder = pathPart[AssetRoutePrefix.Length..].Trim('/');
        var parts = remainder.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2)
        {
            return false;
        }

        var candidateKey = Uri.UnescapeDataString(parts[0]);
        var candidateFile = Uri.UnescapeDataString(parts[1]);

        if (!IsSafeSegment(candidateKey) || !IsSafeSegment(candidateFile))
        {
            return false;
        }

        gameTypeKey = candidateKey;
        fileName = candidateFile;
        return true;
    }

    public static bool TryResolveAssetFile(
        string gameTypeKey,
        string fileName,
        out string fullPath,
        string? explicitAssetsRoot = null)
    {
        fullPath = string.Empty;
        if (!IsSafeSegment(gameTypeKey) || !IsSafeSegment(fileName))
        {
            return false;
        }

        foreach (var root in GetCandidateAssetRoots(explicitAssetsRoot))
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                continue;
            }

            var normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var candidate = Path.GetFullPath(Path.Combine(root, gameTypeKey, fileName));
            if (!candidate.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (File.Exists(candidate))
            {
                fullPath = candidate;
                return true;
            }
        }

        return false;
    }

    public static IReadOnlyList<string> ListAssetsForGameType(string gameTypeKey, string? explicitAssetsRoot = null)
    {
        if (!IsSafeSegment(gameTypeKey))
        {
            return [];
        }

        foreach (var root in GetCandidateAssetRoots(explicitAssetsRoot))
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                continue;
            }

            var dir = Path.GetFullPath(Path.Combine(root, gameTypeKey));
            var normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!dir.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(dir))
            {
                continue;
            }

            return Directory.GetFiles(dir)
                .Select(Path.GetFileName)
                .Where(name => !string.IsNullOrWhiteSpace(name) && !string.Equals(name, "README.md", StringComparison.OrdinalIgnoreCase))
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToList()!;
        }

        return [];
    }

    private static IEnumerable<string> GetCandidateAssetRoots(string? explicitAssetsRoot)
    {
        if (!string.IsNullOrWhiteSpace(explicitAssetsRoot))
        {
            yield return explicitAssetsRoot;
            yield break;
        }

        yield return Path.Combine(AppContext.BaseDirectory, "Assets", "GameTypes");
        yield return Path.Combine(Directory.GetCurrentDirectory(), "Assets", "GameTypes");
    }

    private static bool IsSafeSegment(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return !value.Contains("..", StringComparison.Ordinal)
            && !value.Contains('/')
            && !value.Contains('\\')
            && value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
    }
}
