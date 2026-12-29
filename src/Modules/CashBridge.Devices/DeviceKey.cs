using System.Security.Cryptography;
using CashBridge.SharedKernel;

namespace CashBridge.Devices;

/// <summary>
/// The public part of a key that lives only on the device. Rows stay after the key ends, so a key can never come back and
/// old signatures can still be explained.
/// </summary>
internal sealed class DeviceKey
{
    /// <summary>Everything before the coordinates in a DER SubjectPublicKeyInfo of an uncompressed P-256 key.</summary>
    private static readonly byte[] P256Prefix =
        Convert.FromHexString("3059301306072A8648CE3D020106082A8648CE3D03010703420004");

    private const int Length = 91;

    /// <summary>SHA-256 of <see cref="PublicKey"/> in hex.</summary>
    public required string Id { get; init; }

    public required DeviceId DeviceId { get; init; }

    public required byte[] PublicKey { get; init; }

    public required DateTimeOffset AddedAt { get; init; }

    public DateTimeOffset? EndedAt { get; set; }

    /// <summary>Returns the bytes of the key, or null when the text is not a P-256 public key in base64.</summary>
    public static byte[]? Read(string text)
    {
        var bytes = new byte[Length];
        if (!Convert.TryFromBase64String(text, bytes, out var written) || written != Length || !bytes.AsSpan().StartsWith(P256Prefix))
        {
            return null;
        }

        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(bytes, out _);

            return bytes;
        }
        catch (CryptographicException)
        {
            // The point is not on the curve.
            return null;
        }
    }

    /// <summary>Checks an ES256 signature: r and s, 32 bytes each.</summary>
    public bool Verifies(byte[] content, byte[] signature)
    {
        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(PublicKey, out _);

        return key.VerifyData(content, signature, HashAlgorithmName.SHA256);
    }

    public static string IdOf(byte[] publicKey) => Convert.ToHexStringLower(SHA256.HashData(publicKey));
}
