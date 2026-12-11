using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace FujiShare.Server;

/// <summary>The IPv4 addresses of this computer that FujiNet can use as the host name.</summary>
public static class NetworkInfo
{
    public sealed record Address(IPAddress Ip, string Interface, bool HasGateway);

    /// <summary>
    /// Addresses of interfaces that are up, without loopback, tunnels and link-local (169.254.x.x) ones.
    /// Interfaces with a default gateway come first: that is usually the home network, while those
    /// without one are often virtual adapters (WSL, Hyper-V, VirtualBox, Docker).
    /// </summary>
    public static List<Address> LocalAddresses()
    {
        var result = new List<Address>();
        NetworkInterface[] interfaces;
        try { interfaces = NetworkInterface.GetAllNetworkInterfaces(); }
        catch (NetworkInformationException) { return result; }

        foreach (var ni in interfaces)
        {
            if (ni.OperationalStatus != OperationalStatus.Up ||
                ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                continue;
            IPInterfaceProperties props;
            try { props = ni.GetIPProperties(); }
            catch (NetworkInformationException) { continue; }

            bool gateway = props.GatewayAddresses.Any(g =>
                g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
            foreach (var ua in props.UnicastAddresses)
            {
                var ip = ua.Address;
                if (ip.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ip)) continue;
                byte[] b = ip.GetAddressBytes();
                if (b[0] == 169 && b[1] == 254) continue; // no DHCP answer: not reachable
                result.Add(new Address(ip, ni.Name, gateway));
            }
        }
        return result.OrderByDescending(a => a.HasGateway).ToList();
    }
}
