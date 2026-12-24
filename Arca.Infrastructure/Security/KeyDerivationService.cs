using Arca.Core.Interfaces;
using Konscious.Security.Cryptography;
using System.Security.Cryptography;
using System.Text;

namespace Arca.Infrastructure.Security;

public sealed class KeyDerivationService : IKeyDerivationService
{
    private const int SaltSize = 16;        // 128 bits
    private const int KeySize = 32;         // 256 bits para AES-256
    private const int DegreeOfParallelism = 4;
    private const int MemorySize = 65536;   // 64 MB
    private const int Iterations = 3;

    public byte[] DeriveKey(string password, byte[] salt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(password);
        ArgumentNullException.ThrowIfNull(salt);

        var passwordBytes = Encoding.UTF8.GetBytes(password);
        try
        {
            using var argon2 = new Argon2id(passwordBytes)
            {
                Salt = salt,
                DegreeOfParallelism = DegreeOfParallelism,
                MemorySize = MemorySize,
                Iterations = Iterations
            };

            return argon2.GetBytes(KeySize);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
        }
    }

    public byte[] GenerateSalt()
    {
        var salt = new byte[SaltSize];
        RandomNumberGenerator.Fill(salt);
        return salt;
    }

    public bool VerifyKey(string password, byte[] salt, byte[] expectedKey)
    {
        var derivedKey = DeriveKey(password, salt);
        try
        {
            return CryptographicOperations.FixedTimeEquals(derivedKey, expectedKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derivedKey);
        }
    }

    /// <summary>
    /// Deriva una sub-clave independiente con separación de dominio mediante HKDF-SHA256.
    /// </summary>
    public static byte[] DeriveSubKey(byte[] masterKey, string purpose)
    {
        ArgumentNullException.ThrowIfNull(masterKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);

        return HKDF.DeriveKey(
            HashAlgorithmName.SHA256,
            ikm: masterKey,
            outputLength: KeySize,
            info: Encoding.UTF8.GetBytes(purpose));
    }
}
