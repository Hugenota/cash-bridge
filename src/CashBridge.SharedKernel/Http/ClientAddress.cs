using System.Net;
using System.Net.Sockets;

namespace CashBridge.SharedKernel.Http;

public static class ClientAddress
{
    /// <summary>
    /// The name under which attempts and requests of one client are counted. One subscriber gets a whole /64 network of IPv6,
    /// so all its addresses count as one.
    /// </summary>
    public static string Of(IPAddress? address)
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
}
