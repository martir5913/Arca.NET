namespace Arca.Core.Interfaces;

public interface IAesGcmService
{
    // Cifrado y descifrado usando AES-256-GCM
    byte[] Encrypt(byte[] plaintext, byte[] key);
    byte[] Decrypt(byte[] ciphertext, byte[] key);

    // Sobrecargas con Associated Authenticated Data (AAD) para autenticar encabezados
    byte[] Encrypt(byte[] plaintext, byte[] key, byte[]? associatedData);
    byte[] Decrypt(byte[] ciphertext, byte[] key, byte[]? associatedData);
}
