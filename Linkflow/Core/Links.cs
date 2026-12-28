using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Linkflow;

public sealed record Link(string Id, string Name, string Description, bool Wireless, int Index, IPAddress? Address)
{
    public bool Ready => Address != null;
    public static List<Link> Find()
    {
        List<Link> links = new();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                bool wifi = nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var ip = nic.GetIPProperties();
                var v4 = ip.GetIPv4Properties();
                var local = ip.UnicastAddresses.FirstOrDefault(a =>
                    a.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !IPAddress.IsLoopback(a.Address) &&
                    !a.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal) &&
                    a.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Preferred);
                bool ready = nic.OperationalStatus == OperationalStatus.Up && v4 != null && local != null &&
                    ip.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                if (!ready)
                {
                    if (!wifi && nic.NetworkInterfaceType is not (NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.Wwanpp or NetworkInterfaceType.Wwanpp2)) continue;
                    if (new[] {"virtual", "vpn", "hyper-v", "tap-", "miniport", "loopback", "wintun", "tunnel", "wi-fi direct"}
                        .Any(s => nic.Description.Contains(s, StringComparison.OrdinalIgnoreCase))) continue;
                }
                links.Add(new(nic.Id, nic.Name, nic.Description, wifi, v4?.Index ?? 0, ready ? local!.Address : null));
            }
            catch (NetworkInformationException) { } // Interface was removed during enumeration.
        }
        return links.OrderByDescending(x => x.Ready).ThenByDescending(x => x.Wireless).ThenBy(x => x.Name).ToList();
    }

    public HttpClient OpenClient()
    {
        if (!Ready) throw new InvalidOperationException("Connect the adapter first.");
        var handler = new SocketsHttpHandler
        {
            UseProxy = false, UseCookies = false, AllowAutoRedirect = true,
            MaxAutomaticRedirections = 8, AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(12),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectCallback = async (context, ct) =>
            {
                var ep = context.DnsEndPoint;
                var ips = await Dns.GetHostAddressesAsync(ep.Host, AddressFamily.InterNetwork, ct);
                Exception? last = null;
                foreach (var ip in ips)
                {
                    var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    try
                    {
                        // Windows IP_UNICAST_IF requires the interface index in network byte order.
                        socket.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)31, IPAddress.HostToNetworkOrder(Index));
                        socket.Bind(new IPEndPoint(Address!, 0));
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        timeout.CancelAfter(TimeSpan.FromSeconds(6));
                        await socket.ConnectAsync(new IPEndPoint(ip, ep.Port), timeout.Token);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (Exception ex)
                    {
                        socket.Dispose();
                        ct.ThrowIfCancellationRequested();
                        last = ex;
                    }
                }
                throw new HttpRequestException($"No IPv4 connection through {Name}.", last);
            }
        };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Linkflow/1.0");
        client.DefaultRequestHeaders.AcceptEncoding.ParseAdd("identity");
        return client;
    }
}
