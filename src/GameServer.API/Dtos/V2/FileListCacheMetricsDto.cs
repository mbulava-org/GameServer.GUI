namespace GameServer.API.Dtos.V2;

public sealed record FileListCacheMetricsDto
{
    public long Hits { get; init; }

    public long Misses { get; init; }

    public long Writes { get; init; }

    public long InvalidatedEntries { get; init; }

    public int ActiveEntries { get; init; }

    public double HitRatePercent { get; init; }
}
