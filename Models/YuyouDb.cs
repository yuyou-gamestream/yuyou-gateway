using Microsoft.EntityFrameworkCore;

namespace YuYou.Gateway.Models;

/// <summary>
/// Convention mapping only: a foreign key is a plain string, and queries join
/// explicitly. No navigation properties, no Fluent API.
/// </summary>
public class YuyouDb(DbContextOptions<YuyouDb> options) : DbContext(options)
{
    public DbSet<UserEntity> Users => Set<UserEntity>();
    public DbSet<NodeEntity> Nodes => Set<NodeEntity>();
    public DbSet<TargetEntity> Targets => Set<TargetEntity>();
    public DbSet<PermissionEntity> Permissions => Set<PermissionEntity>();
    public DbSet<ShareLinkEntity> ShareLinks => Set<ShareLinkEntity>();
    public DbSet<PresetEntity> Presets => Set<PresetEntity>();
    public DbSet<SessionEntity> Sessions => Set<SessionEntity>();
}

