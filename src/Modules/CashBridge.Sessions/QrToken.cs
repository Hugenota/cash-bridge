using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace CashBridge.Sessions;

/// <summary>The secret in a QR code: 256 random bits as 43 characters. Only its hash is stored.</summary>
internal static class QrToken
{
    public static string Create() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    public static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));
}
