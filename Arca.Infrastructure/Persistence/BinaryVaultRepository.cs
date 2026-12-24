using Arca.Core.Entities;
using Arca.Core.Interfaces;
using Arca.Infrastructure.Security;
using System.Buffers.Binary;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;

namespace Arca.Infrastructure.Persistence;

public sealed class BinaryVaultRepository : IVaultRepository
{
    private static readonly byte[] MagicNumber = "ARCA"u8.ToArray();
    private static readonly byte[] ApiKeysMagicV2 = "AKV2"u8.ToArray();

    private const int CurrentVaultVersion = 2; // v2: cabecera autenticada con AAD + subclave HKDF
    private const int CurrentApiKeysVersion = 2;
    private const int HeaderSize = 4 + 4 + 16 + 8; // Magic + Version + Salt + CreatedAt
    private const int MaxPayloadSizeBytes = 50 * 1024 * 1024; // 50 MB

    private const string VaultSecretsPurpose = "arca-v2-vault-secrets";
    private const string VaultApiKeysPurpose = "arca-v2-vault-apikeys";

    private readonly IAesGcmService _aesGcmService;
    private readonly string _vaultPath;
    private readonly string _apiKeysPath;
    private readonly SemaphoreSlim _ioLock = new(1, 1);

    public BinaryVaultRepository(IAesGcmService aesGcmService, string? vaultPath = null)
    {
        _aesGcmService = aesGcmService;
        _vaultPath = vaultPath ?? GetDefaultVaultPath();
        _apiKeysPath = Path.ChangeExtension(_vaultPath, ".keys");
    }

    public bool VaultExists() => File.Exists(_vaultPath);

    public string GetVaultPath() => _vaultPath;

    public async Task CreateVaultAsync(VaultMetadata metadata, byte[] derivedKey)
    {
        await _ioLock.WaitAsync();
        try
        {
            var directory = Path.GetDirectoryName(_vaultPath);
            if (!string.IsNullOrEmpty(directory))
            {
                EnsureSecureDirectory(directory);
            }

            var v2Metadata = metadata with { Version = CurrentVaultVersion };
            var headerBytes = BuildVaultHeader(v2Metadata);

            var emptySecrets = Array.Empty<SecretEntry>();
            byte[]? payload = null;
            byte[]? subKey = null;

            try
            {
                payload = JsonSerializer.SerializeToUtf8Bytes(emptySecrets);
                subKey = KeyDerivationService.DeriveSubKey(derivedKey, VaultSecretsPurpose);
                var encryptedPayload = _aesGcmService.Encrypt(payload, subKey, headerBytes);

                await WriteAtomicallyAsync(_vaultPath, writer =>
                {
                    writer.Write(headerBytes);
                    writer.Write(encryptedPayload.Length);
                    writer.Write(encryptedPayload);
                });
            }
            finally
            {
                if (payload != null) CryptographicOperations.ZeroMemory(payload);
                if (subKey != null) CryptographicOperations.ZeroMemory(subKey);
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<VaultMetadata?> LoadMetadataAsync()
    {
        if (!VaultExists())
            return null;

        await _ioLock.WaitAsync();
        try
        {
            return await LoadMetadataInternalAsync();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<IReadOnlyList<SecretEntry>> LoadSecretsAsync(byte[] derivedKey)
    {
        if (!VaultExists())
            return [];

        await _ioLock.WaitAsync();
        try
        {
            await using var stream = new FileStream(_vaultPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var reader = new BinaryReader(stream);

            var headerBytes = reader.ReadBytes(HeaderSize);
            if (headerBytes.Length != HeaderSize)
                throw new InvalidDataException("El encabezado del vault está incompleto o corrupto.");

            var metadata = ParseVaultHeader(headerBytes);

            var payloadLength = reader.ReadInt32();
            if (payloadLength <= 0 || payloadLength > MaxPayloadSizeBytes)
                throw new InvalidDataException($"Tamaño de payload inválido en vault: {payloadLength} bytes.");

            var encryptedPayload = reader.ReadBytes(payloadLength);
            if (encryptedPayload.Length != payloadLength)
                throw new InvalidDataException("El payload del vault está truncado.");

            byte[]? payload = null;
            byte[]? subKey = null;

            try
            {
                if (metadata.Version >= 2)
                {
                    subKey = KeyDerivationService.DeriveSubKey(derivedKey, VaultSecretsPurpose);
                    payload = _aesGcmService.Decrypt(encryptedPayload, subKey, headerBytes);
                }
                else
                {
                    // Compatibilidad retroactiva con vault v1
                    payload = _aesGcmService.Decrypt(encryptedPayload, derivedKey);
                }

                var secrets = JsonSerializer.Deserialize<List<SecretEntry>>(payload);
                return secrets ?? [];
            }
            finally
            {
                if (payload != null) CryptographicOperations.ZeroMemory(payload);
                if (subKey != null) CryptographicOperations.ZeroMemory(subKey);
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SaveSecretsAsync(IEnumerable<SecretEntry> secrets, byte[] derivedKey)
    {
        await _ioLock.WaitAsync();
        try
        {
            var metadata = await LoadMetadataInternalAsync()
                ?? throw new InvalidOperationException("El vault no existe.");

            // Actualizar formato a v2 (AAD + HKDF) conservando Salt y CreatedAt originales
            var upgradedMetadata = metadata with { Version = CurrentVaultVersion };
            var headerBytes = BuildVaultHeader(upgradedMetadata);

            byte[]? payload = null;
            byte[]? subKey = null;

            try
            {
                payload = JsonSerializer.SerializeToUtf8Bytes(secrets.ToList());
                subKey = KeyDerivationService.DeriveSubKey(derivedKey, VaultSecretsPurpose);
                var encryptedPayload = _aesGcmService.Encrypt(payload, subKey, headerBytes);

                await WriteAtomicallyAsync(_vaultPath, writer =>
                {
                    writer.Write(headerBytes);
                    writer.Write(encryptedPayload.Length);
                    writer.Write(encryptedPayload);
                });
            }
            finally
            {
                if (payload != null) CryptographicOperations.ZeroMemory(payload);
                if (subKey != null) CryptographicOperations.ZeroMemory(subKey);
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<IReadOnlyList<ApiKeyEntry>> LoadApiKeysAsync(byte[] derivedKey)
    {
        if (!File.Exists(_apiKeysPath))
            return [];

        await _ioLock.WaitAsync();
        try
        {
            await using var stream = new FileStream(_apiKeysPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var reader = new BinaryReader(stream);

            if (stream.Length < sizeof(int))
                throw new InvalidDataException("El archivo de API Keys está corrupto o vacío.");

            var firstFour = reader.ReadBytes(4);
            byte[]? payload = null;
            byte[]? subKey = null;

            try
            {
                if (firstFour.SequenceEqual(ApiKeysMagicV2))
                {
                    var version = reader.ReadInt32();
                    if (version != CurrentApiKeysVersion)
                        throw new InvalidDataException($"Versión de archivo de API Keys no soportada: {version}.");

                    var aad = BuildApiKeysHeader(version);
                    var payloadLength = reader.ReadInt32();
                    if (payloadLength <= 0 || payloadLength > MaxPayloadSizeBytes)
                        throw new InvalidDataException($"Tamaño inválido en archivo de API Keys: {payloadLength}.");

                    var encryptedPayload = reader.ReadBytes(payloadLength);
                    if (encryptedPayload.Length != payloadLength)
                        throw new InvalidDataException("El archivo de API Keys está truncado.");

                    subKey = KeyDerivationService.DeriveSubKey(derivedKey, VaultApiKeysPurpose);
                    payload = _aesGcmService.Decrypt(encryptedPayload, subKey, aad);
                }
                else
                {
                    // Compatibilidad retroactiva con formato v1 ([int32 length][encryptedPayload] con derivedKey)
                    var payloadLength = BinaryPrimitives.ReadInt32LittleEndian(firstFour);
                    if (payloadLength <= 0 || payloadLength > MaxPayloadSizeBytes)
                        throw new InvalidDataException($"Tamaño inválido en archivo legacy de API Keys: {payloadLength}.");

                    var encryptedPayload = reader.ReadBytes(payloadLength);
                    if (encryptedPayload.Length != payloadLength)
                        throw new InvalidDataException("El archivo legacy de API Keys está truncado.");

                    payload = _aesGcmService.Decrypt(encryptedPayload, derivedKey);
                }

                var apiKeys = JsonSerializer.Deserialize<List<ApiKeyEntry>>(payload);
                return apiKeys ?? [];
            }
            finally
            {
                if (payload != null) CryptographicOperations.ZeroMemory(payload);
                if (subKey != null) CryptographicOperations.ZeroMemory(subKey);
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SaveApiKeysAsync(IEnumerable<ApiKeyEntry> apiKeys, byte[] derivedKey)
    {
        await _ioLock.WaitAsync();
        try
        {
            var directory = Path.GetDirectoryName(_apiKeysPath);
            if (!string.IsNullOrEmpty(directory))
            {
                EnsureSecureDirectory(directory);
            }

            var header = BuildApiKeysHeader(CurrentApiKeysVersion);
            byte[]? payload = null;
            byte[]? subKey = null;

            try
            {
                payload = JsonSerializer.SerializeToUtf8Bytes(apiKeys.ToList());
                subKey = KeyDerivationService.DeriveSubKey(derivedKey, VaultApiKeysPurpose);
                var encryptedPayload = _aesGcmService.Encrypt(payload, subKey, header);

                await WriteAtomicallyAsync(_apiKeysPath, writer =>
                {
                    writer.Write(header);
                    writer.Write(encryptedPayload.Length);
                    writer.Write(encryptedPayload);
                });
            }
            finally
            {
                if (payload != null) CryptographicOperations.ZeroMemory(payload);
                if (subKey != null) CryptographicOperations.ZeroMemory(subKey);
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private async Task<VaultMetadata?> LoadMetadataInternalAsync()
    {
        if (!VaultExists())
            return null;

        await using var stream = new FileStream(_vaultPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var reader = new BinaryReader(stream);

        var headerBytes = reader.ReadBytes(HeaderSize);
        if (headerBytes.Length != HeaderSize)
            throw new InvalidDataException("El archivo no es un vault válido de Arca.");

        return ParseVaultHeader(headerBytes);
    }

    private static byte[] BuildVaultHeader(VaultMetadata metadata)
    {
        if (metadata.Salt.Length != 16)
            throw new ArgumentException("El salt del vault debe tener 16 bytes.", nameof(metadata));

        var header = new byte[HeaderSize];
        Buffer.BlockCopy(MagicNumber, 0, header, 0, 4);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4, 4), metadata.Version);
        Buffer.BlockCopy(metadata.Salt, 0, header, 8, 16);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(24, 8), metadata.CreatedAt.ToBinary());
        return header;
    }

    private static VaultMetadata ParseVaultHeader(byte[] headerBytes)
    {
        if (!headerBytes.AsSpan(0, 4).SequenceEqual(MagicNumber))
            throw new InvalidDataException("El archivo no es un vault válido de Arca.");

        var version = BinaryPrimitives.ReadInt32LittleEndian(headerBytes.AsSpan(4, 4));
        if (version < 1 || version > CurrentVaultVersion)
            throw new InvalidDataException($"Versión de vault no soportada: {version}.");

        var salt = headerBytes.AsSpan(8, 16).ToArray();
        var createdAt = DateTime.FromBinary(BinaryPrimitives.ReadInt64LittleEndian(headerBytes.AsSpan(24, 8)));

        return new VaultMetadata(salt, version, createdAt);
    }

    private static byte[] BuildApiKeysHeader(int version)
    {
        var header = new byte[8];
        Buffer.BlockCopy(ApiKeysMagicV2, 0, header, 0, 4);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4, 4), version);
        return header;
    }

    private static async Task WriteAtomicallyAsync(string targetPath, Action<BinaryWriter> writeAction)
    {
        var tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            await using (var writer = new BinaryWriter(stream))
            {
                writeAction(writer);
                writer.Flush();
                await stream.FlushAsync();
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, targetPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            throw;
        }
    }

    private static void EnsureSecureDirectory(string directory)
    {
        var existed = Directory.Exists(directory);
        var dirInfo = Directory.CreateDirectory(directory);

        if (!existed && OperatingSystem.IsWindows())
        {
            try
            {
                var currentUser = WindowsIdentity.GetCurrent().User;
                if (currentUser != null)
                {
                    var security = new DirectorySecurity();
                    security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                    security.AddAccessRule(new FileSystemAccessRule(
                        currentUser,
                        FileSystemRights.FullControl,
                        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                        PropagationFlags.None,
                        AccessControlType.Allow));
                    security.AddAccessRule(new FileSystemAccessRule(
                        new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                        FileSystemRights.FullControl,
                        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                        PropagationFlags.None,
                        AccessControlType.Allow));

                    dirInfo.SetAccessControl(security);
                }
            }
            catch
            {
                // Si el directorio está en un FS sin ACLs NTFS (ej. FAT32/red), continuar sin bloquear
            }
        }
    }

    private static string GetDefaultVaultPath()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(appData, "Arca", "vault.vlt");
    }
}
