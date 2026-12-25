using System.Net;
using System.Buffers.Binary;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace POE2Radar.Overlay.Web;

public readonly record struct LanAccess(IPAddress Address, int PrefixLength)
{
    private static bool Private(IPAddress ip) => ip.GetAddressBytes() is
        [10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _];

    public static IEnumerable<LanAccess> Interfaces()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up ||
                nic.NetworkInterfaceType is not (NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211)) continue;
            foreach (var ip in nic.GetIPProperties().UnicastAddresses)
                if (ip.Address.AddressFamily == AddressFamily.InterNetwork && Private(ip.Address) && ip.PrefixLength > 0)
                    yield return new(ip.Address, ip.PrefixLength);
        }
    }

    public bool Allows(IPAddress local, IPAddress peer, string host, int port, string method)
    {
        if (method != "GET" || !Address.Equals(local) || host != $"{Address}:{port}" ||
            !Private(Address) || !Private(peer) || PrefixLength is < 1 or > 32) return false;
        var diff = BinaryPrimitives.ReadUInt32BigEndian(Address.GetAddressBytes()) ^
                   BinaryPrimitives.ReadUInt32BigEndian(peer.GetAddressBytes());
        return (diff >> (32 - PrefixLength)) == 0;
    }
}
