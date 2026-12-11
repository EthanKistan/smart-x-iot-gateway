using System.Security.Cryptography;

namespace SmartX.Api.Services;

/// <summary>
/// Encrypts attachments at rest with AES-256-CBC and authenticates them with HMAC-SHA256,
/// in encrypt-then-MAC order.
/// </summary>
/// <remarks>
/// <para>
/// On disk each attachment is <c>[16-byte IV][ciphertext][32-byte HMAC]</c>, where the HMAC
/// covers the IV and the ciphertext together. Nothing readable is ever written: a device
/// config lands on disk as ciphertext, so possession of the folder is not possession of the
/// WiFi credentials inside it.
/// </para>
/// <para>
/// Encrypt-then-MAC is the order that matters. On the way back out the tag is checked before
/// a single byte is decrypted, so a tampered file is rejected rather than fed through the
/// cipher. The comparison is constant-time, which is why <see cref="CryptographicOperations"/>
/// is used instead of <c>SequenceEqual</c>.
/// </para>
/// <para>
/// Both operations stream in 80 KB chunks, so a 25 MB log is never held in memory whole.
/// The encryption key and the MAC key are derived separately from one master key through
/// HKDF, because reusing a single key for two purposes is what breaks otherwise sound
/// constructions.
/// </para>
/// </remarks>
public sealed class AttachmentCipher
{
    private const int IvBytes = 16;
    private const int TagBytes = 32;
    private const int BufferBytes = 81920;

    private readonly byte[] _encryptionKey;
    private readonly byte[] _macKey;

    public AttachmentCipher(IConfiguration configuration, IHostEnvironment environment, ILogger<AttachmentCipher> logger)
    {
        var master = LoadOrCreateMasterKey(configuration, environment, logger);

        _encryptionKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, master, 32,
            salt: null, info: "smartx-attachment-encryption"u8.ToArray());
        _macKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, master, 32,
            salt: null, info: "smartx-attachment-mac"u8.ToArray());

        CryptographicOperations.ZeroMemory(master);
    }

    /// <summary>
    /// Encrypts <paramref name="source"/> into a new file and returns the plaintext length
    /// and its SHA-256, both measured on the way past.
    /// </summary>
    public async Task<(long Length, string Sha256)> EncryptToFileAsync(
        Stream source, string path, CancellationToken cancellationToken)
    {
        var iv = RandomNumberGenerator.GetBytes(IvBytes);

        using var aes = Aes.Create();
        aes.Key = _encryptionKey;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;

        using var hmac = new HMACSHA256(_macKey);
        using var sha = SHA256.Create();

        var length = 0L;

        await using (var file = new FileStream(
            path, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferBytes, useAsync: true))
        {
            // Bytes written to authenticated pass through to the file and into the HMAC.
            await using (var authenticated = new CryptoStream(file, hmac, CryptoStreamMode.Write, leaveOpen: true))
            {
                // The IV is stored in the clear but still authenticated.
                await authenticated.WriteAsync(iv, cancellationToken);

                using var encryptor = aes.CreateEncryptor();
                await using (var cipher = new CryptoStream(authenticated, encryptor, CryptoStreamMode.Write, leaveOpen: true))
                {
                    var buffer = new byte[BufferBytes];
                    int read;
                    while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
                    {
                        sha.TransformBlock(buffer, 0, read, null, 0);
                        length += read;
                        await cipher.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    }
                    await cipher.FlushFinalBlockAsync(cancellationToken);
                }
            }

            // Disposing the CryptoStream finalises the hash, so the tag is available now.
            await file.WriteAsync(hmac.Hash!, cancellationToken);
        }

        sha.TransformFinalBlock([], 0, 0);
        return (length, Convert.ToHexString(sha.Hash!));
    }

    /// <summary>
    /// Verifies the stored tag and, only if it matches, returns a stream that decrypts as it
    /// is read. Throws <see cref="CryptographicException"/> on a truncated or tampered file.
    /// </summary>
    public async Task<Stream> OpenDecryptedAsync(string path, CancellationToken cancellationToken)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferBytes, useAsync: true);

        try
        {
            if (file.Length < IvBytes + TagBytes)
            {
                throw new CryptographicException("The stored attachment is truncated.");
            }

            var iv = new byte[IvBytes];
            await file.ReadExactlyAsync(iv, cancellationToken);

            await VerifyTagAsync(file, cancellationToken);

            file.Position = IvBytes;

            var aes = Aes.Create();
            aes.Key = _encryptionKey;
            aes.IV = iv;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;

            // Stop the cipher short of the trailing tag; it is not ciphertext.
            var ciphertextLength = file.Length - IvBytes - TagBytes;
            var bounded = new BoundedStream(file, ciphertextLength);

            return new CryptoStream(bounded, aes.CreateDecryptor(), CryptoStreamMode.Read, leaveOpen: false);
        }
        catch
        {
            await file.DisposeAsync();
            throw;
        }
    }

    private async Task VerifyTagAsync(FileStream file, CancellationToken cancellationToken)
    {
        using var hmac = new HMACSHA256(_macKey);

        file.Position = 0;
        var authenticatedLength = file.Length - TagBytes;
        var buffer = new byte[BufferBytes];
        var remaining = authenticatedLength;

        while (remaining > 0)
        {
            var toRead = (int)Math.Min(buffer.Length, remaining);
            var read = await file.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken);
            if (read == 0) throw new CryptographicException("The stored attachment is truncated.");

            hmac.TransformBlock(buffer, 0, read, null, 0);
            remaining -= read;
        }

        hmac.TransformFinalBlock([], 0, 0);

        var stored = new byte[TagBytes];
        await file.ReadExactlyAsync(stored, cancellationToken);

        if (!CryptographicOperations.FixedTimeEquals(stored, hmac.Hash!))
        {
            throw new CryptographicException("The stored attachment failed its integrity check.");
        }
    }

    private static byte[] LoadOrCreateMasterKey(
        IConfiguration configuration, IHostEnvironment environment, ILogger logger)
    {
        var configured = configuration["Attachments:MasterKey"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Convert.FromBase64String(configured);
        }

        // No key supplied, so keep a generated one on disk. Without this a restart would
        // orphan every previously uploaded file.
        var keyPath = Path.Combine(environment.ContentRootPath, "App_Data", "attachment-key.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(keyPath)!);

        if (File.Exists(keyPath)) return File.ReadAllBytes(keyPath);

        var generated = RandomNumberGenerator.GetBytes(32);
        File.WriteAllBytes(keyPath, generated);

        logger.LogWarning(
            "No Attachments:MasterKey configured. Generated a development key at {Path}. " +
            "A real deployment should supply the key through configuration or a secret store.",
            keyPath);

        return generated;
    }

    /// <summary>Read-only view over the first <c>limit</c> bytes remaining in a stream.</summary>
    private sealed class BoundedStream(Stream inner, long limit) : Stream
    {
        private readonly long _limit = limit;
        private long _remaining = limit;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _limit;

        public override long Position
        {
            get => _limit - _remaining;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_remaining <= 0) return 0;
            var read = inner.Read(buffer, offset, (int)Math.Min(count, _remaining));
            _remaining -= read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_remaining <= 0) return 0;
            var slice = buffer[..(int)Math.Min(buffer.Length, _remaining)];
            var read = await inner.ReadAsync(slice, cancellationToken);
            _remaining -= read;
            return read;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
