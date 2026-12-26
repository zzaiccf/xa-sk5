using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace WindowSocks.Core;

public sealed record DnsConnectivityResult(string ProxyEndpoint, string Resolver, bool Associated, bool ReplyReceived,
    bool ValidDns, string? ReplySource, int ReplyBytes, long ElapsedMs, string Message);
public static class DnsConnectivityProbe
{
    public static async Task<DnsConnectivityResult> RunAsync(ProxyProfile profile, string resolver, CancellationToken ct = default)
    {
        if (!IPAddress.TryParse(resolver, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork) throw new InvalidOperationException("DNS 診斷需要 IPv4 位址。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(4));
        var watch = Stopwatch.StartNew(); bool associated = false, received = false, valid = false; string? source = null; int length = 0;
        string message;
        try {
            using var udp = await SocksClient.AssociateAsync(profile, timeout.Token); associated = true;
            byte[] query = [0x5a, 0x17, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 7, (byte)'e', (byte)'x', (byte)'a', (byte)'m', (byte)'p', (byte)'l', (byte)'e', 3, (byte)'c', (byte)'o', (byte)'m', 0, 0, 1, 0, 1];
            await udp.SendAsync(ip, 53, query, timeout.Token); var response = await udp.ReceiveAsync(timeout.Token);
            received = true; source = response.Source.ToString(); var b = response.Payload; length = b.Length;
            valid = length >= 12 && b[0] == query[0] && b[1] == query[1] && (b[2] & 0x80) != 0 && (b[3] & 15) == 0 && BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(6)) > 0;
            message = valid ? "經 SOCKS UDP 取得有效 DNS 回覆。" : "經 SOCKS UDP 收到回覆，但不是有效 DNS 成功回覆。";
        } catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { message = "SOCKS UDP DNS 未完成：" + ex.GetType().Name; }
        return new(profile.Endpoint, ip.ToString(), associated, received, valid, source, length, watch.ElapsedMilliseconds, message);
    }
}
// Resolves the global node's own host name with a direct query from the service process. The engine never captures
// the service's own sockets, so this still works while global mode keeps system DNS blocked after the node moved.
// Only the node host name is sent; application DNS is never routed here.
public static class DirectDnsResolver
{
    public static IPAddress[] SystemServers()
    {
        var servers = new List<IPAddress>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces()) {
            if (adapter.OperationalStatus != OperationalStatus.Up || adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            if (adapter.Description.StartsWith("xa sk5", StringComparison.Ordinal)) continue; // our own adapter asks through the node
            try { servers.AddRange(adapter.GetIPProperties().DnsAddresses.Where(a => a.AddressFamily == AddressFamily.InterNetwork)); }
            catch (NetworkInformationException) { }
        }
        return servers.Distinct().ToArray();
    }
    // A node address must be a routable IPv4 unicast address; 0.0.0.0/8, loopback, link-local, multicast,
    // reserved and broadcast answers (sinkholes, captive portals, broken resolvers) are never used.
    public static bool IsUsableNodeAddress(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = address.GetAddressBytes();
        return b[0] != 0 && b[0] != 127 && !(b[0] == 169 && b[1] == 254) && b[0] < 224;
    }
    public static async Task<IPAddress[]> ResolveAsync(string host, IEnumerable<IPAddress> servers, TimeSpan perServer, CancellationToken ct)
    {
        string name = new System.Globalization.IdnMapping().GetAscii(host.TrimEnd('.'));
        if (name.Length is < 1 or > 253 || Uri.CheckHostName(name) != UriHostNameType.Dns) throw new ArgumentException("無效的節點主機名稱。");
        foreach (var server in servers.Where(s => s.AddressFamily == AddressFamily.InterNetwork)) {
            ushort id = BinaryPrimitives.ReadUInt16BigEndian(RandomNumberGenerator.GetBytes(2));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(perServer);
            try {
                using var udp = new UdpClient(AddressFamily.InterNetwork); OutsideNetwork.Bind(udp.Client, server); udp.Connect(server, 53);
                await udp.SendAsync(BuildQuery(id, name), timeout.Token);
                while (true) {
                    var reply = await udp.ReceiveAsync(timeout.Token);
                    if (!reply.RemoteEndPoint.Address.Equals(server) || reply.RemoteEndPoint.Port != 53) continue;
                    var addresses = ParseResponse(reply.Buffer, id, name);
                    if (addresses is null) continue; // not a reply to this query: keep waiting
                    addresses = addresses.Where(IsUsableNodeAddress).ToArray();
                    if (addresses.Length > 0) return addresses;
                    break; // refused, truncated or empty: ask the next server
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException && !ct.IsCancellationRequested) { }
        }
        ct.ThrowIfCancellationRequested();
        return [];
    }
    public static byte[] BuildQuery(ushort id, string name)
    {
        var query = new List<byte> { (byte)(id >> 8), (byte)id, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
        foreach (var label in name.Split('.')) {
            if (label.Length is < 1 or > 63) throw new ArgumentException("無效的節點主機名稱。");
            query.Add((byte)label.Length); query.AddRange(System.Text.Encoding.ASCII.GetBytes(label));
        }
        query.AddRange([0, 0, 1, 0, 1]);
        return query.ToArray();
    }
    // Null: not a well-formed reply to this exact query (ID, QR, single question with the same name, type A, class IN).
    // Empty: a reply to this query without usable IPv4 answers (RCODE error, truncated, or no A record for the name/CNAME chain).
    public static IPAddress[]? ParseResponse(ReadOnlySpan<byte> b, ushort id, string name)
    {
        if (b.Length < 12 || BinaryPrimitives.ReadUInt16BigEndian(b) != id || (b[2] & 0x80) == 0 || ((b[2] >> 3) & 15) != 0) return null;
        if (BinaryPrimitives.ReadUInt16BigEndian(b[4..]) != 1) return null;
        int at = 12;
        if (!ReadName(b, ref at, out var question) || at + 4 > b.Length) return null;
        if (!question.Equals(name.TrimEnd('.'), StringComparison.OrdinalIgnoreCase) ||
            BinaryPrimitives.ReadUInt16BigEndian(b[at..]) != 1 || BinaryPrimitives.ReadUInt16BigEndian(b[(at + 2)..]) != 1) return null;
        at += 4;
        // A truncated (TC) or failed (RCODE != 0) reply is never used, even if it carries partial answers.
        if ((b[2] & 0x02) != 0 || (b[3] & 15) != 0) return [];
        int answers = BinaryPrimitives.ReadUInt16BigEndian(b[6..]);
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var records = new List<(string Owner, IPAddress Address)>();
        for (int i = 0; i < answers; i++) {
            if (!ReadName(b, ref at, out var owner) || at + 10 > b.Length) return null;
            int type = BinaryPrimitives.ReadUInt16BigEndian(b[at..]), cls = BinaryPrimitives.ReadUInt16BigEndian(b[(at + 2)..]), length = BinaryPrimitives.ReadUInt16BigEndian(b[(at + 8)..]);
            at += 10; if (at + length > b.Length) return null;
            if (cls == 1 && type == 1 && length == 4) records.Add((owner, new IPAddress(b.Slice(at, 4))));
            else if (cls == 1 && type == 5) {
                int target = at;
                if (!ReadName(b, ref target, out var canonical) || target != at + length) return null;
                aliases.TryAdd(owner, canonical);
            }
            at += length;
        }
        // Accept only A records for the queried name or its CNAME chain.
        var chain = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { question };
        for (string current = question; chain.Count <= 8 && aliases.TryGetValue(current, out var next) && chain.Add(next); current = next) { }
        return records.Where(r => chain.Contains(r.Owner)).Select(r => r.Address).Distinct().ToArray();
    }
    // Reads a possibly compressed name; pointers may only point backwards, so loops and runaway names are rejected.
    private static bool ReadName(ReadOnlySpan<byte> b, ref int at, out string name)
    {
        var labels = new List<string>(); int position = at, end = -1, length = 0;
        for (int guard = 0; guard < 128; guard++) {
            if (position >= b.Length) break;
            int size = b[position];
            if (size == 0) { name = string.Join('.', labels); at = end >= 0 ? end : position + 1; return true; }
            if ((size & 0xC0) == 0xC0) {
                if (position + 1 >= b.Length) break;
                int target = ((size & 0x3F) << 8) | b[position + 1];
                if (target >= position) break;
                if (end < 0) end = position + 2;
                position = target; continue;
            }
            if ((size & 0xC0) != 0 || position + 1 + size > b.Length || (length += size + 1) > 255) break;
            labels.Add(System.Text.Encoding.ASCII.GetString(b.Slice(position + 1, size))); position += size + 1;
        }
        name = ""; return false;
    }
}
