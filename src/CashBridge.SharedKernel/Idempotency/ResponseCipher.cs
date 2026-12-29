using System.Security.Cryptography;
using System.Text;

namespace CashBridge.SharedKernel.Idempotency;

/// <summary>
/// Encrypts stored answers with AES-GCM and a key derived from the idempotency key. Only the client that sent
/// the request knows that key, so the database alone is not enough to read an answer.
/// </summary>
internal static class ResponseCipher
{
    private static readonly int NonceSize = AesGcm.NonceByteSizes.MaxSize;
    private static readonly int TagSize = AesGcm.TagByteSizes.MaxSize;

    /// <summary>Returns the nonce, the tag, and the encrypted text in one array.</summary>
    public static byte[] Encrypt(ReadOnlySpan<byte> plaintext, string clientId, string key)
    {
        var result = new byte[NonceSize + TagSize + plaintext.Length];
        var nonce = result.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = Create(clientId, key);
        aes.Encrypt(nonce, plaintext, result.AsSpan(NonceSize + TagSize), result.AsSpan(NonceSize, TagSize));

        return result;
    }

    public static byte[] Decrypt(ReadOnlySpan<byte> encrypted, string clientId, string key)
    {
        var plaintext = new byte[encrypted.Length - NonceSize - TagSize];
        using var aes = Create(clientId, key);
        aes.Decrypt(encrypted[..NonceSize], encrypted[(NonceSize + TagSize)..], encrypted.Slice(NonceSize, TagSize), plaintext);

        return plaintext;
    }

    private static AesGcm Create(string clientId, string key) => new(
        HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(key), 32, salt: Encoding.UTF8.GetBytes(clientId)),
        TagSize);
}
