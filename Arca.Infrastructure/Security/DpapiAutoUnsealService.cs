using System.Buffers.Binary;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace Arca.Infrastructure.Security;

public enum UnsealScope : byte
{
    CurrentUser = 0,
    LocalMachine = 1
}

/// <summary>
/// Permite sellar y desbloquear automáticamente la clave maestra derivada mediante Windows DPAPI,
/// vinculada criptográficamente al salt del baúl y protegida con ACLs NTFS estrictas.
/// Diseñado para permitir que Arca.Service (Windows Service 24/7) sirva secretos sin sesión RDP abierta.
/// </summary>
public static class DpapiAutoUnsealService
{
    private static readonly byte[] Magic = "AUN1"u8.ToArray();
    private const int MaxProtectedBytes = 16 * 1024;

    public static string GetUnsealFilePath(string vaultPath)
        => Path.ChangeExtension(vaultPath, ".unseal");

    public static bool HasUnsealFile(string vaultPath)
        => File.Exists(GetUnsealFilePath(vaultPath));

    /// <summary>
    /// Sella la clave derivada en un archivo .unseal protegido con Windows DPAPI.
    /// </summary>
    public static void SealKey(string vaultPath, byte[] derivedKey, byte[] vaultSalt, UnsealScope scope = UnsealScope.LocalMachine)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("DPAPI Auto-Unseal solo está disponible en Windows.");

        ArgumentException.ThrowIfNullOrWhiteSpace(vaultPath);
        ArgumentNullException.ThrowIfNull(derivedKey);
        ArgumentNullException.ThrowIfNull(vaultSalt);

        if (derivedKey.Length != 32)
            throw new ArgumentException("La clave derivada debe ser de 32 bytes.", nameof(derivedKey));

        var unsealPath = GetUnsealFilePath(vaultPath);
        var directory = Path.GetDirectoryName(unsealPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var entropy = BuildEntropy(vaultSalt);
        var dpapiScope = scope == UnsealScope.LocalMachine
            ? DataProtectionScope.LocalMachine
            : DataProtectionScope.CurrentUser;

        byte[]? protectedBytes = null;
        var tempPath = $"{unsealPath}.{Guid.NewGuid():N}.tmp";

        try
        {
            protectedBytes = ProtectedData.Protect(derivedKey, entropy, dpapiScope);

            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var writer = new BinaryWriter(fs))
            {
                writer.Write(Magic);
                writer.Write((byte)scope);
                writer.Write(protectedBytes.Length);
                writer.Write(protectedBytes);
                writer.Flush();
                fs.Flush(flushToDisk: true);
            }

            ApplyStrictFileAcl(tempPath, scope);
            File.Move(tempPath, unsealPath, overwrite: true);
            ApplyStrictFileAcl(unsealPath, scope);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(entropy);
            if (protectedBytes != null) CryptographicOperations.ZeroMemory(protectedBytes);
        }
    }

    /// <summary>
    /// Intenta descifrar la clave derivada desde el archivo .unseal mediante Windows DPAPI.
    /// Retorna null si no existe archivo o si no corresponde a esta máquina/baúl.
    /// </summary>
    public static byte[]? TryUnsealKey(string vaultPath, byte[] vaultSalt)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        var unsealPath = GetUnsealFilePath(vaultPath);
        if (!File.Exists(unsealPath))
            return null;

        var entropy = BuildEntropy(vaultSalt);
        try
        {
            using var fs = new FileStream(unsealPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var reader = new BinaryReader(fs);

            var magic = reader.ReadBytes(Magic.Length);
            if (magic.Length != Magic.Length || !magic.SequenceEqual(Magic))
                return null;

            var scopeByte = reader.ReadByte();
            if (scopeByte > (byte)UnsealScope.LocalMachine)
                return null;

            var len = reader.ReadInt32();
            if (len <= 0 || len > MaxProtectedBytes)
                return null;

            var protectedBytes = reader.ReadBytes(len);
            if (protectedBytes.Length != len)
                return null;

            var dpapiScope = (UnsealScope)scopeByte == UnsealScope.LocalMachine
                ? DataProtectionScope.LocalMachine
                : DataProtectionScope.CurrentUser;

            var unprotected = ProtectedData.Unprotect(protectedBytes, entropy, dpapiScope);
            if (unprotected.Length != 32)
            {
                CryptographicOperations.ZeroMemory(unprotected);
                return null;
            }

            return unprotected;
        }
        catch
        {
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(entropy);
        }
    }

    /// <summary>
    /// Revoca y sobrescribe con ceros el archivo .unseal antes de eliminarlo del disco.
    /// </summary>
    public static bool RevokeUnsealFile(string vaultPath)
    {
        var unsealPath = GetUnsealFilePath(vaultPath);
        if (!File.Exists(unsealPath))
            return false;

        try
        {
            var length = new FileInfo(unsealPath).Length;
            if (length > 0 && length <= 64 * 1024)
            {
                using var fs = new FileStream(unsealPath, FileMode.Open, FileAccess.Write, FileShare.None);
                var zeros = new byte[length];
                fs.Write(zeros, 0, zeros.Length);
                fs.Flush(flushToDisk: true);
            }
        }
        catch { }

        File.Delete(unsealPath);
        return true;
    }

    private static byte[] BuildEntropy(byte[] vaultSalt)
    {
        var prefix = Encoding.UTF8.GetBytes("arca-dpapi-auto-unseal-v1|");
        var combined = new byte[prefix.Length + vaultSalt.Length];
        Buffer.BlockCopy(prefix, 0, combined, 0, prefix.Length);
        Buffer.BlockCopy(vaultSalt, 0, combined, prefix.Length, vaultSalt.Length);
        try
        {
            return SHA256.HashData(combined);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(combined);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void ApplyStrictFileAcl(string filePath, UnsealScope scope)
    {
        try
        {
            var fileInfo = new FileInfo(filePath);
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            var currentUser = WindowsIdentity.GetCurrent().User;
            if (currentUser != null)
            {
                security.AddAccessRule(new FileSystemAccessRule(
                    currentUser,
                    FileSystemRights.FullControl,
                    AccessControlType.Allow));
            }

            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl,
                AccessControlType.Allow));

            if (scope == UnsealScope.LocalMachine)
            {
                security.AddAccessRule(new FileSystemAccessRule(
                    new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                    FileSystemRights.FullControl,
                    AccessControlType.Allow));
            }

            fileInfo.SetAccessControl(security);
        }
        catch
        {
            // En sistemas de archivos sin NTFS (FAT32/red), continuar sin bloquear
        }
    }
}
