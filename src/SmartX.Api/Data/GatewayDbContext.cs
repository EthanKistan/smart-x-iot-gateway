using Microsoft.EntityFrameworkCore;

namespace SmartX.Api.Data;

/// <summary>
/// SQLite store behind the gateway.
/// </summary>
/// <remarks>
/// Only two things are persisted: the registration records a restart should not lose, and a
/// growing archive of telemetry. The live working set — the ring buffers, the device lookup,
/// the scoring state — stays in memory, because that is where the assessed data structures
/// do their work. On startup the registrations are read back out and replayed into those
/// structures, so the in-memory copy is still the one serving requests.
/// </remarks>
public sealed class GatewayDbContext(DbContextOptions<GatewayDbContext> options) : DbContext(options)
{
    public DbSet<SensorRecord> Sensors => Set<SensorRecord>();
    public DbSet<AttachmentRecord> Attachments => Set<AttachmentRecord>();
    public DbSet<TelemetryRecord> Telemetry => Set<TelemetryRecord>();
    public DbSet<IntegrityStateRecord> IntegrityStates => Set<IntegrityStateRecord>();
    public DbSet<IntegrityEventRecord> IntegrityEvents => Set<IntegrityEventRecord>();
    public DbSet<IssueRecord> Issues => Set<IssueRecord>();
    public DbSet<OperatorRecord> Operators => Set<OperatorRecord>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<SensorRecord>(e =>
        {
            e.HasKey(x => x.MacAddress);
            e.Property(x => x.MacAddress).HasMaxLength(17);
            e.Property(x => x.DisplayName).HasMaxLength(60).IsRequired();
            e.Property(x => x.Location).HasMaxLength(120).IsRequired();
            e.Property(x => x.Metric).HasMaxLength(40).IsRequired();
            e.Property(x => x.Unit).HasMaxLength(12);
            e.Property(x => x.Notes).HasMaxLength(400);
        });

        model.Entity<AttachmentRecord>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(32);
            e.Property(x => x.MacAddress).HasMaxLength(17).IsRequired();
            e.Property(x => x.FileName).HasMaxLength(260).IsRequired();
            e.Property(x => x.ContentType).HasMaxLength(120).IsRequired();
            e.Property(x => x.Sha256).HasMaxLength(64).IsRequired();
            e.Property(x => x.StoredPath).IsRequired();
            e.HasIndex(x => x.MacAddress);

            // Deregistering a device takes its attachments with it, enforced by the database
            // rather than by remembering to delete them. There is no navigation property
            // because nothing needs to walk the other way.
            e.HasOne<SensorRecord>()
                .WithMany()
                .HasForeignKey(x => x.MacAddress)
                .HasPrincipalKey(x => x.MacAddress)
                .OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<TelemetryRecord>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.MacAddress).HasMaxLength(17).IsRequired();
            e.Property(x => x.Unit).HasMaxLength(12);

            // Range queries are always "this device, this time window", so the composite
            // index is ordered to match. Part 2's timeline views lean on it.
            e.HasIndex(x => new { x.MacAddress, x.CapturedAt });

            e.HasOne<SensorRecord>()
                .WithMany()
                .HasForeignKey(x => x.MacAddress)
                .HasPrincipalKey(x => x.MacAddress)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // One row per node: its score, streaks and counters, so a restart carries them over.
        model.Entity<IntegrityStateRecord>(e =>
        {
            e.HasKey(x => x.MacAddress);
            e.Property(x => x.MacAddress).HasMaxLength(17);

            e.HasOne<SensorRecord>()
                .WithOne()
                .HasForeignKey<IntegrityStateRecord>(x => x.MacAddress)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // Anomaly history. The time is stored as Unix milliseconds because the summary query
        // filters on it, and SQLite cannot compare DateTimeOffset values inside a query.
        model.Entity<IntegrityEventRecord>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.MacAddress).HasMaxLength(17).IsRequired();
            e.HasIndex(x => x.AtUnixMs);

            e.HasOne<SensorRecord>()
                .WithMany()
                .HasForeignKey(x => x.MacAddress)
                .HasPrincipalKey(x => x.MacAddress)
                .OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<IssueRecord>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(32);
            e.Property(x => x.MacAddress).HasMaxLength(17).IsRequired();
            e.Property(x => x.Title).HasMaxLength(80).IsRequired();
            e.Property(x => x.Details).HasMaxLength(600);
            e.Property(x => x.ReportedBy).HasMaxLength(40).IsRequired();
            e.Property(x => x.AcknowledgedBy).HasMaxLength(40);
            e.Property(x => x.ResolvedBy).HasMaxLength(40);
            e.Property(x => x.Resolution).HasMaxLength(300);

            // An issue is about a node; deregistering the node closes the book on it.
            e.HasOne<SensorRecord>()
                .WithMany()
                .HasForeignKey(x => x.MacAddress)
                .HasPrincipalKey(x => x.MacAddress)
                .OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<OperatorRecord>(e =>
        {
            e.HasKey(x => x.Name);
            e.Property(x => x.Name).HasMaxLength(40);
        });
    }
}

/// <summary>What a deregistration actually removed, for logging and for the API response.</summary>
public sealed record DeviceDeletion(
    bool Removed,
    long AttachmentRows,
    long TelemetryRows,
    int DiscardedBufferedReadings);

public sealed class SensorRecord
{
    public string MacAddress { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Location { get; set; } = "";
    public int Category { get; set; }
    public string Metric { get; set; } = "";
    public string Unit { get; set; } = "";
    public double ExpectedMin { get; set; }
    public double ExpectedMax { get; set; }
    public DateTimeOffset RegisteredAt { get; set; }
    public string? Notes { get; set; }
}

public sealed class AttachmentRecord
{
    public string Id { get; set; } = "";
    public string MacAddress { get; set; } = "";
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public long SizeBytes { get; set; }
    public DateTimeOffset UploadedAt { get; set; }
    public string Sha256 { get; set; } = "";
    public string StoredPath { get; set; } = "";
}

/// <summary>A row in one of the append-only archive tables, keyed to a device.</summary>
public interface IArchiveRow
{
    long Id { get; set; }
    string MacAddress { get; }
}

public sealed class TelemetryRecord : IArchiveRow
{
    public long Id { get; set; }
    public string MacAddress { get; set; } = "";
    public double Value { get; set; }
    public string Unit { get; set; } = "";
    public DateTimeOffset CapturedAt { get; set; }
}

public sealed class IntegrityStateRecord
{
    public string MacAddress { get; set; } = "";
    public double Score { get; set; }
    public int CleanStreak { get; set; }
    public int BestStreak { get; set; }
    public int AnomalyCount { get; set; }
    public long TotalPackets { get; set; }
    public DateTimeOffset LastSeen { get; set; }
}

public sealed class IntegrityEventRecord : IArchiveRow
{
    public long Id { get; set; }
    public string MacAddress { get; set; } = "";
    public long AtUnixMs { get; set; }
    public double Value { get; set; }
    public double ZScore { get; set; }
    public bool EnvelopeBreach { get; set; }
    public double ScoreAfter { get; set; }
}

public sealed class IssueRecord
{
    public string Id { get; set; } = "";
    public string MacAddress { get; set; } = "";
    public string Title { get; set; } = "";
    public string? Details { get; set; }
    public int Severity { get; set; }
    public int Status { get; set; }
    public string ReportedBy { get; set; } = "";
    public DateTimeOffset ReportedAt { get; set; }
    public string? AcknowledgedBy { get; set; }
    public DateTimeOffset? AcknowledgedAt { get; set; }
    public string? ResolvedBy { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    public string? Resolution { get; set; }
}

public sealed class OperatorRecord
{
    public string Name { get; set; } = "";
    public DateTimeOffset FirstSeen { get; set; }
    public DateTimeOffset LastVisit { get; set; }

    /// <summary>
    /// End of the operator's previous shift — the "since" in the summary. It is fixed when a
    /// shift starts, so refreshing the dashboard mid-shift does not shrink it to minutes.
    /// </summary>
    public DateTimeOffset? SummarySince { get; set; }

    /// <summary>Fleet score when the previous shift ended, to compare against now.</summary>
    public double? SummaryFleetScore { get; set; }

    /// <summary>Fleet score at the operator's most recent activity.</summary>
    public double LastFleetScore { get; set; }

    public int VisitCount { get; set; }
    public int VisitStreak { get; set; }
    public int BestVisitStreak { get; set; }
    public int Points { get; set; }
    public int IssuesReported { get; set; }
    public int IssuesAcknowledged { get; set; }
    public int IssuesResolved { get; set; }
}
