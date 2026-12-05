namespace GameServer.API.Dtos.V2;

public sealed record PagedFileListDto
{
    public IReadOnlyList<FileItemDto> Items { get; init; } = [];

    public int TotalCount { get; init; }

    public int Page { get; init; }

    public int PageSize { get; init; }
}
