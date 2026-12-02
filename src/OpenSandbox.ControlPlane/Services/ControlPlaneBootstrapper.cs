using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OpenSandbox.ControlPlane.Contracts;
using OpenSandbox.ControlPlane.Data;
using OpenSandbox.ControlPlane.Domain;
using OpenSandbox.ControlPlane.Options;

namespace OpenSandbox.ControlPlane.Services;

public sealed class ControlPlaneBootstrapper(
    ControlPlaneDbContext dbContext,
    IOptions<ControlPlaneOptions> optionsAccessor,
    ILogger<ControlPlaneBootstrapper> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await dbContext.Database.EnsureCreatedAsync(cancellationToken);
        await EnsureIndependentVolumeSchemaAsync(cancellationToken);

        // Seed default tenant if none exists
        if (!await dbContext.Tenants.AnyAsync(cancellationToken))
        {
            dbContext.Tenants.Add(new Tenant
            {
                Slug = "default",
                Name = "Default Workspace Tenant",
                IsEnabled = true,
                MaxConcurrentSandboxes = 20,
                MaxTotalCpuMillis = 16000,
                MaxTotalMemoryMiB = 32768,
                MaxSandboxCpuMillis = 4000,
                MaxSandboxMemoryMiB = 8192,
                MaxTimeoutSeconds = 86400,
                AllowNeverExpires = true
            });
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        // Seed bootstrap PlatformAdmin API key if none exists
        if (!await dbContext.ApiKeys.AnyAsync(static x => x.Role == PlatformRole.PlatformAdmin && !x.IsRevoked, cancellationToken))
        {
            var configuredKey = optionsAccessor.Value.BootstrapAdminApiKey?.Trim();
            string rawKey;
            string prefix;
            string hash;

            if (!string.IsNullOrWhiteSpace(configuredKey))
            {
                rawKey = configuredKey;
                prefix = ApiKeyHelper.ExtractPrefix(configuredKey);
                hash = ApiKeyHelper.ComputeHash(configuredKey);
            }
            else
            {
                (rawKey, prefix, hash) = ApiKeyHelper.GenerateKey("admin");
                logger.LogWarning("Generated bootstrap PlatformAdmin API key (save it now, shown once): {ApiKey}", rawKey);
            }

            dbContext.ApiKeys.Add(new TenantApiKey
            {
                TenantId = null,
                Name = "bootstrap-platform-admin",
                KeyPrefix = prefix,
                KeyHash = hash,
                Role = PlatformRole.PlatformAdmin
            });
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        // Seed a generic web app template if no templates exist
        if (!await dbContext.Templates.AnyAsync(cancellationToken))
        {
            var template = new AppTemplate
            {
                TenantId = null,
                Slug = "nginx-static-web",
                Name = "Nginx Static Web App",
                Description = "Lightweight generic web workspace with templated welcome page and automatic preview routing.",
                IsEnabled = true
            };

            var version = new AppTemplateVersion
            {
                TemplateId = template.Id,
                Version = "v1",
                Image = "nginx:alpine",
                DefaultCpu = "500m",
                DefaultMemory = "256Mi",
                DefaultTimeoutSeconds = 3600,
                NetworkPolicyAction = "Allow",
                PortsJson = JsonSerializer.Serialize(new[]
                {
                    new TemplatePortSpec { Name = "web", Port = 80, Protocol = "http", PublicPreview = true }
                }, JsonOptions),
                ParametersJson = JsonSerializer.Serialize(new[]
                {
                    new TemplateParameterSpec
                    {
                        Name = "APP_TITLE",
                        Label = "Application Title",
                        Required = false,
                        DefaultValue = "OpenSandbox Hosted App"
                    }
                }, JsonOptions),
                FileTemplatesJson = JsonSerializer.Serialize(new[]
                {
                    new TemplateFileSpec
                    {
                        Path = "/usr/share/nginx/html/index.html",
                        ContentTemplate = "<!doctype html><html><body><h1>{{APP_TITLE}}</h1><p>Instance: {{INSTANCE_SLUG}}</p></body></html>"
                    }
                }, JsonOptions),
                WorkspaceMountPath = "/usr/share/nginx/html"
            };

            template.CurrentVersionId = version.Id;
            template.Versions.Add(version);
            dbContext.Templates.Add(template);
            await dbContext.SaveChangesAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Upgrades legacy ControlPlane databases where <c>Volumes.InstanceId</c> was a 1:1 cascade FK into
    /// independent <c>Volumes</c> referenced by <c>Instances.VolumeId</c>. Safe and idempotent on fresh DBs.
    /// </summary>
    private async Task EnsureIndependentVolumeSchemaAsync(CancellationToken cancellationToken)
    {
        var provider = dbContext.Database.ProviderName ?? string.Empty;
        try
        {
            if (provider.Contains("Npgsql", StringComparison.OrdinalIgnoreCase))
            {
                await dbContext.Database.ExecuteSqlRawAsync(
                    """
                    ALTER TABLE "Instances" ADD COLUMN IF NOT EXISTS "VolumeId" uuid NULL;
                    ALTER TABLE "Instances" ADD COLUMN IF NOT EXISTS "VolumeMountPath" character varying(256) NULL;
                    ALTER TABLE "Instances" ADD COLUMN IF NOT EXISTS "VolumeReadOnly" boolean NOT NULL DEFAULT FALSE;
                    ALTER TABLE "Volumes" ADD COLUMN IF NOT EXISTS "TenantId" uuid NULL;
                    ALTER TABLE "Volumes" ADD COLUMN IF NOT EXISTS "ExternalRef" character varying(128) NULL;
                    ALTER TABLE "Volumes" ADD COLUMN IF NOT EXISTS "CurrentNodeId" uuid NULL;
                    ALTER TABLE "Volumes" ADD COLUMN IF NOT EXISTS "UsedBytes" bigint NOT NULL DEFAULT 0;
                    CREATE INDEX IF NOT EXISTS "IX_Instances_VolumeId" ON "Instances" ("VolumeId");
                    CREATE INDEX IF NOT EXISTS "IX_Volumes_TenantId" ON "Volumes" ("TenantId");
                    CREATE INDEX IF NOT EXISTS "IX_Volumes_CurrentNodeId" ON "Volumes" ("CurrentNodeId");
                    CREATE INDEX IF NOT EXISTS "IX_Volumes_ExternalRef" ON "Volumes" ("ExternalRef");
                    """,
                    cancellationToken);

                await dbContext.Database.ExecuteSqlRawAsync(
                    """
                    DO $$
                    BEGIN
                        IF EXISTS (
                            SELECT 1 FROM information_schema.columns
                            WHERE table_name = 'Volumes' AND column_name = 'InstanceId'
                        ) THEN
                            UPDATE "Volumes" v
                            SET "TenantId" = i."TenantId",
                                "CurrentNodeId" = COALESCE(v."CurrentNodeId", i."NodeId")
                            FROM "Instances" i
                            WHERE v."InstanceId" = i."Id" AND v."TenantId" IS NULL;

                            UPDATE "Instances" i
                            SET "VolumeId" = v."Id",
                                "VolumeMountPath" = COALESCE(i."VolumeMountPath", v."MountPath")
                            FROM "Volumes" v
                            WHERE v."InstanceId" = i."Id" AND i."VolumeId" IS NULL;

                            ALTER TABLE "Volumes" DROP CONSTRAINT IF EXISTS "FK_Volumes_Instances_InstanceId";
                            DROP INDEX IF EXISTS "IX_Volumes_InstanceId";
                            ALTER TABLE "Volumes" ALTER COLUMN "InstanceId" DROP NOT NULL;
                        END IF;
                    END $$;
                    """,
                    cancellationToken);
            }
            else if (provider.Contains("Sqlite", StringComparison.OrdinalIgnoreCase))
            {
                await MigrateSqliteIndependentVolumesAsync(cancellationToken);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Best-effort independent volume schema migration encountered an error; continuing.");
        }
    }

    private async Task MigrateSqliteIndependentVolumesAsync(CancellationToken cancellationToken)
    {
        var conn = dbContext.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open)
        {
            await conn.OpenAsync(cancellationToken);
        }

        async Task<HashSet<string>> GetColumnsAsync(bool isInstances)
        {
            var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using var cmd = conn.CreateCommand();
            if (isInstances)
            {
                cmd.CommandText = "PRAGMA table_info(\"Instances\");";
            }
            else
            {
                cmd.CommandText = "PRAGMA table_info(\"Volumes\");";
            }

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                cols.Add(reader.GetString(1));
            }

            return cols;
        }

        var instCols = await GetColumnsAsync(isInstances: true);
        var volCols = await GetColumnsAsync(isInstances: false);
        if (instCols.Count == 0 || volCols.Count == 0)
        {
            return;
        }

        if (!instCols.Contains("VolumeId"))
        {
            await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE \"Instances\" ADD COLUMN \"VolumeId\" TEXT NULL;", cancellationToken);
        }

        if (!instCols.Contains("VolumeMountPath"))
        {
            await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE \"Instances\" ADD COLUMN \"VolumeMountPath\" TEXT NULL;", cancellationToken);
        }

        if (!instCols.Contains("VolumeReadOnly"))
        {
            await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE \"Instances\" ADD COLUMN \"VolumeReadOnly\" INTEGER NOT NULL DEFAULT 0;", cancellationToken);
        }

        if (!volCols.Contains("TenantId"))
        {
            await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE \"Volumes\" ADD COLUMN \"TenantId\" TEXT NOT NULL DEFAULT '00000000-0000-0000-0000-000000000000';", cancellationToken);
        }

        if (!volCols.Contains("ExternalRef"))
        {
            await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE \"Volumes\" ADD COLUMN \"ExternalRef\" TEXT NULL;", cancellationToken);
        }

        if (!volCols.Contains("CurrentNodeId"))
        {
            await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE \"Volumes\" ADD COLUMN \"CurrentNodeId\" TEXT NULL;", cancellationToken);
        }

        if (!volCols.Contains("UsedBytes"))
        {
            await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE \"Volumes\" ADD COLUMN \"UsedBytes\" INTEGER NOT NULL DEFAULT 0;", cancellationToken);
        }

        if (volCols.Contains("InstanceId"))
        {
            await dbContext.Database.ExecuteSqlRawAsync(
                """
                UPDATE "Volumes"
                SET "TenantId" = COALESCE((SELECT "TenantId" FROM "Instances" WHERE "Instances"."Id" = "Volumes"."InstanceId"), "TenantId"),
                    "CurrentNodeId" = COALESCE("CurrentNodeId", (SELECT "NodeId" FROM "Instances" WHERE "Instances"."Id" = "Volumes"."InstanceId"))
                WHERE "InstanceId" IS NOT NULL;

                UPDATE "Instances"
                SET "VolumeId" = (SELECT "Id" FROM "Volumes" WHERE "Volumes"."InstanceId" = "Instances"."Id"),
                    "VolumeMountPath" = COALESCE("VolumeMountPath", (SELECT "MountPath" FROM "Volumes" WHERE "Volumes"."InstanceId" = "Instances"."Id"))
                WHERE "VolumeId" IS NULL AND EXISTS (SELECT 1 FROM "Volumes" WHERE "Volumes"."InstanceId" = "Instances"."Id");
                """,
                cancellationToken);
        }
    }
}
