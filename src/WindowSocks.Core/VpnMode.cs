using System.Net;
using System.Net.Sockets;

namespace WindowSocks.Core;

public static class VpnModePolicy
{
    // One adapter serves the whole computer and does not know whose packet it carries. As soon as a single program has
    // a line of its own, the packet driver has to do it. Empty when the adapter is enough, otherwise what stands against it.
    public static string Blocker(SavedConfig config, bool vmwarePrepared = false)
    {
        if (config.AutoProxy.Enabled) return "自動代理規則會替程式指定線路";
        var following = config.SandboxInstances.Where(p => p.UseLocalNetwork).Select(p => p.TargetKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (config.SandboxInstances.FirstOrDefault(p => !p.UseLocalNetwork) is { } sandbox) return $"沙盒「{sandbox.Name}」有自己的線路";
        if (config.BrowserInstances.FirstOrDefault() is { } browser) return $"瀏覽器「{browser.Name}」有自己的線路";
        if (config.Bindings.FirstOrDefault(b => !following.Contains(b.TargetKey)) is { } binding) return $"「{binding.Name}」有自己的線路";
        if (config.Vmware.Enabled || config.Vmware.Machines.Length > 0 && vmwarePrepared) return "虛擬機規則會使用自己的線路";
        return "";
    }
}

// In VPN mode the way to the internet leads into this service's own adapter. Its own connections, to the node and for
// its checks, name the real interface instead. Does nothing in every other mode and process.
public static class OutsideNetwork
{
    private const SocketOptionName UnicastInterface = (SocketOptionName)31;
    public static void Bind(Socket socket, string host) => Bind(socket, IPAddress.TryParse(host, out var address) ? address : IPAddress.Parse("1.1.1.1"));
    public static void Bind(Socket socket, IPAddress destination)
    {
        if (destination.AddressFamily != AddressFamily.InterNetwork) return;
        uint index = NativeEngine.VpnInterfaceFor(destination);
        if (index == 0) return;
        if (index == uint.MaxValue) throw new SocketException((int)SocketError.NetworkUnreachable);
        socket.SetSocketOption(SocketOptionLevel.IP, UnicastInterface, IPAddress.HostToNetworkOrder((int)index));
    }
}
