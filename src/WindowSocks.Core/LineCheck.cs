using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace WindowSocks.Core;

// Light questions for the outage log: does the node answer, and does this computer reach the internet at all?
// Neither sends credentials or anything through the node's exit.
public static class LineCheck
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(4);
    private static readonly ConcurrentDictionary<string, IPAddress> lastAddress = new(StringComparer.OrdinalIgnoreCase);
    // Null when the node answers the first SOCKS message; otherwise what happened instead.
    public static async Task<string?> RunAsync(ProxyProfile node, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct); limit.CancelAfter(Timeout);
        try {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            var address = await AddressAsync(node.Host, limit.Token); OutsideNetwork.Bind(socket, address);
            await socket.ConnectAsync(address, node.Port, limit.Token);
            byte[] hello = [5, 1, node.Username.Length > 0 ? (byte)2 : (byte)0], answer = new byte[2];
            await socket.SendAsync(hello, limit.Token);
            for (int read = 0; read < answer.Length;) {
                int n = await socket.ReceiveAsync(answer.AsMemory(read), limit.Token);
                if (n == 0) return "線路接受連線後立即關閉";
                read += n;
            }
            return answer[0] == 5 ? null : "線路的回應不是 SOCKS5";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return $"線路 {Timeout.TotalSeconds:0} 秒內沒有回應"; }
        catch (SocketException ex) {
            return ex.SocketErrorCode switch {
                SocketError.ConnectionRefused => "線路拒絕連線", SocketError.TimedOut => "線路沒有回應", SocketError.ConnectionReset => "線路重設連線",
                SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData => "無法解析線路位址", _ => "無法連到線路" } + $"（錯誤 {(int)ex.SocketErrorCode}）";
        }
    }
    // A name server that is away for a moment says nothing about the line: use the address that worked last.
    private static async Task<IPAddress> AddressAsync(string host, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var numeric)) return numeric;
        try {
            var found = (await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, ct)).FirstOrDefault() ?? throw new SocketException((int)SocketError.HostNotFound);
            return lastAddress[host] = found;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException && lastAddress.ContainsKey(host) && !ct.IsCancellationRequested) { return lastAddress[host]; }
    }
    private static readonly (string Address, int Port)[] publicAddresses = [("1.1.1.1", 443), ("8.8.8.8", 443), ("168.95.1.1", 53)];
    // One answer from any of several independent public services is enough.
    public static async Task<bool> InternetAsync(CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct); limit.CancelAfter(TimeSpan.FromSeconds(3));
        var waiting = publicAddresses.Select(async target => {
            try { using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp); OutsideNetwork.Bind(socket, target.Address); await socket.ConnectAsync(IPAddress.Parse(target.Address), target.Port, limit.Token); return true; }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException) { return false; }
        }).ToList();
        while (waiting.Count > 0) {
            var done = await Task.WhenAny(waiting); waiting.Remove(done);
            if (await done) { limit.Cancel(); await Task.WhenAll(waiting); return true; }
        }
        ct.ThrowIfCancellationRequested(); return false;
    }
    // Costs no traffic. Virtual adapters stay up without a cable, so only one with a gateway counts.
    public static bool HasGateway()
    {
        try {
            return NetworkInterface.GetAllNetworkInterfaces().Any(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                n.GetIPProperties().GatewayAddresses.Any(g => !g.Address.Equals(IPAddress.Any) && !g.Address.Equals(IPAddress.IPv6Any)));
        } catch (NetworkInformationException) { return true; }
    }
}
