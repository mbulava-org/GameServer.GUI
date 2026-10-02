using Microsoft.EntityFrameworkCore;

namespace GameServer.API.Data.V2;

/// <summary>
/// Dedicated DbContext for the V2 persistence model.
/// </summary>
public class GameServerV2DbContext : DbContext
{
    /// <summary>
    /// Fixed timestamp used for deterministic seed data (<c>HasData</c>). Using a constant keeps the
    /// migrations model snapshot stable across builds so EF does not report pending model changes.
    /// </summary>
    private static readonly DateTime SeedTimestamp = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public GameServerV2DbContext(DbContextOptions<GameServerV2DbContext> options)
        : base(options)
    {
        ApplySqlitePragmas();
    }

    /// <summary>
    /// Constructor used by provider-specific subclasses (see <see cref="SqliteGameServerV2DbContext"/>
    /// and <see cref="MySqlGameServerV2DbContext"/>) so each provider can own its own migration set.
    /// </summary>
    protected GameServerV2DbContext(DbContextOptions options)
        : base(options)
    {
        ApplySqlitePragmas();
    }

    private void ApplySqlitePragmas()
    {
        if (Database.IsSqlite())
        {
            // Enable SQLite performance optimizations
            Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
            Database.ExecuteSqlRaw("PRAGMA synchronous=NORMAL;");
            Database.ExecuteSqlRaw("PRAGMA cache_size=-64000;");
            Database.ExecuteSqlRaw("PRAGMA temp_store=MEMORY;");
            Database.ExecuteSqlRaw("PRAGMA mmap_size=268435456;");
        }
    }

    public DbSet<GameTypeEntity> GameTypes { get; set; }

    public DbSet<GameTypeRevisionEntity> GameTypeRevisions { get; set; }

    public DbSet<GameTypePortEntity> GameTypePorts { get; set; }

    public DbSet<GameTypeVolumeEntity> GameTypeVolumes { get; set; }

    public DbSet<GameTypeSettingDefinitionEntity> GameTypeSettingDefinitions { get; set; }

    public DbSet<GameTypeSettingMetadataEntity> GameTypeSettingMetadata { get; set; }

    public DbSet<GameTypeSettingPortMappingEntity> GameTypeSettingPortMappings { get; set; }

    public DbSet<GameTypeWebHostEntity> GameTypeWebHosts { get; set; }

    public DbSet<GameServerEntity> GameServers { get; set; }

    public DbSet<GameServerVolumeEntity> GameServerVolumes { get; set; }

    public DbSet<GameServerSettingEntity> GameServerSettings { get; set; }

    public DbSet<GameServerPortEntity> GameServerPorts { get; set; }

    public DbSet<MountTypeConfigEntity> MountTypeConfigs { get; set; }

    public DbSet<GameServerResourceUtilizationEntity> ResourceUtilizations { get; set; }

    public DbSet<UserEntity> Users { get; set; }

    public DbSet<GroupEntity> Groups { get; set; }

    public DbSet<UserGroupEntity> UserGroups { get; set; }

    public DbSet<GameServerGroupEntity> GameServerGroups { get; set; }

    public DbSet<GameServerBackupEntity> Backups { get; set; }

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        base.OnConfiguring(optionsBuilder);
        optionsBuilder.ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.PendingModelChangesWarning));
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        var isMySql = Database.ProviderName?.Contains("MySql", StringComparison.OrdinalIgnoreCase) == true;
        var isPostgreSql = Database.ProviderName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) == true;

        if (isPostgreSql)
        {
            modelBuilder.HasDefaultSchema("core");
        }

        modelBuilder.Entity<GameTypeEntity>(entity =>
        {
            entity.ToTable("GameTypes");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.Key).IsUnique();
            entity.HasIndex(e => e.IsActive);

            entity.Property(e => e.Key).IsRequired().HasMaxLength(100);
            entity.Property(e => e.DisplayName).IsRequired().HasMaxLength(200);
            entity.Property(e => e.Type).IsRequired().HasMaxLength(50);
            ConfigureTimestampProperty(entity.Property(e => e.CreatedAt), isMySql);
            ConfigureTimestampProperty(entity.Property(e => e.UpdatedAt), isMySql);

            entity.HasMany(e => e.Revisions)
                .WithOne(e => e.GameType)
                .HasForeignKey(e => e.GameTypeId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<GameTypeRevisionEntity>(entity =>
        {
            entity.ToTable("GameTypeRevisions");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.GameTypeId, e.ImageReference, e.VersionTag }).IsUnique();
            entity.Property(e => e.VersionTag).IsRequired().HasMaxLength(100);
            entity.Property(e => e.ImageReference).IsRequired().HasMaxLength(500);
            entity.Property(e => e.ImageDigest).HasMaxLength(250);
            entity.Property(e => e.ReadyLogPattern).HasMaxLength(500);
            ConfigureTimestampProperty(entity.Property(e => e.CreatedAt), isMySql);

            entity.HasMany(e => e.Ports)
                .WithOne(e => e.GameTypeRevision)
                .HasForeignKey(e => e.GameTypeRevisionId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasMany(e => e.Volumes)
                .WithOne(e => e.GameTypeRevision)
                .HasForeignKey(e => e.GameTypeRevisionId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasMany(e => e.SettingDefinitions)
                .WithOne(e => e.GameTypeRevision)
                .HasForeignKey(e => e.GameTypeRevisionId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasMany(e => e.WebHosts)
                .WithOne(e => e.GameTypeRevision)
                .HasForeignKey(e => e.GameTypeRevisionId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasMany(e => e.Servers)
                .WithOne(e => e.GameTypeRevision)
                .HasForeignKey(e => e.GameTypeRevisionId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<GameTypePortEntity>(entity =>
        {
            entity.ToTable("GameTypePorts", t =>
            {
                t.HasCheckConstraint("CK_GameTypePorts_Protocol", "Protocol IN ('tcp', 'udp')");
                t.HasCheckConstraint("CK_GameTypePorts_Range", "ContainerPort >= 1 AND ContainerPort <= 65535");
            });
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.GameTypeRevisionId);
            entity.HasIndex(e => new { e.GameTypeRevisionId, e.AdvertisedPort });
            entity.Property(e => e.Protocol).IsRequired().HasMaxLength(10);
        });

        modelBuilder.Entity<GameTypeVolumeEntity>(entity =>
        {
            entity.ToTable("GameTypeVolumes");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.GameTypeRevisionId);
            entity.Property(e => e.Source).IsRequired().HasMaxLength(500);
            entity.Property(e => e.Usage).IsRequired().HasMaxLength(100);
            entity.Property(e => e.MountType).HasMaxLength(50);
            entity.Property(e => e.Permissions).HasMaxLength(10);
            entity.Property(e => e.OwnerUidVariable).HasMaxLength(200);
            entity.Property(e => e.OwnerGidVariable).HasMaxLength(200);

            // Soft FK to MountTypeConfigs; keep optional so existing data loads.
            entity.HasOne<MountTypeConfigEntity>()
                .WithMany()
                .HasForeignKey(e => e.MountType)
                .HasConstraintName("FK_GameTypeVolumes_MountTypeConfigs_MountType")
                .IsRequired(false)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<GameServerVolumeEntity>(entity =>
        {
            entity.ToTable("GameServerVolumes");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.GameServerId);
            entity.HasIndex(e => new { e.GameServerId, e.ContainerPath }).IsUnique();
            entity.Property(e => e.Usage).IsRequired().HasMaxLength(100);
            entity.Property(e => e.ContainerPath).IsRequired().HasMaxLength(500);
            entity.Property(e => e.VolumeName).IsRequired().HasMaxLength(500);
            entity.Property(e => e.MountType).IsRequired().HasMaxLength(50);

            entity.HasOne(e => e.GameServer)
                .WithMany(e => e.Volumes)
                .HasForeignKey(e => e.GameServerId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<GameTypeSettingDefinitionEntity>(entity =>
        {
            entity.ToTable("GameTypeSettingDefinitions");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.GameTypeRevisionId, e.SettingKey }).IsUnique();
            entity.Property(e => e.SettingKey).IsRequired().HasMaxLength(200);

            entity.HasOne(e => e.Metadata)
                .WithOne(e => e.GameTypeSettingDefinition)
                .HasForeignKey<GameTypeSettingMetadataEntity>(e => e.GameTypeSettingDefinitionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<GameTypeSettingMetadataEntity>(entity =>
        {
            entity.ToTable("GameTypeSettingMetadata");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.GameTypeSettingDefinitionId).IsUnique();
            entity.Property(e => e.DataType).HasMaxLength(50);
            entity.Property(e => e.Category).HasMaxLength(100);

            entity.HasMany(e => e.PortMappings)
                .WithOne(e => e.GameTypeSettingMetadata)
                .HasForeignKey(e => e.GameTypeSettingMetadataId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<GameTypeSettingPortMappingEntity>(entity =>
        {
            entity.ToTable("GameTypeSettingPortMappings", t =>
            {
                t.HasCheckConstraint("CK_GameTypeSettingPortMappings_Role", "MappingRole IN (0, 1)");
                t.HasCheckConstraint("CK_GameTypeSettingPortMappings_Type", "RelationType IN (0, 1, 2, 3)");
                t.HasCheckConstraint("CK_GameTypeSettingPortMappings_Protocol", "TargetProtocol IN ('tcp', 'udp')");
            });
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.GameTypeSettingMetadataId);
            entity.Property(e => e.TargetProtocol).HasDefaultValue("udp");
        });

        modelBuilder.Entity<GameTypeWebHostEntity>(entity =>
        {
            entity.ToTable("GameTypeWebHosts");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.GameTypeRevisionId);
            entity.Property(e => e.Name).IsRequired().HasMaxLength(200);
            entity.Property(e => e.PathSegment).HasMaxLength(200);
            entity.Property(e => e.ContainerPortVariable).HasMaxLength(200);
            entity.Property(e => e.EnabledWhen).HasMaxLength(500);
        });

        modelBuilder.Entity<GameServerEntity>(entity =>
        {
            entity.ToTable("GameServers");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.ServerId).IsUnique();
            entity.HasIndex(e => e.GameTypeRevisionId);
            entity.HasIndex(e => e.CreatedByUserId);
            entity.HasIndex(e => e.IsDeleted);
            entity.Property(e => e.ServerId).IsRequired().HasMaxLength(100);
            entity.Property(e => e.Name).IsRequired().HasMaxLength(200);
            entity.Property(e => e.ServiceName).IsRequired().HasMaxLength(200);
            entity.Property(e => e.Status).IsRequired().HasMaxLength(50);
            ConfigureTimestampProperty(entity.Property(e => e.CreatedAt), isMySql);
            ConfigureTimestampProperty(entity.Property(e => e.UpdatedAt), isMySql);

            entity.HasOne(e => e.CreatedByUser)
                .WithMany()
                .HasForeignKey(e => e.CreatedByUserId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasMany(e => e.Settings)
                .WithOne(e => e.GameServer)
                .HasForeignKey(e => e.GameServerId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<GameServerSettingEntity>(entity =>
        {
            entity.ToTable("GameServerSettings");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.GameServerId, e.SettingKey }).IsUnique();
            entity.Property(e => e.SettingKey).IsRequired().HasMaxLength(200);
            entity.Property(e => e.AccessPolicy).HasMaxLength(50).HasDefaultValue("Group");
        });

        modelBuilder.Entity<GameServerPortEntity>(entity =>
        {
            entity.ToTable("GameServerPorts");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.GameServerId);
            entity.Property(e => e.Protocol).IsRequired().HasMaxLength(10);
            ConfigureTimestampProperty(entity.Property(e => e.CreatedAt), isMySql);

            entity.HasOne(e => e.GameServer)
                .WithMany(e => e.Ports)
                .HasForeignKey(e => e.GameServerId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<MountTypeConfigEntity>(entity =>
        {
            entity.ToTable("MountTypeConfigs");
            entity.HasKey(e => e.Key);
            entity.Property(e => e.Key).IsRequired().HasMaxLength(50);
            entity.Property(e => e.DisplayName).IsRequired().HasMaxLength(200);
            ConfigureTimestampProperty(entity.Property(e => e.CreatedAt), isMySql);
            ConfigureTimestampProperty(entity.Property(e => e.UpdatedAt), isMySql);

            // Use a fixed, deterministic seed timestamp so the migrations model snapshot does not
            // change on every build (which would otherwise trigger EF's PendingModelChangesWarning).
            entity.HasData(
                new MountTypeConfigEntity
                {
                    Key = "volume",
                    DisplayName = "Docker volume",
                    VolumeNameFormat = "{gameTypeKey}_{serverId}_{Source}",
                    OptionsJson = "{\"Driver\":\"local\",\"LocalPath\":\"/data/volumes\",\"DevicePathFormat\":\"{gameTypeKey}/{serverId}/{Source}\",\"SourcePathTemplate\":\"{gameTypeKey}_{serverId}_{Source}\",\"DefaultReadOnly\":\"false\",\"DefaultEnsureNfsPathExists\":\"false\"}",
                    IsActive = true,
                    CreatedAt = SeedTimestamp,
                    UpdatedAt = SeedTimestamp
                },
                new MountTypeConfigEntity
                {
                    Key = "nfs",
                    DisplayName = "NFS volume",
                    VolumeNameFormat = "{gameTypeKey}_{serverId}_{Source}",
                    OptionsJson = "{\"Driver\":\"local\",\"NfsOptions\":\"addr=host.docker.internal,rw\",\"NfsRoot\":\"/exported/path\",\"DevicePathFormat\":\"{gameTypeKey}/{serverId}/{Source}\",\"LocalPath\":\"/data/nfs\",\"SourcePathTemplate\":\"{gameTypeKey}_{serverId}_{Source}\",\"DefaultReadOnly\":\"false\",\"DefaultEnsureNfsPathExists\":\"true\"}",
                    IsActive = true,
                    CreatedAt = SeedTimestamp,
                    UpdatedAt = SeedTimestamp
                },
                new MountTypeConfigEntity
                {
                    Key = "glusterfs",
                    DisplayName = "GlusterFS (Group1)",
                    VolumeNameFormat = "{gameTypeKey}_{serverId}_{Source}",
                    OptionsJson = "{\"Driver\":\"local\",\"Group\":\"Group1\",\"NodeLabel\":\"glusterfs\",\"BasePath\":\"/gluster/gv0\",\"LocalPath\":\"/gluster/gv0\",\"DevicePathFormat\":\"gameservers/{gameTypeKey}/{serverId}\",\"DefaultReadOnly\":\"false\"}",
                    IsActive = true,
                    CreatedAt = SeedTimestamp,
                    UpdatedAt = SeedTimestamp
                });
        });

        modelBuilder.Entity<GameServerResourceUtilizationEntity>(entity =>
        {
            entity.ToTable("GameServerResourceUtilizations");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.ServerId);
            entity.HasIndex(e => new { e.ServerId, e.Timestamp });
            entity.Property(e => e.ServerId).IsRequired().HasMaxLength(100);
            entity.Property(e => e.ContainerId).HasMaxLength(100);
            ConfigureTimestampProperty(entity.Property(e => e.Timestamp), isMySql);
        });

        modelBuilder.Entity<UserEntity>(entity =>
        {
            entity.ToTable("Users");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.Username).IsUnique();
            entity.Property(e => e.Username).IsRequired().HasMaxLength(100);
            entity.Property(e => e.Email).HasMaxLength(200);
            entity.Property(e => e.PasswordHash).IsRequired();
            entity.Property(e => e.Role).IsRequired().HasMaxLength(50);
            ConfigureTimestampProperty(entity.Property(e => e.CreatedAt), isMySql);
            ConfigureTimestampProperty(entity.Property(e => e.UpdatedAt), isMySql);

            entity.HasMany(e => e.UserGroups)
                .WithOne(e => e.User)
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasData(
                new UserEntity
                {
                    Id = 1,
                    Username = "admin",
                    Email = "admin@gameserver.local",
                    PasswordHash = "100000.AQIDBAUGBwgJCgsMDQ4PEA==.HcXuAK10SjWLJPp2fjPLGDZzYBUHjuLTj/VUPgmfEuE=",
                    Role = "Admin",
                    IsActive = true,
                    CreatedAt = SeedTimestamp,
                    UpdatedAt = SeedTimestamp
                });
        });

        modelBuilder.Entity<GroupEntity>(entity =>
        {
            entity.ToTable("Groups");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.Name).IsUnique();
            entity.Property(e => e.Name).IsRequired().HasMaxLength(100);
            entity.Property(e => e.Description).HasMaxLength(500);
            ConfigureTimestampProperty(entity.Property(e => e.CreatedAt), isMySql);
            ConfigureTimestampProperty(entity.Property(e => e.UpdatedAt), isMySql);

            entity.HasMany(e => e.UserGroups)
                .WithOne(e => e.Group)
                .HasForeignKey(e => e.GroupId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasMany(e => e.ServerGroups)
                .WithOne(e => e.Group)
                .HasForeignKey(e => e.GroupId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasData(
                new GroupEntity
                {
                    Id = 1,
                    Name = "Administrators",
                    Description = "System Administrators group",
                    CreatedAt = SeedTimestamp,
                    UpdatedAt = SeedTimestamp
                },
                new GroupEntity
                {
                    Id = 2,
                    Name = "Default",
                    Description = "Default user and server group",
                    CreatedAt = SeedTimestamp,
                    UpdatedAt = SeedTimestamp
                });
        });

        modelBuilder.Entity<UserGroupEntity>(entity =>
        {
            entity.ToTable("UserGroups");
            entity.HasKey(e => new { e.UserId, e.GroupId });
            ConfigureTimestampProperty(entity.Property(e => e.CreatedAt), isMySql);

            entity.HasData(
                new UserGroupEntity
                {
                    UserId = 1,
                    GroupId = 1,
                    CreatedAt = SeedTimestamp
                });
        });

        modelBuilder.Entity<GameServerGroupEntity>(entity =>
        {
            entity.ToTable("GameServerGroups");
            entity.HasKey(e => new { e.GameServerId, e.GroupId });
            entity.Property(e => e.AccessLevel).IsRequired().HasMaxLength(20);
            ConfigureTimestampProperty(entity.Property(e => e.CreatedAt), isMySql);

            entity.HasOne(e => e.GameServer)
                .WithMany(e => e.Groups)
                .HasForeignKey(e => e.GameServerId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.Group)
                .WithMany(e => e.ServerGroups)
                .HasForeignKey(e => e.GroupId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<GameServerBackupEntity>(entity =>
        {
            entity.ToTable("GameServerBackups");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.BackupId).IsUnique();
            entity.HasIndex(e => e.ServerId);
            entity.HasIndex(e => e.CreatedByUserId);
            entity.HasIndex(e => e.ExpiresAt);
            ConfigureTimestampProperty(entity.Property(e => e.CreatedAt), isMySql);
            ConfigureTimestampProperty(entity.Property(e => e.ExpiresAt), isMySql);
        });
    }

    public override int SaveChanges()
    {
        UpdateTimestamps();
        return base.SaveChanges();
    }

    public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        UpdateTimestamps();
        return await base.SaveChangesAsync(cancellationToken);
    }

    private void UpdateTimestamps()
    {
        foreach (var entry in ChangeTracker.Entries().Where(e => e.State == EntityState.Modified))
        {
            if (entry.Entity is GameTypeEntity gameType)
            {
                gameType.UpdatedAt = DateTime.UtcNow;
            }
            else if (entry.Entity is GameServerEntity gameServer)
            {
                gameServer.UpdatedAt = DateTime.UtcNow;
            }
            else if (entry.Entity is MountTypeConfigEntity mountTypeConfig)
            {
                mountTypeConfig.UpdatedAt = DateTime.UtcNow;
            }
            else if (entry.Entity is UserEntity user)
            {
                user.UpdatedAt = DateTime.UtcNow;
            }
            else if (entry.Entity is GroupEntity group)
            {
                group.UpdatedAt = DateTime.UtcNow;
            }
        }
    }

    private static void ConfigureTimestampProperty<T>(Microsoft.EntityFrameworkCore.Metadata.Builders.PropertyBuilder<T> propertyBuilder, bool isMySql)
    {
        ArgumentNullException.ThrowIfNull(propertyBuilder);

        if (isMySql)
        {
            propertyBuilder
                .HasColumnType("datetime(6)");

            return;
        }

        propertyBuilder.HasDefaultValueSql("CURRENT_TIMESTAMP");
    }
}
