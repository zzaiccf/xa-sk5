using System.Diagnostics;
using System.Runtime.InteropServices;

namespace WindowSocks.Core;

// WinDivert's kernel driver stays loaded after its last handle closes, until reboot or an explicit
// stop. Once this program has closed its capture, it stops the driver it installed so nothing of
// it remains in the system. A driver installed from another path, or still used by another
// program, is left alone.
public static class WinDivertDriver
{
    public const string ServiceName = "WinDivert";
    public const string Released = "已卸載 WinDivert 驅動。";
    private const uint ManagerConnect = 0x1, QueryConfig = 0x1, QueryStatus = 0x4, Stop = 0x20, ControlStop = 1, Stopped = 1;

    // Returns a log line, or null when there was nothing to do.
    public static string? Release(string ownDriver)
    {
        nint manager = OpenSCManager(null, null, ManagerConnect);
        if (manager == 0) return $"無法檢查 WinDivert 驅動（Windows 錯誤 {Marshal.GetLastWin32Error()}）。";
        try {
            nint service = OpenService(manager, ServiceName, QueryConfig | QueryStatus | Stop);
            if (service == 0) { int error = Marshal.GetLastWin32Error(); return error == 1060 ? null : $"無法開啟 WinDivert 驅動服務（Windows 錯誤 {error}）。"; }
            try {
                if (!QueryServiceStatus(service, out var status)) return $"無法讀取 WinDivert 驅動狀態（Windows 錯誤 {Marshal.GetLastWin32Error()}）。";
                if (status.State == Stopped) return null;
                if (BinaryPath(service) is not { } image || !SameFile(image, ownDriver)) return "WinDivert 驅動不是本程式安裝的，保留不動。";
                if (OtherUser() is { } other) return $"其他程式（{other}）仍在使用 WinDivert，保留驅動。";
                if (!ControlService(service, ControlStop, out _)) {
                    int error = Marshal.GetLastWin32Error();
                    return error == 1062 ? null : $"無法卸載 WinDivert 驅動（Windows 錯誤 {error}）。";
                }
                return Released;
            } finally { CloseServiceHandle(service); }
        } finally { CloseServiceHandle(manager); }
    }

    // Stopping a driver returns before it unloads; its image file stays locked until then.
    public static bool WaitUntilStopped(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true) {
            nint manager = OpenSCManager(null, null, ManagerConnect);
            if (manager == 0) return false;
            try {
                nint service = OpenService(manager, ServiceName, QueryStatus);
                if (service == 0) return Marshal.GetLastWin32Error() == 1060;
                try { if (QueryServiceStatus(service, out var status) && status.State == Stopped) return true; }
                finally { CloseServiceHandle(service); }
            } finally { CloseServiceHandle(manager); }
            if (DateTime.UtcNow >= deadline) return false;
            Thread.Sleep(200);
        }
    }

    // The service image is recorded as an NT path such as \??\C:\Program Files\...\WinDivert64.sys.
    public static bool SameFile(string image, string ownDriver)
    {
        string path = image.Trim().Trim('"');
        if (path.StartsWith(@"\??\", StringComparison.Ordinal)) path = path[4..];
        try { return Path.GetFullPath(path).Equals(Path.GetFullPath(ownDriver), StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    private static string? OtherUser()
    {
        int self = Environment.ProcessId;
        foreach (var process in Process.GetProcesses())
            using (process) {
                if (process.Id == self || process.Id <= 4) continue;
                try {
                    foreach (ProcessModule module in process.Modules)
                        if (module.ModuleName.Equals("WinDivert.dll", StringComparison.OrdinalIgnoreCase)) return process.ProcessName;
                } catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { }
            }
        return null;
    }

    private static string? BinaryPath(nint service)
    {
        QueryServiceConfig(service, 0, 0, out uint needed);
        if (needed == 0) return null;
        nint buffer = Marshal.AllocHGlobal((int)needed);
        try {
            if (!QueryServiceConfig(service, buffer, needed, out _)) return null;
            return Marshal.PtrToStringUni(Marshal.PtrToStructure<ServiceConfig>(buffer).BinaryPathName);
        } finally { Marshal.FreeHGlobal(buffer); }
    }

    [StructLayout(LayoutKind.Sequential)] private struct ServiceStatus { public uint Type, State, Controls, ExitCode, SpecificExitCode, CheckPoint, WaitHint; }
    [StructLayout(LayoutKind.Sequential)] private struct ServiceConfig { public uint ServiceType, StartType, ErrorControl; public nint BinaryPathName, LoadOrderGroup; public uint TagId; public nint Dependencies, StartName, DisplayName; }
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint OpenSCManager(string? machine, string? database, uint rights);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint OpenService(nint manager, string name, uint rights);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool QueryServiceStatus(nint service, out ServiceStatus status);
    [DllImport("advapi32.dll", EntryPoint = "QueryServiceConfigW", SetLastError = true)] private static extern bool QueryServiceConfig(nint service, nint config, uint size, out uint needed);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool ControlService(nint service, uint control, out ServiceStatus status);
    [DllImport("advapi32.dll")] private static extern bool CloseServiceHandle(nint handle);
}
