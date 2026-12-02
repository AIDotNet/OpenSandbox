using Microsoft.EntityFrameworkCore;
using OpenSandbox.ControlPlane.Domain;

namespace OpenSandbox.ControlPlane.Data;

public sealed class ControlPlaneDbContext(DbContextOptions<ControlPlaneDbContext> options) : DbContext(options)
{
    public DbSet<Tenant> Tenants => Set<Tenant>();
    public DbSet<TenantApiKey> ApiKeys => Set<TenantApiKey>();
    public DbSet<SandboxNode> Nodes => Set<SandboxNode>();
    public DbSet<AppTemplate> Templates => Set<AppTemplate>();
    public DbSet<AppTemplateVersion> TemplateVersions => Set<AppTemplateVersion>();
    public DbSet<SandboxInstance> Instances => Set<SandboxInstance>();
    public DbSet<SandboxVolume> Volumes => Set<SandboxVolume>();
    public DbSet<AuditLogEntry> AuditLogs => Set<AuditLogEntry>();
    public DbSet<TemplateWarmPool> WarmPools => Set<TemplateWarmPool>();
    public DbSet<WarmPoolSlot> WarmPoolSlots => Set<WarmPoolSlot>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Tenant>(entity =>
        {
            entity.HasIndex(static x => x.Slug).IsUnique();
            entity.Property(static x => x.Slug).HasMaxLength(64);
            entity.Property(static x => x.Name).HasMaxLength(128);
        });

        modelBuilder.Entity<TenantApiKey>(entity =>
        {
            entity.HasIndex(static x => x.KeyHash).IsUnique();
            entity.Property(static x => x.Name).HasMaxLength(128);
            entity.Property(static x => x.KeyPrefix).HasMaxLength(32);
            entity.Property(static x => x.KeyHash).HasMaxLength(128);
        });

        modelBuilder.Entity<SandboxNode>(entity =>
        {
            entity.HasIndex(static x => x.Name).IsUnique();
            entity.Property(static x => x.Name).HasMaxLength(128);
            entity.Property(static x => x.BaseUrl).HasMaxLength(512);
            entity.Property(static x => x.ApiTokenCipherText).HasColumnType("TEXT");
            entity.Property(static x => x.Region).HasMaxLength(64);
            entity.Property(static x => x.Zone).HasMaxLength(64);
            entity.Property(static x => x.LabelsJson).HasColumnType("TEXT");
        });

        modelBuilder.Entity<AppTemplate>(entity =>
        {
            entity.HasIndex(static x => new { x.TenantId, x.Slug }).IsUnique();
            entity.Property(static x => x.Slug).HasMaxLength(64);
            entity.Property(static x => x.Name).HasMaxLength(128);
            entity.Property(static x => x.Description).HasMaxLength(1024);
            entity.HasMany(static x => x.Versions)
                .WithOne(static x => x.Template)
                .HasForeignKey(static x => x.TemplateId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AppTemplateVersion>(entity =>
        {
            entity.HasIndex(static x => new { x.TemplateId, x.Version }).IsUnique();
            entity.Property(static x => x.Version).HasMaxLength(32);
            entity.Property(static x => x.Image).HasMaxLength(256);
            entity.Property(static x => x.DefaultCpu).HasMaxLength(32);
            entity.Property(static x => x.DefaultMemory).HasMaxLength(32);
            entity.Property(static x => x.NetworkPolicyAction).HasMaxLength(32);
            entity.Property(static x => x.EntrypointJson).HasColumnType("TEXT");
            entity.Property(static x => x.NodeSelectorJson).HasColumnType("TEXT");
            entity.Property(static x => x.PortsJson).HasColumnType("TEXT");
            entity.Property(static x => x.ParametersJson).HasColumnType("TEXT");
            entity.Property(static x => x.EnvTemplatesJson).HasColumnType("TEXT");
            entity.Property(static x => x.FileTemplatesJson).HasColumnType("TEXT");
            entity.Property(static x => x.WorkspaceMountPath).HasMaxLength(256);
        });

        modelBuilder.Entity<SandboxInstance>(entity =>
        {
            entity.HasIndex(static x => x.Slug).IsUnique();
            entity.HasIndex(static x => new { x.TenantId, x.State });
            entity.HasIndex(static x => x.NodeId);
            entity.Property(static x => x.Slug).HasMaxLength(64);
            entity.Property(static x => x.Name).HasMaxLength(128);
            entity.Property(static x => x.SandboxId).HasMaxLength(128);
            entity.Property(static x => x.ContainerId).HasMaxLength(128);
            entity.Property(static x => x.Image).HasMaxLength(256);
            entity.Property(static x => x.Pool).HasMaxLength(64);
            entity.Property(static x => x.Runtime).HasMaxLength(64);
            entity.Property(static x => x.RestartPolicy).HasMaxLength(32);
            entity.Property(static x => x.StorageSize).HasMaxLength(32);
            entity.Property(static x => x.NetworkPolicyAction).HasMaxLength(32);
            entity.Property(static x => x.EntrypointJson).HasColumnType("TEXT");
            entity.Property(static x => x.NodeSelectorJson).HasColumnType("TEXT");
            entity.Property(static x => x.PortsJson).HasColumnType("TEXT");
            entity.Property(static x => x.EncryptedEnvJson).HasColumnType("TEXT");
            entity.Property(static x => x.EncryptedSecretsJson).HasColumnType("TEXT");
            entity.Property(static x => x.State).HasMaxLength(32);
            entity.Property(static x => x.CreatedBy).HasMaxLength(128);
            entity.Property(static x => x.VolumeMountPath).HasMaxLength(256);
            entity.HasIndex(static x => x.VolumeId);
            entity.HasOne(static x => x.Volume)
                .WithMany()
                .HasForeignKey(static x => x.VolumeId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SandboxVolume>(entity =>
        {
            entity.HasIndex(static x => x.VolumeName).IsUnique();
            entity.HasIndex(static x => x.TenantId);
            entity.HasIndex(static x => x.CurrentNodeId);
            entity.HasIndex(static x => x.ExternalRef);
            entity.Property(static x => x.VolumeName).HasMaxLength(128);
            entity.Property(static x => x.ExternalRef).HasMaxLength(128);
            entity.Property(static x => x.Pool).HasMaxLength(64);
            entity.Property(static x => x.MountPath).HasMaxLength(256);
            entity.Property(static x => x.S3SnapshotKey).HasMaxLength(512);
            entity.Property(static x => x.S3SnapshotSha256).HasMaxLength(128);
            entity.Property(static x => x.State).HasMaxLength(32);
            entity.HasOne(static x => x.CurrentNode)
                .WithMany()
                .HasForeignKey(static x => x.CurrentNodeId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<AuditLogEntry>(entity =>
        {
            entity.HasIndex(static x => new { x.TenantId, x.Timestamp });
            entity.Property(static x => x.Actor).HasMaxLength(128);
            entity.Property(static x => x.Role).HasMaxLength(32);
            entity.Property(static x => x.Action).HasMaxLength(128);
            entity.Property(static x => x.ResourceType).HasMaxLength(64);
            entity.Property(static x => x.ResourceId).HasMaxLength(128);
            entity.Property(static x => x.Detail).HasMaxLength(2048);
        });

        modelBuilder.Entity<TemplateWarmPool>(entity =>
        {
            entity.HasIndex(static x => x.Name).IsUnique();
            entity.Property(static x => x.Name).HasMaxLength(128);
            entity.Property(static x => x.Region).HasMaxLength(64);
            entity.HasMany(static x => x.Slots)
                .WithOne(static x => x.WarmPool)
                .HasForeignKey(static x => x.WarmPoolId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WarmPoolSlot>(entity =>
        {
            entity.HasIndex(static x => new { x.WarmPoolId, x.Status });
            entity.Property(static x => x.SandboxId).HasMaxLength(128);
            entity.Property(static x => x.ContainerId).HasMaxLength(128);
        });
    }
}
