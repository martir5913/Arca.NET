using Arca.Core.Entities;
using Konscious.Security.Cryptography;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Arca.Core.Services;

public sealed record VaultExportData
{
    public required int Version { get; init; }
    public required DateTime ExportedAt { get; init; }
    public required string ExportedFrom { get; init; }
    public required List<ExportedSecret> Secrets { get; init; }
    public required List<ExportedApiKey> ApiKeys { get; init; }
}

public sealed record ExportedSecret
{
    public required string Key { get; init; }
    public required string Value { get; init; }
    public string? Folder { get; init; }
    public string? Description { get; init; }
    public string? Environment { get; init; }
    public List<string>? Tags { get; init; }
    public required DateTime CreatedAt { get; init; }
}

public sealed record ExportedApiKey
{
    public required string Name { get; init; }
    public string? Description { get; init; }
    public required DateTime CreatedAt { get; init; }
    public required string AccessLevel { get; init; }
    public required List<string> AllowedSecrets { get; init; }
    public List<string>? AllowedPrefixes { get; init; }
    public required bool CanList { get; init; }
    public List<string>? AllowedWindowsUsers { get; init; }
}

public sealed class ImportOptions
{
    public bool OverwriteExisting { get; set; } = false;
    public bool ImportApiKeys { get; set; } = true;
}

public sealed class ImportResult
{
    public bool Success { get; init; }
    public int SecretsImported { get; init; }
    public int SecretsSkipped { get; init; }
    public int ApiKeysImported { get; init; }
    public int ApiKeysSkipped { get; init; }
    public string? Error { get; init; }

    public static ImportResult Succeeded(int secretsImported, int secretsSkipped, int apiKeysImported, int apiKeysSkipped)
        => new()
        {
            Success = true,
            SecretsImported = secretsImported,
            SecretsSkipped = secretsSkipped,
            ApiKeysImported = apiKeysImported,
            ApiKeysSkipped = apiKeysSkipped
        };

    public static ImportResult Failed(string error)
        => new() { Success = false, Error = error };
}

public sealed class VaultExportService
{
    private const string MagicHeader = "ARCAEXPORT";
    private const int CurrentVersion = 3; // v3: Argon2id + AES-256-GCM con AAD en cabecera
    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeySize = 32;

    private const int MaxCiphertextBytes = 50 * 1024 * 1024;   // 50 MB máximo
    private const int MaxDecompressedBytes = 100 * 1024 * 1024; // 100 MB máximo (protección contra zip bomb)

    private const int Argon2Parallelism = 4;
    private const int Argon2MemorySize = 65536;
    private const int Argon2Iterations = 3;

    public async Task ExportAsync(
        IEnumerable<SecretEntry> secrets,
        IEnumerable<ApiKeyEntry> apiKeys,
        string exportPassword,
        string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(exportPassword);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        var exportData = new VaultExportData
        {
            Version = CurrentVersion,
            ExportedAt = DateTime.UtcNow,
            ExportedFrom = Environment.MachineName,
            Secrets = secrets.Select(s => new ExportedSecret
            {
                Key = s.Key,
                Value = s.Value,
                Folder = s.Folder,
                Description = s.Description,
                Environment = s.Environment,
                Tags = s.Tags,
                CreatedAt = s.CreatedAt
            }).ToList(),
            ApiKeys = apiKeys.Select(k => new ExportedApiKey
            {
                Name = k.Name,
                Description = k.Description,
                CreatedAt = k.CreatedAt,
                AccessLevel = k.Permissions.Level.ToString(),
                AllowedSecrets = k.Permissions.AllowedSecrets,
                AllowedPrefixes = k.Permissions.AllowedPrefixes,
                CanList = k.Permissions.CanList,
                AllowedWindowsUsers = k.Permissions.AllowedWindowsUsers
            }).ToList()
        };

        byte[]? jsonBytes = null;
        byte[]? compressedData = null;
        byte[]? key = null;

        try
        {
            jsonBytes = JsonSerializer.SerializeToUtf8Bytes(exportData, new JsonSerializerOptions { WriteIndented = false });

            using var compressedStream = new MemoryStream();
            await using (var gzip = new GZipStream(compressedStream, CompressionLevel.Optimal, leaveOpen: true))
            {
                await gzip.WriteAsync(jsonBytes);
            }
            compressedData = compressedStream.ToArray();

            var salt = RandomNumberGenerator.GetBytes(SaltSize);
            key = DeriveKeyArgon2id(exportPassword, salt);

            var nonce = RandomNumberGenerator.GetBytes(NonceSize);
            var tag = new byte[TagSize];
            var ciphertext = new byte[compressedData.Length];
            var aad = BuildHeaderAad(CurrentVersion, salt, nonce);

            using var aes = new AesGcm(key, TagSize);
            aes.Encrypt(nonce, compressedData, ciphertext, tag, aad);

            var tempPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
            try
            {
                await using (var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                await using (var writer = new BinaryWriter(fileStream))
                {
                    writer.Write(Encoding.ASCII.GetBytes(MagicHeader));
                    writer.Write(CurrentVersion);
                    writer.Write(salt);
                    writer.Write(nonce);
                    writer.Write(tag);
                    writer.Write(ciphertext.Length);
                    writer.Write(ciphertext);
                    writer.Flush();
                    fileStream.Flush(flushToDisk: true);
                }

                File.Move(tempPath, filePath, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                throw;
            }
        }
        finally
        {
            if (jsonBytes != null) CryptographicOperations.ZeroMemory(jsonBytes);
            if (compressedData != null) CryptographicOperations.ZeroMemory(compressedData);
            if (key != null) CryptographicOperations.ZeroMemory(key);
        }
    }

    public async Task<VaultExportData?> LoadExportFileAsync(string filePath, string exportPassword)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(exportPassword);

        if (!File.Exists(filePath))
            return null;

        await using var fileStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var reader = new BinaryReader(fileStream);

        var magicBytes = reader.ReadBytes(MagicHeader.Length);
        if (magicBytes.Length != MagicHeader.Length || Encoding.ASCII.GetString(magicBytes) != MagicHeader)
            throw new InvalidDataException("Invalid export file format.");

        var version = reader.ReadInt32();
        if (version < 1 || version > CurrentVersion)
            throw new InvalidDataException($"Export file version {version} is not supported.");

        var salt = reader.ReadBytes(SaltSize);
        var nonce = reader.ReadBytes(NonceSize);
        var tag = reader.ReadBytes(TagSize);
        if (salt.Length != SaltSize || nonce.Length != NonceSize || tag.Length != TagSize)
            throw new InvalidDataException("Corrupted export file header.");

        var ciphertextLength = reader.ReadInt32();
        if (ciphertextLength <= 0 || ciphertextLength > MaxCiphertextBytes)
            throw new InvalidDataException($"Invalid export payload size: {ciphertextLength} bytes.");

        var ciphertext = reader.ReadBytes(ciphertextLength);
        if (ciphertext.Length != ciphertextLength)
            throw new InvalidDataException("Truncated export file payload.");

        byte[]? key = null;
        byte[]? plaintext = null;
        byte[]? jsonBytes = null;

        try
        {
            key = version >= 2
                ? DeriveKeyArgon2id(exportPassword, salt)
                : DeriveKeyPbkdf2Legacy(exportPassword, salt);

            plaintext = new byte[ciphertext.Length];
            var aad = version >= 3 ? BuildHeaderAad(version, salt, nonce) : null;

            try
            {
                using var aes = new AesGcm(key, TagSize);
                aes.Decrypt(nonce, ciphertext, tag, plaintext, aad);
            }
            catch (AuthenticationTagMismatchException)
            {
                throw new InvalidOperationException("Invalid password or corrupted file.");
            }

            using var compressedStream = new MemoryStream(plaintext);
            using var decompressedStream = new MemoryStream();
            await using (var gzip = new GZipStream(compressedStream, CompressionMode.Decompress))
            {
                var buffer = new byte[81920];
                int read;
                long totalRead = 0;

                while ((read = await gzip.ReadAsync(buffer)) > 0)
                {
                    totalRead += read;
                    if (totalRead > MaxDecompressedBytes)
                        throw new InvalidDataException("Export file exceeds maximum allowed decompressed size.");

                    await decompressedStream.WriteAsync(buffer.AsMemory(0, read));
                }
            }

            jsonBytes = decompressedStream.ToArray();
            return JsonSerializer.Deserialize<VaultExportData>(jsonBytes);
        }
        finally
        {
            if (key != null) CryptographicOperations.ZeroMemory(key);
            if (plaintext != null) CryptographicOperations.ZeroMemory(plaintext);
            if (jsonBytes != null) CryptographicOperations.ZeroMemory(jsonBytes);
        }
    }

    public async Task<bool> IsValidExportFileAsync(string filePath)
    {
        if (!File.Exists(filePath))
            return false;

        try
        {
            await using var fileStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var reader = new BinaryReader(fileStream);
            var magic = Encoding.ASCII.GetString(reader.ReadBytes(MagicHeader.Length));
            return magic == MagicHeader;
        }
        catch
        {
            return false;
        }
    }

    private static byte[] BuildHeaderAad(int version, byte[] salt, byte[] nonce)
    {
        var magicBytes = Encoding.ASCII.GetBytes(MagicHeader);
        var aad = new byte[magicBytes.Length + sizeof(int) + salt.Length + nonce.Length];
        var offset = 0;

        Buffer.BlockCopy(magicBytes, 0, aad, offset, magicBytes.Length);
        offset += magicBytes.Length;

        BinaryPrimitives.WriteInt32LittleEndian(aad.AsSpan(offset, sizeof(int)), version);
        offset += sizeof(int);

        Buffer.BlockCopy(salt, 0, aad, offset, salt.Length);
        offset += salt.Length;

        Buffer.BlockCopy(nonce, 0, aad, offset, nonce.Length);
        return aad;
    }

    private static byte[] DeriveKeyArgon2id(string password, byte[] salt)
    {
        var passwordBytes = Encoding.UTF8.GetBytes(password);
        try
        {
            using var argon2 = new Argon2id(passwordBytes)
            {
                Salt = salt,
                DegreeOfParallelism = Argon2Parallelism,
                MemorySize = Argon2MemorySize,
                Iterations = Argon2Iterations
            };
            return argon2.GetBytes(KeySize);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
        }
    }

    private static byte[] DeriveKeyPbkdf2Legacy(string password, byte[] salt)
    {
        var passwordBytes = Encoding.UTF8.GetBytes(password);
        try
        {
            return Rfc2898DeriveBytes.Pbkdf2(passwordBytes, salt, 100000, HashAlgorithmName.SHA256, KeySize);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
        }
    }
}
