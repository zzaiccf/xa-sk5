using System.Runtime.InteropServices;

namespace WindowSocks.Core;

public static class NativeEngine
{
    private const string Dll = "WindowSocksNative.dll";
    private static readonly Lazy<bool> sandboxGuardSupport = new(() => {
        if (!NativeLibrary.TryLoad(Path.Combine(AppContext.BaseDirectory, Dll), out var library)) return false;
        try { return NativeLibrary.TryGetExport(library, "Core_SupportsSandboxGuards", out _); } finally { NativeLibrary.Free(library); }
    });
    public static bool SupportsSandboxGuards => Present && sandboxGuardSupport.Value;
    private static readonly Lazy<bool> p0RoutingSafety = new(() => {
        if (!NativeLibrary.TryLoad(Path.Combine(AppContext.BaseDirectory, Dll), out var library)) return false;
        try { return NativeLibrary.TryGetExport(library, "Core_SupportsP0RoutingSafety", out _); } finally { NativeLibrary.Free(library); }
    });
    public static bool SupportsP0RoutingSafety => Present && p0RoutingSafety.Value;
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int Core_CheckSandboxIdentity();
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int Core_SandboxIdentityState();
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)] public static extern void Core_SandboxIdentityDetail(System.Text.StringBuilder buffer, int capacity);
    [StructLayout(LayoutKind.Sequential)] public struct Rule
    { public uint Pid, Proxy; public ulong Created; public uint Blocked, Reserved; }
    [StructLayout(LayoutKind.Sequential)] public struct Traffic
    { public ulong Sent, Received, Dropped; }
    [StructLayout(LayoutKind.Sequential)] public struct GatewayRule
    { public uint Source, Pid, Proxy, Blocked; public ulong Created; }
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int Core_ReplaceGatewayRules([In] GatewayRule[] rules, uint count);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int Core_StartGateway(uint network, uint mask, uint host, uint interfaceIndex);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void Core_StopGateway();
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int Core_GatewayRunning();
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int Core_GatewayRouteForTest(uint source, out uint proxy);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int Core_GatewayTranslationForTest([In, Out] byte[] packet, uint length, uint guest, uint destination, uint host, uint interfaceIndex, int reply, out uint outbound);
    private static readonly Lazy<bool> vmwareSupport = new(() => {
        if (!NativeLibrary.TryLoad(Path.Combine(AppContext.BaseDirectory, Dll), out var library)) return false;
        try { return NativeLibrary.TryGetExport(library, nameof(Core_StartGateway), out _); } finally { NativeLibrary.Free(library); }
    });
    public static bool SupportsVmwareGateway => Present && vmwareSupport.Value;
    private static readonly Lazy<bool> vmwareLocalSupport = new(() => {
        if (!NativeLibrary.TryLoad(Path.Combine(AppContext.BaseDirectory, Dll), out var library)) return false;
        try { return NativeLibrary.TryGetExport(library, "Core_GatewayLocalSupported", out _); } finally { NativeLibrary.Free(library); }
    });
    public static bool SupportsVmwareLocalNetwork => SupportsVmwareGateway && vmwareLocalSupport.Value;
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern nuint Core_GatewayOpenLocalForTest(uint destination, ushort port, int udp);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern uint Core_GatewayDestinationForTest(uint host, uint destination, ushort port, int local);
    [StructLayout(LayoutKind.Sequential)] public struct FlowEvent
    {
        public ulong Sequence, Flow, At, Created, Sent, Received;
        public uint Pid, Proxy, Source, Destination, SourcePort, DestinationPort, Protocol, Stage, Error, Reserved;
    }
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int Core_SetProxy(uint id, [MarshalAs(UnmanagedType.LPUTF8Str)] string host, ushort port, [MarshalAs(UnmanagedType.LPUTF8Str)] string user, [MarshalAs(UnmanagedType.LPUTF8Str)] string password);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int Core_ReplaceRules([In] Rule[] rules, uint count);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)] public static extern int Core_ReplacePolicy([In] Rule[] rules, uint count, string guards);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)] public static extern int Core_ReplacePolicyEx([In] Rule[] rules, uint count, string guards, uint globalProxy, uint globalState, uint bypassLan);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)] public static extern int Core_ReplacePolicyEx2([In] Rule[] rules, uint count, string guards, uint globalProxy, uint globalState, uint bypassLan,
        uint bypassRemoteControl, string remoteImages, uint rdpPid, ulong rdpCreated, uint rdpPort);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern uint Core_GetDescendants(uint pid, ulong birth, [Out] Rule[] output, uint capacity);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int Core_ProcessHandoffMode(uint pid, ulong birth);
    private static readonly Lazy<bool> handoffSupport = new(() => {
        if (!NativeLibrary.TryLoad(Path.Combine(AppContext.BaseDirectory, Dll), out var library)) return false;
        try { return NativeLibrary.TryGetExport(library, nameof(Core_ProcessHandoffMode), out _); } finally { NativeLibrary.Free(library); }
    });
    public static bool SupportsProcessHandoffs => Present && handoffSupport.Value;
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int Core_GlobalBypassForTest([In] byte[] packet, uint length);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int Core_DirectDnsForTest([In] byte[] packet, uint length);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)] private static extern int Core_SetDirectDnsDomains(string domains);
    // Names the global proxy resolves directly (remote-control services). Older cores lack the export.
    public static bool SetDirectDnsDomains(IEnumerable<string> domains)
    {
        if (!Present) return false;
        try { return Core_SetDirectDnsDomains(string.Join('\0', domains) + "\0\0") != 0; } catch (EntryPointNotFoundException) { return false; }
    }
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)] public static extern int Core_SetOwner(string sid);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int Core_RouteForTest(uint pid, ulong birth, int ipv6, out uint proxy);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int Core_RoutePacketForTest(uint pid, ulong birth, int ipv6, ushort localPort, out uint proxy);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int Core_RelayErrorForTest([In] byte[] packet, uint length);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int Core_LocalCommunicationForTest([In] byte[] packet, uint length);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void Core_ClearGuards();
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)] public static extern void Core_AddGuard(string path);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)] public static extern void Core_SetGuards(string paths);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)] public static extern int Core_Start(string path);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void Core_Stop();
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int Core_ReplaceCapture();
    // VPN mode: the adapter instead of the driver. wintun.dll is the official signed file next to this program.
    public const string VpnLibrary = "wintun.dll";
    private static readonly Lazy<bool> vpnSupport = new(() => {
        if (!NativeLibrary.TryLoad(Path.Combine(AppContext.BaseDirectory, Dll), out var library)) return false;
        try { return NativeLibrary.TryGetExport(library, "Core_VpnSupported", out _); } finally { NativeLibrary.Free(library); }
    });
    private static bool VpnCore => Present && vpnSupport.Value;
    public static bool SupportsVpn => VpnCore && File.Exists(Path.Combine(AppContext.BaseDirectory, VpnLibrary));
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)] public static extern int Core_VpnStart(string path);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int Core_VpnRoute(int on, int lanDirect);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int Core_VpnRunning();
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern uint Core_VpnInterfaceFor(uint destination);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Core_VpnCleanup();
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)] private static extern int Core_ProgramPath(uint pid, System.Text.StringBuilder buffer, int capacity);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)] private static extern int Core_VpnMessages(System.Text.StringBuilder buffer, int capacity);
    // 0 while Windows may choose the interface, uint.MaxValue while none leads there.
    public static uint VpnInterfaceFor(System.Net.IPAddress destination) => VpnCore ? Core_VpnInterfaceFor(BitConverter.ToUInt32(destination.GetAddressBytes())) : 0;
    // Routes a killed service left on a real interface; the adapter itself ends with the process.
    public static void VpnCleanup() { if (VpnCore) Core_VpnCleanup(); }
    // The image Windows names for a process number. The process is not opened.
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)] private static extern int Core_DriverUsers(string library, [Out] uint[] pids, uint capacity);
    // Other programs that have the packet driver open, as the driver lists them. Empty also when it cannot be told.
    public static uint[] DriverUsers(string library)
    {
        if (!VpnCore || !File.Exists(library)) return [];
        var pids = new uint[64]; int count = Core_DriverUsers(library, pids, (uint)pids.Length);
        return count <= 0 ? [] : pids[..Math.Min(count, pids.Length)];
    }
    public static string ProgramPath(uint pid)
    {
        if (!VpnCore) return "";
        var buffer = new System.Text.StringBuilder(2048); return Core_ProgramPath(pid, buffer, buffer.Capacity) != 0 ? buffer.ToString() : "";
    }
    // The last thing the adapter's library reported, for the log when it does not start.
    public static string VpnMessage()
    {
        if (!VpnCore) return "";
        var buffer = new System.Text.StringBuilder(8192); Core_VpnMessages(buffer, buffer.Capacity);
        return buffer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault(m => m.StartsWith("error", StringComparison.Ordinal)) ?? "";
    }
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int Core_IsRunning();
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern uint Core_LiveFlows();
    // Older cores lack the export; they report no live flows.
    public static uint LiveFlows()
    {
        if (!Present) return 0;
        try { return Core_LiveFlows(); } catch (EntryPointNotFoundException) { return 0; }
    }
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern uint Core_ProxyHeardMs(uint proxy);
    // How long ago this node last delivered something on an open connection; null without one, or with an older core.
    public static TimeSpan? ProxyHeard(uint proxy)
    {
        if (!Present || proxy == 0) return null;
        try { return Core_ProxyHeardMs(proxy) is var ms && ms != uint.MaxValue ? TimeSpan.FromMilliseconds(ms) : null; } catch (EntryPointNotFoundException) { return null; }
    }
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern uint Core_LastError();
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void Core_GetTraffic(uint pid, out Traffic traffic);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void Core_GetProcessStats(uint pid, ulong birth, out Traffic traffic, out uint tcp, out uint udp);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern uint Core_GetFlowEvents([Out] FlowEvent[] events, uint capacity);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern uint Core_RelayForTest(nuint accepted, nuint upstream, uint pid, ulong birth);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int Core_ReadRelayMetrics([Out] ulong[] values, uint capacity);
    // Tests shorten the relay no-progress limit (default 120 s); 0 restores the default.
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void Core_SetRelayStallLimitForTest(uint milliseconds);
    public static RelayPerformance? ReadRelayPerformance()
    {
        if (!Present) return null;
        try {
            var values = new ulong[5];
            return Core_ReadRelayMetrics(values, (uint)values.Length) == values.Length ? new(values[0], values[1], values[2], values[3], values[4]) : null;
        } catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or BadImageFormatException) { return null; }
    }
    public static FlowEvent[] FlowEvents()
    {
        if (!Present) return [];
        var rows = new FlowEvent[1024]; uint count = Core_GetFlowEvents(rows, (uint)rows.Length); return rows.Take(checked((int)count)).ToArray();
    }
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int Core_Connect(nuint socket, [MarshalAs(UnmanagedType.LPUTF8Str)] string target, ushort port, [MarshalAs(UnmanagedType.LPUTF8Str)] string user, [MarshalAs(UnmanagedType.LPUTF8Str)] string password);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int Core_Associate(nuint socket, [MarshalAs(UnmanagedType.LPUTF8Str)] string user, [MarshalAs(UnmanagedType.LPUTF8Str)] string password, out uint ip, out ushort port);
    public static bool Present => File.Exists(Path.Combine(AppContext.BaseDirectory, Dll));
    private static readonly Lazy<bool> remoteControlSupport = new(() => {
        if (!NativeLibrary.TryLoad(Path.Combine(AppContext.BaseDirectory, Dll), out var library)) return false;
        try { return NativeLibrary.TryGetExport(library, nameof(Core_ReplacePolicyEx2), out _); }
        finally { NativeLibrary.Free(library); }
    });
    public static bool SupportsRemoteControlBypass => Present && remoteControlSupport.Value;
    public static bool DriverPresent => File.Exists(Path.Combine(AppContext.BaseDirectory, "WinDivert.dll")) && File.Exists(Path.Combine(AppContext.BaseDirectory, "WinDivert64.sys"));
}
