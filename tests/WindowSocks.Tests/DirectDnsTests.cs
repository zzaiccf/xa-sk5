using System.Text;
using WindowSocks.Core;
using Xunit;

namespace WindowSocks.Tests;

// Under the global proxy, remote-control service names resolve directly so a node outage never cuts remote access.
public sealed class DirectDnsTests
{
    [Fact] public void OnlyRemoteControlNamesInPlainDnsQueriesGoDirect()
    {
        Assert.True(NativeEngine.SetDirectDnsDomains(["xaomao.tw", "todesk.com"]));
        try {
            Assert.Equal(1, Direct(Query("rd.xaomao.tw")));
            Assert.Equal(1, Direct(Query("RD.XAOMAO.TW")));
            Assert.Equal(1, Direct(Query("xaomao.tw")));
            Assert.Equal(1, Direct(Query("a.b.todesk.com")));
            Assert.Equal(0, Direct(Query("evilxaomao.tw")));
            Assert.Equal(0, Direct(Query("xaomao.tw.example.com")));
            Assert.Equal(0, Direct(Query("www.google.com")));
            Assert.Equal(0, Direct(Query("rd.xaomao.tw", port: 5353)));
            Assert.Equal(0, Direct(Query("rd.xaomao.tw", response: true)));
            var cut = Query("rd.xaomao.tw"); Assert.Equal(0, Direct(cut[..(cut.Length - 6)]));
            Assert.False(NativeEngine.SetDirectDnsDomains(["bad domain"]));
            Assert.True(NativeEngine.SetDirectDnsDomains([]));
            Assert.Equal(0, Direct(Query("rd.xaomao.tw")));
            Assert.True(NativeEngine.SetDirectDnsDomains(RemoteControlBypass.DnsDomains));
            Assert.Equal(1, Direct(Query("relay.xaomao.tw")));
        } finally { NativeEngine.SetDirectDnsDomains([]); }
    }

    private static int Direct(byte[] packet) => NativeEngine.Core_DirectDnsForTest(packet, (uint)packet.Length);
    private static byte[] Query(string name, int port = 53, bool response = false)
    {
        var dns = new List<byte> { 0x12, 0x34, response ? (byte)0x81 : (byte)0x01, response ? (byte)0x80 : (byte)0x00, 0, 1, 0, 0, 0, 0, 0, 0 };
        foreach (string label in name.Split('.')) { dns.Add((byte)label.Length); dns.AddRange(Encoding.ASCII.GetBytes(label)); }
        dns.AddRange(new byte[] { 0, 0, 1, 0, 1 });
        int total = 20 + 8 + dns.Count; var packet = new byte[total];
        packet[0] = 0x45; packet[2] = (byte)(total >> 8); packet[3] = (byte)total; packet[8] = 64; packet[9] = 17;
        new byte[] { 192, 168, 1, 10, 192, 168, 1, 1 }.CopyTo(packet, 12);
        packet[20] = 0xC3; packet[21] = 0x50; packet[22] = (byte)(port >> 8); packet[23] = (byte)port;
        int udp = 8 + dns.Count; packet[24] = (byte)(udp >> 8); packet[25] = (byte)udp;
        dns.CopyTo(packet, 28);
        return packet;
    }
}
