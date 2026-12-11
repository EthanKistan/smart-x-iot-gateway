using System.Security.Cryptography;
using SmartX.Api.Data;
using SmartX.Core.Models;

namespace SmartX.Api.Services;

/// <summary>
/// Persists device configuration files, deployment photos and hardware logs.
/// The upload streams from the multipart section straight through
/// <see cref="AttachmentCipher"/> to disk, encrypting and hashing on the way past, so a large
/// log costs an 80 KB copy buffer rather than its own size in memory and never touches the
/// disk in readable form.
/// </summary>
public sealed class AttachmentStore
{
    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".json", ".yaml", ".yml", ".toml", ".ini", ".cfg", ".conf", ".txt", ".log", ".csv",
        ".png", ".jpg", ".jpeg", ".webp", ".bin", ".hex", ".pem"
    };

    private const long MaxBytes = 25L * 1024 * 1024;

    private readonly string _root;
    private readonly AttachmentCipher _cipher;
    private readonly GatewayStore _store;
    // Keyed by attachment id. The MAC is carried so a whole device can be purged in one pass
    // without going back to the database for the mapping.
    private readonly Dictionary<string, (string Path, string Mac, DeviceAttachment Meta)> _index = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public AttachmentStore(IHostEnvironment environment, AttachmentCipher cipher, GatewayStore store)
    {
        _cipher = cipher;
        _store = store;
        _root = Path.Combine(environment.ContentRootPath, "App_Data", "attachments");
        Directory.CreateDirectory(_root);
    }

    /// <summary>Rebuilds the id-to-file index from the database after a restart.</summary>
    public async Task RestoreIndexAsync(CancellationToken cancellationToken = default)
    {
        var records = await _store.LoadAttachmentsAsync(cancellationToken);

        lock (_gate)
        {
            foreach (var record in records)
            {
                _index[record.Id] = (record.StoredPath, record.MacAddress, new DeviceAttachment
                {
                    Id = record.Id,
                    FileName = record.FileName,
                    ContentType = record.ContentType,
                    SizeBytes = record.SizeBytes,
                    UploadedAt = record.UploadedAt,
                    Sha256 = record.Sha256
                });
            }
        }
    }

    public static long MaxUploadBytes => MaxBytes;

    /// <summary>Whether a file name would be accepted, for checking before any bytes are read.</summary>
    public static bool IsAccepted(string? fileName, out string reason)
    {
        var safeName = Path.GetFileName(fileName ?? "");
        var extension = Path.GetExtension(safeName);

        if (string.IsNullOrWhiteSpace(safeName) || !AllowedExtensions.Contains(extension))
        {
            reason = $"'{extension}' is not an accepted attachment type for a device profile.";
            return false;
        }

        reason = "";
        return true;
    }

    /// <summary>
    /// Encrypts one uploaded file straight from the request stream to disk.
    /// </summary>
    /// <remarks>
    /// The caller hands over the multipart section's own body, read off the socket as it
    /// arrives. Nothing is buffered first — not into memory, and not into ASP.NET's form temp
    /// file, which is where an <c>IFormFile</c> parameter would have put the plaintext. The
    /// size cap is enforced while streaming, so an oversized upload is cut off at 25 MB
    /// rather than read in full and then refused.
    /// </remarks>
    public async Task<DeviceAttachment> SaveAsync(
        SensorProfile profile, Stream source, string? fileName, CancellationToken cancellationToken)
    {
        if (!IsAccepted(fileName, out var reason)) throw new InvalidOperationException(reason);

        // Never trust the client-supplied path; keep only the leaf name.
        var safeName = Path.GetFileName(fileName!);

        // The type comes from the extension that was just allowed, not from the client's header,
        // so a .txt cannot be served back as text/html.
        if (!ContentTypes.TryGetContentType(safeName, out var contentType)) contentType = "application/octet-stream";

        var id = Guid.NewGuid().ToString("N");

        // The stored name carries no extension: the file on disk is ciphertext, not a .json.
        var storedPath = Path.Combine(_root, id + ".enc");

        long length;
        string hash;

        try
        {
            await using var limited = new LimitedReadStream(source, MaxBytes);
            (length, hash) = await _cipher.EncryptToFileAsync(limited, storedPath, cancellationToken);

            if (length == 0) throw new InvalidOperationException("The uploaded file is empty.");
        }
        catch
        {
            // A cut-off or refused upload leaves no partial ciphertext behind.
            TryDelete(storedPath);
            throw;
        }

        var attachment = new DeviceAttachment
        {
            Id = id,
            FileName = safeName,
            ContentType = contentType,
            SizeBytes = length,
            UploadedAt = DateTimeOffset.UtcNow,
            Sha256 = hash
        };

        try
        {
            await _store.SaveAttachmentAsync(profile.MacAddress, attachment, storedPath, cancellationToken);
        }
        catch
        {
            TryDelete(storedPath);
            throw;
        }

        // Only visible once the row exists, so a restart never finds a file the index forgot.
        lock (_gate) _index[id] = (storedPath, profile.MacAddress, attachment);
        profile.Attach(attachment);

        return attachment;
    }

    private static readonly Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider ContentTypes = new();

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException)
        {
            // Left as an unreferenced orphan; it is ciphertext and nothing points at it.
        }
    }

    /// <summary>Passes reads through until a byte limit, then fails the upload instead of reading on.</summary>
    private sealed class LimitedReadStream(Stream inner, long limit) : Stream
    {
        private long _read;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Count(await inner.ReadAsync(buffer, cancellationToken));

        private int Count(int read)
        {
            _read += read;
            if (_read > limit)
            {
                throw new InvalidOperationException($"Attachments are capped at {limit / (1024 * 1024)} MB.");
            }
            return read;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>
    /// Decrypts an attachment for download. The tag is verified before any plaintext is
    /// produced, so a tampered file fails here rather than reaching the caller.
    /// </summary>
    public async Task<(Stream Stream, DeviceAttachment Meta)?> TryOpenAsync(
        string id, CancellationToken cancellationToken)
    {
        string path;
        DeviceAttachment meta;

        lock (_gate)
        {
            if (!_index.TryGetValue(id, out var entry) || !File.Exists(entry.Path)) return null;
            (path, _, meta) = entry;
        }

        var stream = await _cipher.OpenDecryptedAsync(path, cancellationToken);
        return (stream, meta);
    }

    /// <summary>
    /// Removes one attachment. The row goes first and is awaited, so the caller only hears
    /// "deleted" once it is; the file follows, and a file that cannot be removed is left as an
    /// unreachable orphan rather than a row pointing at nothing.
    /// </summary>
    public async Task<bool> DeleteAsync(SensorProfile profile, string id, CancellationToken cancellationToken = default)
    {
        string path;
        lock (_gate)
        {
            if (!_index.TryGetValue(id, out var entry) ||
                !string.Equals(entry.Mac, profile.MacAddress, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            path = entry.Path;
        }

        await _store.DeleteAttachmentAsync(id, cancellationToken);

        lock (_gate) _index.Remove(id);
        profile.DetachAttachment(id);

        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException)
        {
            // Locked by an in-flight download. The row is gone, so the file is unreachable.
        }

        return true;
    }

    /// <summary>
    /// Deletes every ciphertext file belonging to a device and forgets its index entries.
    /// </summary>
    /// <remarks>
    /// The database cascade removes the attachment rows, but it knows nothing about the files
    /// on disk. Without this, deregistering a device would leave its encrypted uploads behind
    /// permanently, unreachable through the UI because the device they belonged to is gone.
    /// </remarks>
    public int PurgeDevice(string macAddress)
    {
        var deleted = 0;

        lock (_gate)
        {
            var ids = _index
                .Where(kv => string.Equals(kv.Value.Mac, macAddress, StringComparison.OrdinalIgnoreCase))
                .Select(kv => kv.Key)
                .ToList();

            foreach (var id in ids)
            {
                if (!_index.Remove(id, out var entry)) continue;

                try
                {
                    if (File.Exists(entry.Path))
                    {
                        File.Delete(entry.Path);
                        deleted++;
                    }
                }
                catch (IOException)
                {
                    // A locked file should not fail the deregistration; the row is already gone.
                }
            }
        }

        return deleted;
    }
}
