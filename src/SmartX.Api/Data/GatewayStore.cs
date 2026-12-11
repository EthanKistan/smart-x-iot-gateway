using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using SmartX.Core.Engagement;
using SmartX.Core.Models;
using SmartX.Core.Streaming;

namespace SmartX.Api.Data;

/// <summary>
/// The seam between the in-memory gateway and SQLite.
/// </summary>
/// <remarks>
/// Telemetry is not written a row at a time. Readings land in a buffer and a background
/// flush writes them in batches, so the ingest path never waits on disk — at roughly nine
/// readings a second a per-row round trip would put a transaction in the way of every packet.
/// </remarks>
public sealed class GatewayStore(
    IDbContextFactory<GatewayDbContext> factory,
    ILogger<GatewayStore> logger)
{
    private readonly ConcurrentQueue<TelemetryRecord> _pending = new();
    private readonly ConcurrentQueue<IntegrityEventRecord> _pendingEvents = new();

    public int PendingWrites => _pending.Count + _pendingEvents.Count;

    public async Task InitialiseAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await db.Database.EnsureCreatedAsync(cancellationToken);
        await UpgradeToCascadingKeysAsync(db, cancellationToken);
        await CreateMissingTablesAsync(db, cancellationToken);
    }

    /// <summary>
    /// Adds any table the model has gained since the database was first created.
    /// </summary>
    /// <remarks>
    /// <c>EnsureCreated</c> does nothing once a database exists, so a gateway that has been
    /// running since before the engagement tables were added would never get them. Running the
    /// model's own create script with <c>IF NOT EXISTS</c> creates exactly what is missing and
    /// leaves everything already there, rows included, untouched.
    /// </remarks>
    private static async Task CreateMissingTablesAsync(GatewayDbContext db, CancellationToken cancellationToken)
    {
        var script = db.Database.GenerateCreateScript()
            .Replace("CREATE TABLE \"", "CREATE TABLE IF NOT EXISTS \"", StringComparison.Ordinal)
            .Replace("CREATE UNIQUE INDEX \"", "CREATE UNIQUE INDEX IF NOT EXISTS \"", StringComparison.Ordinal)
            .Replace("CREATE INDEX \"", "CREATE INDEX IF NOT EXISTS \"", StringComparison.Ordinal);

        var connection = db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken);
        }

        await ExecuteAsync(connection, script, cancellationToken);
    }

    /// <summary>
    /// Rebuilds the child tables with foreign keys if they were created before the cascade
    /// existed, preserving the rows already archived.
    /// </summary>
    /// <remarks>
    /// SQLite cannot add a constraint to an existing table, so the only way is to build a new
    /// table and copy across. The DDL comes from <c>GenerateCreateScript</c> rather than being
    /// written out by hand, so it cannot drift from the model. Orphan rows left behind by the
    /// old non-transactional delete are dropped on the way through — they would violate the
    /// new key anyway, and they refer to devices that no longer exist.
    /// </remarks>
    private static async Task UpgradeToCascadingKeysAsync(
        GatewayDbContext db, CancellationToken cancellationToken)
    {
        var hasKeys = await HasForeignKeysAsync(db, "Telemetry", cancellationToken);
        if (hasKeys) return;

        var connection = db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken);
        }

        // The rebuild has to run with enforcement off, or dropping the old tables trips the
        // very constraints being installed. PRAGMA cannot run inside a transaction.
        await ExecuteAsync(connection, "PRAGMA foreign_keys = OFF;", cancellationToken);

        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken))
        {
            // Renaming a table keeps its indexes attached under their original names, so
            // they have to go before the create script tries to make them again.
            await ExecuteAsync(connection, """
                ALTER TABLE "Sensors"     RENAME TO "Sensors_old";
                ALTER TABLE "Attachments" RENAME TO "Attachments_old";
                ALTER TABLE "Telemetry"   RENAME TO "Telemetry_old";

                DROP INDEX IF EXISTS "IX_Attachments_MacAddress";
                DROP INDEX IF EXISTS "IX_Telemetry_MacAddress_CapturedAt";
                """, cancellationToken, transaction);

            await ExecuteAsync(connection, db.Database.GenerateCreateScript(), cancellationToken, transaction);

            await ExecuteAsync(connection, """
                INSERT INTO "Sensors" SELECT * FROM "Sensors_old";

                INSERT INTO "Attachments"
                SELECT * FROM "Attachments_old"
                WHERE "MacAddress" IN (SELECT "MacAddress" FROM "Sensors");

                INSERT INTO "Telemetry"
                SELECT * FROM "Telemetry_old"
                WHERE "MacAddress" IN (SELECT "MacAddress" FROM "Sensors");

                DROP TABLE "Telemetry_old";
                DROP TABLE "Attachments_old";
                DROP TABLE "Sensors_old";
                """, cancellationToken, transaction);

            await transaction.CommitAsync(cancellationToken);
        }

        await ExecuteAsync(connection, "PRAGMA foreign_keys = ON;", cancellationToken);
    }

    private static async Task<bool> HasForeignKeysAsync(
        GatewayDbContext db, string table, CancellationToken cancellationToken)
    {
        var connection = db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken);
        }

        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA foreign_key_list(\"{table}\");";

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken);
    }

    private static async Task ExecuteAsync(
        System.Data.Common.DbConnection connection, string sql,
        CancellationToken cancellationToken, System.Data.Common.DbTransaction? transaction = null)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // ------------------------------------------------------------ registrations

    public async Task<List<SensorProfile>> LoadProfilesAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var sensors = await db.Sensors.AsNoTracking().ToListAsync(cancellationToken);
        var attachments = await db.Attachments.AsNoTracking().ToListAsync(cancellationToken);
        var byDevice = attachments.ToLookup(a => a.MacAddress, StringComparer.OrdinalIgnoreCase);

        var profiles = new List<SensorProfile>(sensors.Count);

        foreach (var record in sensors)
        {
            var profile = new SensorProfile
            {
                MacAddress = record.MacAddress,
                DisplayName = record.DisplayName,
                Location = record.Location,
                Category = (SensorCategory)record.Category,
                Metric = record.Metric,
                Unit = record.Unit,
                ExpectedMin = record.ExpectedMin,
                ExpectedMax = record.ExpectedMax,
                RegisteredAt = record.RegisteredAt,
                Notes = record.Notes
            };

            foreach (var a in byDevice[record.MacAddress])
            {
                profile.Attach(new DeviceAttachment
                {
                    Id = a.Id,
                    FileName = a.FileName,
                    ContentType = a.ContentType,
                    SizeBytes = a.SizeBytes,
                    UploadedAt = a.UploadedAt,
                    Sha256 = a.Sha256
                });
            }

            profiles.Add(profile);
        }

        return profiles;
    }

    public async Task SaveProfileAsync(SensorProfile profile, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var existing = await db.Sensors.FindAsync([profile.MacAddress], cancellationToken);
        var record = existing ?? new SensorRecord { MacAddress = profile.MacAddress };

        record.DisplayName = profile.DisplayName;
        record.Location = profile.Location;
        record.Category = (int)profile.Category;
        record.Metric = profile.Metric;
        record.Unit = profile.Unit;
        record.ExpectedMin = profile.ExpectedMin;
        record.ExpectedMax = profile.ExpectedMax;
        record.RegisteredAt = profile.RegisteredAt;
        record.Notes = profile.Notes;

        if (existing is null) db.Sensors.Add(record);
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Deletes a device and everything hanging off it.
    /// </summary>
    /// <remarks>
    /// The child rows go through the database's own cascade rather than three separate
    /// statements, so a crash part-way through cannot leave telemetry pointing at a device
    /// that no longer exists. The whole thing runs in one transaction.
    /// </remarks>
    public async Task<DeviceDeletion> DeleteProfileAsync(
        string macAddress, CancellationToken cancellationToken = default)
    {
        // Drop anything still sitting in the flush buffer for this device first. Now that the
        // foreign key exists, a late flush would fail outright — and the reading is worthless
        // once the device is gone.
        var discarded = DiscardPending(macAddress);

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var telemetryRows = await db.Telemetry
            .Where(t => t.MacAddress == macAddress)
            .LongCountAsync(cancellationToken);

        var attachmentRows = await db.Attachments
            .Where(a => a.MacAddress == macAddress)
            .LongCountAsync(cancellationToken);

        // One delete. The cascade takes the attachments and the telemetry with it.
        var removed = await db.Sensors
            .Where(s => s.MacAddress == macAddress)
            .ExecuteDeleteAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        return new DeviceDeletion(removed > 0, attachmentRows, telemetryRows, discarded);
    }

    /// <summary>
    /// Removes buffered readings for one device. <see cref="ConcurrentQueue{T}"/> has no
    /// targeted removal, so this drains it and re-enqueues the survivors — the buffer only
    /// ever holds about two seconds of readings, so it is a few dozen items at most.
    /// </summary>
    private int DiscardPending(string macAddress)
    {
        var keep = new List<TelemetryRecord>(_pending.Count);
        var discarded = 0;

        while (_pending.TryDequeue(out var record))
        {
            if (string.Equals(record.MacAddress, macAddress, StringComparison.OrdinalIgnoreCase))
            {
                discarded++;
            }
            else
            {
                keep.Add(record);
            }
        }

        foreach (var record in keep) _pending.Enqueue(record);

        // Anomaly events for the device are worthless once it is gone, and would fail the key.
        var keepEvents = new List<IntegrityEventRecord>(_pendingEvents.Count);
        while (_pendingEvents.TryDequeue(out var pendingEvent))
        {
            if (!string.Equals(pendingEvent.MacAddress, macAddress, StringComparison.OrdinalIgnoreCase))
            {
                keepEvents.Add(pendingEvent);
            }
        }
        foreach (var pendingEvent in keepEvents) _pendingEvents.Enqueue(pendingEvent);

        return discarded;
    }

    // ------------------------------------------------------------ attachments

    public async Task SaveAttachmentAsync(
        string macAddress, DeviceAttachment attachment, string storedPath,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        db.Attachments.Add(new AttachmentRecord
        {
            Id = attachment.Id,
            MacAddress = macAddress,
            FileName = attachment.FileName,
            ContentType = attachment.ContentType,
            SizeBytes = attachment.SizeBytes,
            UploadedAt = attachment.UploadedAt,
            Sha256 = attachment.Sha256,
            StoredPath = storedPath
        });

        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<List<AttachmentRecord>> LoadAttachmentsAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.Attachments.AsNoTracking().ToListAsync(cancellationToken);
    }

    public async Task DeleteAttachmentAsync(string id, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await db.Attachments.Where(a => a.Id == id).ExecuteDeleteAsync(cancellationToken);
    }

    // ------------------------------------------------------------ telemetry archive

    /// <summary>Buffers a reading. Returns immediately; the flush loop does the writing.</summary>
    public void Record(string macAddress, double value, string unit, DateTimeOffset capturedAt)
    {
        _pending.Enqueue(new TelemetryRecord
        {
            MacAddress = macAddress,
            Value = value,
            Unit = unit,
            CapturedAt = capturedAt
        });
    }

    /// <summary>Buffers an anomaly the engine scored; flushed alongside the telemetry.</summary>
    public void RecordEvent(IntegrityEvent integrityEvent)
    {
        _pendingEvents.Enqueue(new IntegrityEventRecord
        {
            MacAddress = integrityEvent.MacAddress,
            AtUnixMs = integrityEvent.At.ToUnixTimeMilliseconds(),
            Value = integrityEvent.Value,
            ZScore = integrityEvent.ZScore,
            EnvelopeBreach = integrityEvent.EnvelopeBreach,
            ScoreAfter = integrityEvent.ScoreAfter
        });
    }

    public async Task<int> FlushAsync(CancellationToken cancellationToken = default)
    {
        // Separate writes, so a bad event row cannot take the telemetry batch down with it.
        await FlushEventsAsync(cancellationToken);

        if (_pending.IsEmpty) return 0;

        var batch = new List<TelemetryRecord>(_pending.Count);
        while (_pending.TryDequeue(out var record)) batch.Add(record);
        if (batch.Count == 0) return 0;

        return await WriteArchiveBatchAsync(batch, db => db.Telemetry, "telemetry rows", cancellationToken);
    }

    /// <summary>
    /// Inserts a batch of archive rows in one transaction, and if the insert fails, retries
    /// once with only the rows whose device still exists.
    /// </summary>
    /// <remarks>
    /// The usual cause of a failed batch is a device deregistered between a reading being
    /// buffered and the flush: its rows now break the foreign key. Without the retry, that one
    /// device's stray rows would cost every other device its last two seconds of history.
    /// </remarks>
    private async Task<int> WriteArchiveBatchAsync<TRecord>(
        List<TRecord> batch, Func<GatewayDbContext, DbSet<TRecord>> set, string what, CancellationToken cancellationToken)
        where TRecord : class, IArchiveRow
    {
        try
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            set(db).AddRange(batch);
            await db.SaveChangesAsync(cancellationToken);
            return batch.Count;
        }
        catch (DbUpdateException first)
        {
            try
            {
                await using var db = await factory.CreateDbContextAsync(cancellationToken);
                var registered = (await db.Sensors.Select(s => s.MacAddress).ToListAsync(cancellationToken))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                var keep = batch.Where(r => registered.Contains(r.MacAddress)).ToList();
                var dropped = batch.Count - keep.Count;

                if (dropped == 0 || keep.Count == 0)
                {
                    // Not an orphan problem, or nothing left to save: report the original failure.
                    logger.LogError(first, "Failed to archive {Count} {What}.", batch.Count, what);
                    return 0;
                }

                foreach (var row in keep) row.Id = 0;
                set(db).AddRange(keep);
                await db.SaveChangesAsync(cancellationToken);

                logger.LogWarning("Archived {Kept} {What}; dropped {Dropped} for devices that were deregistered.",
                    keep.Count, what, dropped);
                return keep.Count;
            }
            catch (DbUpdateException retry)
            {
                // Losing archive rows must not take the gateway down; the live path is unaffected.
                logger.LogError(retry, "Failed to archive {Count} {What}, even after dropping orphans.", batch.Count, what);
                return 0;
            }
        }
    }

    public async Task<long> CountTelemetryAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.Telemetry.LongCountAsync(cancellationToken);
    }

    /// <summary>Newest-first archive slice, used to warm the in-memory window after a restart.</summary>
    public async Task<List<TelemetryRecord>> LoadRecentAsync(
        string macAddress, int take, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        // Ordered by the identity column: rows are appended in arrival order, and SQLite cannot
        // order by a DateTimeOffset column inside a query.
        return await db.Telemetry.AsNoTracking()
            .Where(t => t.MacAddress == macAddress)
            .OrderByDescending(t => t.Id)
            .Take(take)
            .ToListAsync(cancellationToken);
    }

    /// <summary>The newest archived telemetry row id, or 0 when the archive is empty.</summary>
    public async Task<long> MaxTelemetryIdAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.Telemetry.MaxAsync(t => (long?)t.Id, cancellationToken) ?? 0;
    }

    /// <summary>
    /// A device's archived readings up to row <paramref name="upToId"/>, at most
    /// <paramref name="take"/> of the newest, returned oldest first. Used to fill the history
    /// trees at startup; the id cut-off keeps out rows that also arrived live.
    /// </summary>
    public async Task<List<TimelinePoint>> LoadHistoryAsync(
        string macAddress, long upToId, int take, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var rows = await db.Telemetry.AsNoTracking()
            .Where(t => t.MacAddress == macAddress && t.Id <= upToId)
            .OrderByDescending(t => t.Id)
            .Take(take)
            .Select(t => new { t.CapturedAt, t.Value })
            .ToListAsync(cancellationToken);

        var points = new List<TimelinePoint>(rows.Count);
        for (var i = rows.Count - 1; i >= 0; i--)
        {
            if (double.IsFinite(rows[i].Value)) points.Add(new TimelinePoint(rows[i].CapturedAt, rows[i].Value));
        }
        return points;
    }

    private async Task FlushEventsAsync(CancellationToken cancellationToken)
    {
        if (_pendingEvents.IsEmpty) return;

        var batch = new List<IntegrityEventRecord>(_pendingEvents.Count);
        while (_pendingEvents.TryDequeue(out var record)) batch.Add(record);
        if (batch.Count == 0) return;

        await WriteArchiveBatchAsync(batch, db => db.IntegrityEvents, "anomaly events", cancellationToken);
    }

    // ------------------------------------------------------------ integrity state

    public async Task<List<IntegrityStateRecord>> LoadIntegrityStatesAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.IntegrityStates.AsNoTracking().ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Upserts every node's scoring state in one transaction. States for nodes that have been
    /// deregistered since the snapshot was taken are skipped rather than failing the key.
    /// </summary>
    public async Task<int> SaveIntegrityStatesAsync(
        IReadOnlyList<IntegrityStateSnapshot> states, CancellationToken cancellationToken = default)
    {
        if (states.Count == 0) return 0;

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var registered = (await db.Sensors.Select(s => s.MacAddress).ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var existing = await db.IntegrityStates.ToDictionaryAsync(
            s => s.MacAddress, StringComparer.OrdinalIgnoreCase, cancellationToken);

        var written = 0;
        foreach (var state in states)
        {
            if (!registered.Contains(state.MacAddress)) continue;

            if (!existing.TryGetValue(state.MacAddress, out var record))
            {
                record = new IntegrityStateRecord { MacAddress = state.MacAddress };
                db.IntegrityStates.Add(record);
            }

            record.Score = state.Score;
            record.CleanStreak = state.CleanStreak;
            record.BestStreak = state.BestStreak;
            record.AnomalyCount = state.AnomalyCount;
            record.TotalPackets = state.TotalPackets;
            record.LastSeen = state.LastSeen;
            written++;
        }

        await db.SaveChangesAsync(cancellationToken);
        return written;
    }

    /// <summary>Anomalies per device since a moment, for the "while you were away" summary.</summary>
    public async Task<List<(string MacAddress, int Anomalies, int Breaches)>> EventsSinceAsync(
        DateTimeOffset since, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var sinceMs = since.ToUnixTimeMilliseconds();

        var rows = await db.IntegrityEvents.AsNoTracking()
            .Where(e => e.AtUnixMs > sinceMs)
            .GroupBy(e => e.MacAddress)
            .Select(g => new { g.Key, Anomalies = g.Count(), Breaches = g.Count(x => x.EnvelopeBreach) })
            .ToListAsync(cancellationToken);

        return rows.Select(r => (r.Key, r.Anomalies, r.Breaches)).ToList();
    }

    // ------------------------------------------------------------ issues

    public async Task<List<IssueRecord>> LoadIssuesAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.Issues.AsNoTracking().ToListAsync(cancellationToken);
    }

    public async Task SaveIssueAsync(OperatorIssue issue, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var record = await db.Issues.FindAsync([issue.Id], cancellationToken);
        if (record is null)
        {
            record = new IssueRecord { Id = issue.Id };
            db.Issues.Add(record);
        }

        record.MacAddress = issue.MacAddress;
        record.Title = issue.Title;
        record.Details = issue.Details;
        record.Severity = (int)issue.Severity;
        record.Status = (int)issue.Status;
        record.ReportedBy = issue.ReportedBy;
        record.ReportedAt = issue.ReportedAt;
        record.AcknowledgedBy = issue.AcknowledgedBy;
        record.AcknowledgedAt = issue.AcknowledgedAt;
        record.ResolvedBy = issue.ResolvedBy;
        record.ResolvedAt = issue.ResolvedAt;
        record.Resolution = issue.Resolution;

        await db.SaveChangesAsync(cancellationToken);
    }

    // ------------------------------------------------------------ operators

    public async Task<List<OperatorRecord>> LoadOperatorsAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.Operators.AsNoTracking().ToListAsync(cancellationToken);
    }

    public async Task SaveOperatorAsync(OperatorRecord operatorRecord, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var exists = await db.Operators.AnyAsync(o => o.Name == operatorRecord.Name, cancellationToken);
        if (exists) db.Operators.Update(operatorRecord);
        else db.Operators.Add(operatorRecord);

        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Reports whether the connection is actually enforcing foreign keys. SQLite treats the
    /// constraints as advisory unless the pragma is on for the connection, so a schema that
    /// declares a cascade is not proof that one happens.
    /// </summary>
    public async Task<(bool ForeignKeysEnforced, List<string> Tables)> IntegrityAsync(
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var connection = db.Database.GetDbConnection();
        await connection.OpenAsync(cancellationToken);

        await using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys;";
        var enforced = Convert.ToInt64(await pragma.ExecuteScalarAsync(cancellationToken)) == 1;

        await using var schema = connection.CreateCommand();
        schema.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name;";
        var tables = new List<string>();
        await using var reader = await schema.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) tables.Add(reader.GetString(0));

        return (enforced, tables);
    }

    public async Task<Dictionary<string, long>> CountByDeviceAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        return await db.Telemetry.AsNoTracking()
            .GroupBy(t => t.MacAddress)
            .Select(g => new { g.Key, Count = g.LongCount() })
            .ToDictionaryAsync(x => x.Key, x => x.Count, cancellationToken);
    }
}
