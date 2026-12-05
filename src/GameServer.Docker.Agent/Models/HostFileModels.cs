namespace GameServer.Docker.Agent.Models
{
    public sealed record EnsureHostDirectoryRequest
    {
        public required string Path { get; init; }
        public int? OwnerUid { get; init; }
        public int? OwnerGid { get; init; }
        public string? Permissions { get; init; }
    }

    public sealed record EnsureHostFileRequest
    {
        public string? ImageReference { get; init; }
        public required string ContainerFilePath { get; init; }
        public required string HostTargetPath { get; init; }
        public int? OwnerUid { get; init; }
        public int? OwnerGid { get; init; }
        public string? Permissions { get; init; }
    }
}
