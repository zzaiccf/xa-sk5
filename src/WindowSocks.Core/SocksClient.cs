using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace WindowSocks.Core;

public static class SocksClient
{
    public static async Task<Socket> OpenProxyAsync(ProxyProfile profile, CancellationToken ct)
    {
        ProxyImport.Validate(profile);
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        { NoDelay = true, ReceiveTimeout = 5000, SendTimeout = 5000 };
        try { OutsideNetwork.Bind(socket, profile.Host); await socket.ConnectAsync(profile.Host, profile.Port, ct); return socket; } catch { socket.Dispose(); throw; }
    }
    public static async Task<NetworkStream> ConnectAsync(ProxyProfile profile, string host, int port, CancellationToken ct, Action? proxyOpened = null)
    {
        var socket = await OpenProxyAsync(profile, ct); proxyOpened?.Invoke();
        try
        {
            using var registration = ct.Register(socket.Dispose);
            var code = await Task.Run(() => NativeEngine.Core_Connect((nuint)socket.Handle, host, checked((ushort)port), profile.Username, profile.Password), CancellationToken.None);
            ct.ThrowIfCancellationRequested();
            if (code != 0) throw new SocksConnectException(code);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }
    public static async Task<UdpAssociation> AssociateAsync(ProxyProfile profile, CancellationToken ct)
    {
        var socket = await OpenProxyAsync(profile, ct);
        try
        {
            using var registration = ct.Register(socket.Dispose);
            var result = await Task.Run(() => { var code = NativeEngine.Core_Associate((nuint)socket.Handle, profile.Username, profile.Password, out var ip, out var port); return (code, ip, port); }, CancellationToken.None);
            ct.ThrowIfCancellationRequested();
            if (result.code != 0 || result.port == 0) throw new IOException("UDP ASSOCIATE 未成功。");
            var address = result.ip == 0 ? ((IPEndPoint)socket.RemoteEndPoint!).Address : new IPAddress(BitConverter.GetBytes(result.ip));
            var udp = new UdpClient(AddressFamily.InterNetwork); OutsideNetwork.Bind(udp.Client, address); udp.Connect(new IPEndPoint(address, result.port));
            return new(socket, udp);
        }
        catch { socket.Dispose(); throw; }
    }
}
public sealed class UdpAssociation(Socket control, UdpClient udp) : IDisposable
{
    public async Task SendDomainAsync(string host, int port, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var address)) { await SendAsync(address, port, payload, ct); return; }
        string name = new System.Globalization.IdnMapping().GetAscii(host);
        if (name.Length is < 1 or > 253 || Uri.CheckHostName(name) != UriHostNameType.Dns) throw new ArgumentException("無效的 UDP 目的主機名稱。");
        byte[] bytes = System.Text.Encoding.ASCII.GetBytes(name), msg = new byte[7 + bytes.Length + payload.Length];
        msg[3] = 3; msg[4] = (byte)bytes.Length; bytes.CopyTo(msg, 5);
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(5 + bytes.Length), checked((ushort)port)); payload.CopyTo(msg.AsMemory(7 + bytes.Length));
        await udp.SendAsync(msg, ct);
    }
    public async Task SendAsync(IPAddress address, int port, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) throw new ArgumentException("僅支援 IPv4。");
        byte[] msg = new byte[10 + payload.Length]; msg[3] = 1; address.GetAddressBytes().CopyTo(msg, 4); BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(8), checked((ushort)port)); payload.CopyTo(msg.AsMemory(10));
        await udp.SendAsync(msg, ct);
    }
    public async Task<(IPEndPoint Source, byte[] Payload)> ReceiveAsync(CancellationToken ct)
    {
        var result = await udp.ReceiveAsync(ct); var b = result.Buffer;
        if (b.Length < 10 || b[0] != 0 || b[1] != 0 || b[2] != 0 || b[3] != 1) throw new IOException("無效或不支援的 SOCKS5 UDP 封包。");
        return (new(new IPAddress(b.AsSpan(4, 4)), BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(8, 2))), b[10..]);
    }
    public void Dispose() { udp.Dispose(); control.Dispose(); }
}
public sealed record ProbeOptions(string TcpUrl = "https://api.ipify.org", string StunHost = "stun.cloudflare.com", int StunPort = 3478, int TimeoutSeconds = 12, bool RemoteStunDns = false)
{
    public const string DefaultTcpUrl = "https://api.ipify.org";
    public const string DefaultStunHost = "stun.cloudflare.com";
    public const int DefaultStunPort = 3478;
    // Independent services for the same exit IP / STUN mapping; one third-party outage must not look like a broken node.
    public static readonly IReadOnlyList<string> DefaultFallbackTcpUrls = ["https://checkip.amazonaws.com", "https://ipv4.icanhazip.com"];
    public static readonly IReadOnlyList<(string Host, int Port)> DefaultFallbackStunServers = [("stun.l.google.com", 19302), ("global.stun.twilio.com", 3478)];
    // Null: fallbacks apply only to the default primary endpoint, so custom/test endpoints never reach other services.
    public IReadOnlyList<string>? FallbackTcpUrls { get; init; }
    public IReadOnlyList<(string Host, int Port)>? FallbackStunServers { get; init; }
    public string[] TcpUrls => [TcpUrl, .. FallbackTcpUrls ?? (TcpUrl == DefaultTcpUrl ? DefaultFallbackTcpUrls : [])];
    public (string Host, int Port)[] StunServers => [(StunHost, StunPort), .. FallbackStunServers ?? (StunHost == DefaultStunHost && StunPort == DefaultStunPort ? DefaultFallbackStunServers : [])];
    internal TimeSpan AttemptTimeout(int attempt, int fallbackSeconds) => TimeSpan.FromSeconds(attempt == 0 ? TimeoutSeconds : Math.Min(TimeoutSeconds, fallbackSeconds));
}
public static class ProxyProbe
{
    private const int FallbackTcpSeconds = 6, FallbackStunSeconds = 4;
    public static async Task<ProbeResult> RunTcpAsync(ProxyProfile profile, ProbeOptions? options = null, CancellationToken ct = default)
    {
        var tcp = await CheckTcp(profile, options ?? new(), ct); ct.ThrowIfCancellationRequested();
        return new(profile.Id, tcp.Reachable, tcp.Success || tcp.SocksConnected, tcp.Success, false, tcp.Exit, null, tcp.DurationMs,
            tcp.Success ? "TCP 實際 IP 已取得；UDP 與所在地將於背景補測。" : tcp.Message, DateTimeOffset.UtcNow) {
            CheckId = Guid.NewGuid(), UdpPending = tcp.Success, UdpChecked = false, TcpFailure = tcp.Failure,
            ConnectLatencyMs = tcp.ConnectMs, TotalDurationMs = tcp.DurationMs,
            LocationMessage = tcp.Success ? "等待背景查詢" : "未取得 TCP 實際 IP，未查詢所在地"
        };
    }
    public static async Task<ProbeResult> SupplementAsync(ProxyProfile profile, ProbeResult tcp, ProbeOptions? options = null, CancellationToken ct = default)
    {
        if (!tcp.Tcp || !tcp.UdpPending) return tcp;
        var timer = Stopwatch.StartNew();
        var udpTask = CheckUdp(profile, options ?? new(), ct);
        var locationTask = IpLocationLookup.EnrichAsync(profile, tcp, ct);
        var udp = await udpTask; long communicationMs = tcp.LatencyMs + timer.ElapsedMilliseconds;
        var location = await locationTask; ct.ThrowIfCancellationRequested();
        return tcp with {
            Udp = udp.Success, UdpPending = false, UdpChecked = true, UdpExit = udp.Exit, UdpLatencyMs = udp.LatencyMs,
            Location = location.Location, LocationMessage = location.LocationMessage, TotalDurationMs = communicationMs,
            At = DateTimeOffset.UtcNow, Message = udp.Success ? "TCP／UDP 出口皆已實測；仍須從受管窗口確認實際出口。" : udp.Message
        };
    }
    public static async Task<ProbeResult> RunAsync(ProxyProfile profile, ProbeOptions? options = null, CancellationToken ct = default)
    {
        options ??= new(); ct.ThrowIfCancellationRequested(); var timer = Stopwatch.StartNew();
        var tcpTask = CheckTcp(profile, options, ct);
        var udpTask = CheckUdp(profile, options, ct);
        await Task.WhenAll(tcpTask, udpTask); ct.ThrowIfCancellationRequested();
        var tcp = await tcpTask; var udp = await udpTask;
        string message = tcp.Success && udp.Success ? "TCP／UDP 出口皆已實測；仍須從受管窗口確認實際出口。" : string.Join(' ', new[] { tcp.Message, udp.Message }.Where(s => s.Length > 0));
        return new(profile.Id, tcp.Reachable || udp.Authenticated, tcp.Success || tcp.SocksConnected || udp.Authenticated, tcp.Success, udp.Success,
            tcp.Exit, udp.Exit, tcp.DurationMs, message, DateTimeOffset.UtcNow)
            { ConnectLatencyMs = tcp.ConnectMs, UdpLatencyMs = udp.LatencyMs, TotalDurationMs = timer.ElapsedMilliseconds, TcpFailure = tcp.Failure };
    }
    // Whether a web page answers through the node. Nothing of it is kept.
    public static async Task<bool> PageOpensAsync(ProxyProfile profile, string url, TimeSpan limit, CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(limit);
        try {
            using var handler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false,
                ConnectCallback = async (context, token) => await SocksClient.ConnectAsync(profile, context.DnsEndPoint.Host, context.DnsEndPoint.Port, token) };
            using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            return (int)response.StatusCode < 400;
        } catch (Exception ex) when (NetworkFailure(ex)) { ct.ThrowIfCancellationRequested(); return false; }
    }
    private sealed record TcpCheck(bool Reachable, bool Success, bool SocksConnected, ProbeFailureKind Failure, string? Exit, long? ConnectMs, long DurationMs, string Message);
    private sealed record UdpCheck(bool Authenticated, bool Success, string? Exit, long? LatencyMs, string Message);
    private static bool NetworkFailure(Exception ex) => ex is IOException or SocketException or HttpRequestException or OperationCanceledException or ObjectDisposedException;
    private static async Task<TcpCheck> CheckTcp(ProxyProfile profile, ProbeOptions options, CancellationToken ct)
    {
        var timer = Stopwatch.StartNew(); long? connectLatency = null; bool socksConnected = false, relayed = false;
        try {
            using var open = CancellationTokenSource.CreateLinkedTokenSource(ct); open.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
            using (await SocksClient.OpenProxyAsync(profile, open.Token)) connectLatency = timer.ElapsedMilliseconds;
        }
        catch (Exception ex) when (NetworkFailure(ex))
        { return new(false, false, false, ProbeFailureKind.Hard, null, null, timer.ElapsedMilliseconds, "TCP 檢測失敗：無法連線至節點，未切換直連。"); }
        // The first service gets the full budget; each fallback only a short one, so a dead echo service cannot stall the check.
        string[] urls = options.TcpUrls;
        for (int i = 0; i < urls.Length && !ct.IsCancellationRequested; i++) {
            RelayProbeStream? relay = null;
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct); attempt.CancelAfter(options.AttemptTimeout(i, FallbackTcpSeconds));
            try {
                using var handler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false,
                    ConnectCallback = async (context, token) => {
                        var stream = await SocksClient.ConnectAsync(profile, context.DnsEndPoint.Host, context.DnsEndPoint.Port, token);
                        return relay = new RelayProbeStream(stream);
                    } };
                using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
                using var response = await client.GetAsync(urls[i], HttpCompletionOption.ResponseHeadersRead, attempt.Token);
                response.EnsureSuccessStatusCode();
                await using var body = await response.Content.ReadAsStreamAsync(attempt.Token);
                byte[] bytes = new byte[129]; int length = 0;
                while (length < bytes.Length) { int read = await body.ReadAsync(bytes.AsMemory(length), attempt.Token); if (read == 0) break; length += read; }
                if (length > 128) throw new IOException("出口檢測回覆過長。");
                var text = System.Text.Encoding.UTF8.GetString(bytes, 0, length).Trim();
                if (!IPAddress.TryParse(text, out var ip)) throw new IOException("出口檢測未回覆 IP。");
                return new(true, true, true, ProbeFailureKind.None, ip.ToString(), connectLatency, timer.ElapsedMilliseconds, "");
            }
            catch (Exception ex) when (NetworkFailure(ex)) { socksConnected |= relay is not null; relayed |= relay?.Received == true; }
        }
        // Soft only when the relay demonstrably carried data. A CONNECT reply followed by silence from every service is
        // what an inbound that answers before dialing (or an exit that cannot relay) looks like: that is a node failure.
        if (relayed) return new(true, false, true, ProbeFailureKind.Soft, null, connectLatency, timer.ElapsedMilliseconds, "TCP 出口檢測服務未回應；節點可轉送資料，不視為節點故障，未切換直連。");
        return socksConnected
            ? new(true, false, true, ProbeFailureKind.Hard, null, connectLatency, timer.ElapsedMilliseconds, "TCP 檢測失敗：節點接受連線但沒有轉送任何資料，未切換直連。")
            : new(true, false, false, ProbeFailureKind.Hard, null, connectLatency, timer.ElapsedMilliseconds, "TCP 檢測失敗：SOCKS 驗證或連線被拒，未切換直連。");
    }
    private static async Task<UdpCheck> CheckUdp(ProxyProfile profile, ProbeOptions options, CancellationToken ct)
    {
        bool authenticated = false;
        try
        {
            using var associate = CancellationTokenSource.CreateLinkedTokenSource(ct); associate.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
            using var assoc = await SocksClient.AssociateAsync(profile, associate.Token);
            authenticated = true;
            var servers = options.StunServers;
            for (int i = 0; i < servers.Length && !ct.IsCancellationRequested; i++) {
                var (host, port) = servers[i];
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct); attempt.CancelAfter(options.AttemptTimeout(i, FallbackStunSeconds));
                try {
                    IPAddress? dest = null;
                    if (options.RemoteStunDns) IPAddress.TryParse(host, out dest);
                    else dest = (await Dns.GetHostAddressesAsync(host, attempt.Token)).First(a => a.AddressFamily == AddressFamily.InterNetwork);
                    byte[] request = new byte[20]; request[1] = 1; BinaryPrimitives.WriteUInt32BigEndian(request.AsSpan(4), 0x2112a442); RandomNumberGenerator.Fill(request.AsSpan(8));
                    var udpTimer = Stopwatch.StartNew();
                    if (dest is null) await assoc.SendDomainAsync(host, port, request, attempt.Token);
                    else await assoc.SendAsync(dest, port, request, attempt.Token);
                    // One association serves every server: ignore late replies from an earlier server or another transaction.
                    while (true) {
                        var reply = await assoc.ReceiveAsync(attempt.Token);
                        if (dest is not null && !reply.Source.Address.Equals(dest) || reply.Source.Port != port) continue;
                        string exit;
                        try { exit = ParseStun(reply.Payload, request.AsSpan(8, 12)); } catch (IOException) { continue; }
                        return new(authenticated, true, exit, udpTimer.ElapsedMilliseconds, "");
                    }
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or InvalidOperationException && !ct.IsCancellationRequested) { }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException or InvalidOperationException) { }
        return new(authenticated, false, null, null, authenticated ? "UDP 未完成實際 STUN 收發，不視為可用。" : "UDP 關聯未成功，不視為可用。");
    }
    // Records whether any byte came back through the relay after the SOCKS CONNECT reply.
    private sealed class RelayProbeStream(Stream inner) : Stream
    {
        public bool Received { get; private set; }
        private int Mark(int read) { if (read > 0) Received = true; return read; }
        public override bool CanRead => inner.CanRead;
        public override bool CanWrite => inner.CanWrite;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
        public override int Read(byte[] buffer, int offset, int count) => Mark(inner.Read(buffer, offset, count));
        public override int Read(Span<byte> buffer) => Mark(inner.Read(buffer));
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => Mark(await inner.ReadAsync(buffer, ct));
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override void Write(ReadOnlySpan<byte> buffer) => inner.Write(buffer);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => inner.WriteAsync(buffer, ct);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => inner.WriteAsync(buffer, offset, count, ct);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
        public override async ValueTask DisposeAsync() { await inner.DisposeAsync(); await base.DisposeAsync(); }
    }
    public static string ParseStun(ReadOnlySpan<byte> response, ReadOnlySpan<byte> transaction)
    {
        if (response.Length < 20 || BinaryPrimitives.ReadUInt16BigEndian(response) != 0x0101 || BinaryPrimitives.ReadUInt32BigEndian(response[4..]) != 0x2112a442 || !response.Slice(8, 12).SequenceEqual(transaction)) throw new IOException("STUN 回覆不符。");
        int end = 20 + BinaryPrimitives.ReadUInt16BigEndian(response[2..]); if (end > response.Length) throw new IOException("STUN 長度不符。");
        for (int i = 20; i + 4 <= end;)
        {
            int type = BinaryPrimitives.ReadUInt16BigEndian(response[i..]), length = BinaryPrimitives.ReadUInt16BigEndian(response[(i + 2)..]); i += 4;
            if (i + length > end) throw new IOException("STUN 屬性截斷。");
            if ((type == 0x20 || type == 1) && length >= 8 && response[i + 1] == 1)
            {
                uint ip = BinaryPrimitives.ReadUInt32BigEndian(response[(i + 4)..]); if (type == 0x20) ip ^= 0x2112a442;
                Span<byte> bytes = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(bytes, ip); return new IPAddress(bytes).ToString();
            }
            i += (length + 3) & ~3;
        }
        throw new IOException("STUN 缺少 IPv4 出口。");
    }
}
