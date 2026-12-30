using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace CashBridge.Participants.Identity;

/// <summary>What has happened when somebody tried to sign in with one name from one address.</summary>
internal sealed class SignInAttempts
{
    /// <summary>So many mistakes block the name for the address.</summary>
    public const int MaxFailures = 5;

    /// <summary>
    /// So many mistakes from all addresses together block the name for every address that has never signed in with it.
    /// </summary>
    public const int MaxFailuresEverywhere = 100;

    private static readonly TimeSpan BlockTime = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan KnownTime = TimeSpan.FromDays(30);

    /// <summary>Not the name itself, because people sometimes type the password there.</summary>
    public required byte[] NameHash { get; init; }

    public required string Address { get; init; }

    public int Failures { get; private set; }

    /// <summary>The mistakes count until then. Every new one moves it.</summary>
    public DateTimeOffset FailuresEndAt { get; private set; }

    /// <summary>Set by a correct password. Until then mistakes made at other addresses do not matter here.</summary>
    public DateTimeOffset? KnownUntil { get; private set; }

    public static byte[] HashOf(string normalizedName) => SHA256.HashData(Encoding.UTF8.GetBytes(normalizedName));

    /// <summary>One subscriber gets a whole /64 network of IPv6, so all its addresses count as one.</summary>
    public static string AddressOf(IPAddress? address)
    {
        if (address is null)
        {
            return "unknown";
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return address.AddressFamily == AddressFamily.InterNetworkV6
            ? new IPAddress([.. address.GetAddressBytes()[..8], .. new byte[8]]) + "/64"
            : address.ToString();
    }

    public bool IsBlocked(DateTimeOffset now) => Failures >= MaxFailures && FailuresEndAt > now;

    public bool IsKnown(DateTimeOffset now) => KnownUntil > now;

    public void Fail(DateTimeOffset now)
    {
        Failures = FailuresEndAt > now ? Failures + 1 : 1;
        FailuresEndAt = now + BlockTime;
    }

    public void Succeed(DateTimeOffset now) => (Failures, KnownUntil) = (0, now + KnownTime);
}
