using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Controls;
using WindowSocks.Core;

namespace WindowSocks.Desktop;

// Windows of running sandbox/browser instances: identification colour on the frame (Windows 11 DWM
// border/caption colours) and tiling over a monitor's work area.
public static partial class InstanceWindows
{
    public sealed record Group(string Key, string Name, string Color, ProcessIdentity[] Members);
    public sealed record Screen(LayoutRect Work, bool Primary);

    // Identification colour per sandbox/browser target key.
    public static Dictionary<string, string> KeyColors(Snapshot state)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var sandbox = InstanceColors.ForSandboxes(state.SandboxInstances);
        foreach (var p in state.SandboxInstances) result[p.TargetKey] = InstanceColors.Hex(sandbox[p.Id]);
        var browser = InstanceColors.ForBrowsers(state.BrowserInstances);
        foreach (var p in state.BrowserInstances) result[p.TargetKey] = InstanceColors.Hex(browser[p.Id]);
        return result;
    }
    // Running instances (optionally only the given target keys) in name order.
    public static Group[] Groups(Snapshot? state, IEnumerable<string>? keys = null)
    {
        if (state is null) return [];
        var colors = KeyColors(state); var only = keys?.ToHashSet(StringComparer.Ordinal);
        return state.Targets.Where(t => t.Kind is "Sandbox" or "Browser" && t.Running && t.Processes.Length > 0 && colors.ContainsKey(t.Key) && (only is null || only.Contains(t.Key)))
            .GroupBy(t => t.Key).Select(g => g.First())
            .Select(t => new Group(t.Key, t.Name, colors[t.Key], t.Processes.Distinct().ToArray()))
            .OrderBy(g => g.Name, NaturalComparer.Instance).ThenBy(g => g.Key, StringComparer.Ordinal).ToArray();
    }

    public static bool HasWindow(ProcessIdentity[] members)
    {
        var pids = members.Select(p => (uint)p.Pid).ToHashSet(); bool found = false;
        EnumWindows((window, _) => { if (!IsWindowVisible(window)) return true; GetWindowThreadProcessId(window, out uint pid); return !(found = pids.Contains(pid)); }, 0);
        return found;
    }
    // Launchers that are alone and show no window; the service uses this to release a place after a game was closed.
    public static string[] Windowless(InstanceBinding[] bindings)
    {
        var alone = bindings.Where(IdleLaunchers.Candidate).ToArray();
        if (alone.Length == 0) return [];
        var visible = new HashSet<uint>();
        // A minimised window still counts; only a program with nothing to restore is windowless.
        bool complete = EnumWindows((window, _) => { if (IsWindowVisible(window)) { GetWindowThreadProcessId(window, out uint pid); visible.Add(pid); } return true; }, 0);
        return !complete ? [] : alone.Where(b => !b.Processes.Any(p => visible.Contains((uint)p.Pid))).Select(b => b.TargetKey).ToArray();
    }

    // ---- colouring ----
    private static readonly object PaintGate = new();
    private static readonly Dictionary<nint, string> Painted = [];
    // Colours new windows of the groups and returns the rest to the system colour. Safe to call often.
    public static void Paint(Group[] groups)
    {
        lock (PaintGate) {
            var colorByPid = Live(groups).ToDictionary(pair => pair.Key, pair => groups[pair.Value].Color);
            var seen = new HashSet<nint>();
            if (colorByPid.Count > 0)
                foreach (var (window, pid) in TopLevel(colorByPid.Keys.ToHashSet())) {
                    string color = colorByPid[pid]; seen.Add(window);
                    if (Painted.TryGetValue(window, out var done) && done == color) continue;
                    SetFrame(window, color); Painted[window] = color;
                }
            foreach (var window in Painted.Keys.Where(w => !seen.Contains(w)).ToArray()) {
                if (IsWindow(window)) ResetFrame(window);
                Painted.Remove(window);
            }
        }
    }
    // ---- stuck browser dialogs ----
    // Edge/Chrome can open a modal dialog whose web content never loads (e.g. Edge's "同步您的設定檔" on a
    // new instance profile): it stays a tiny box and disables the whole browser window, so nothing is clickable.
    private static readonly Dictionary<nint, DateTime> CollapsedSince = [];
    public static bool LooksCollapsed(string className, int logicalWidth, int logicalHeight) =>
        className == "Chrome_WidgetWin_1" && logicalWidth is > 0 and < 100 && logicalHeight is > 0 and < 200;
    // Closes such dialogs of browser instances once they have stayed collapsed for the grace period;
    // returns the names of the instances whose window was unlocked.
    public static string[] CloseCollapsedDialogs(Group[] groups, TimeSpan grace, Func<string, int, int, bool>? looksCollapsed = null) => WithPerMonitorDpi(() => {
        lock (PaintGate) {
            var browsers = groups.Where(g => g.Key.StartsWith(BrowserInstances.KeyPrefix, StringComparison.Ordinal)).ToArray();
            var live = Live(browsers); var now = DateTime.UtcNow;
            var seen = new HashSet<nint>(); var unlocked = new List<string>();
            if (live.Count > 0)
                EnumWindows((window, _) => {
                    if (!IsWindowVisible(window)) return true;
                    nint owner = GetWindow(window, GW_OWNER);
                    if (owner == 0 || IsWindowEnabled(owner)) return true;
                    GetWindowThreadProcessId(window, out uint pid);
                    if (!live.TryGetValue((int)pid, out int index) || !GetWindowRect(window, out var rect)) return true;
                    uint dpi = GetDpiForWindow(window); if (dpi == 0) dpi = 96;
                    var name = new System.Text.StringBuilder(64); GetClassName(window, name, name.Capacity);
                    int width = (int)((rect.Right - rect.Left) * 96L / dpi), height = (int)((rect.Bottom - rect.Top) * 96L / dpi);
                    if (!(looksCollapsed ?? LooksCollapsed)(name.ToString(), width, height)) return true;
                    seen.Add(window);
                    if (!CollapsedSince.TryGetValue(window, out var since)) CollapsedSince[window] = now;
                    else if (now - since >= grace) { PostMessage(window, WM_CLOSE, 0, 0); CollapsedSince.Remove(window); unlocked.Add(browsers[index].Name); }
                    return true;
                }, 0);
            foreach (var window in CollapsedSince.Keys.Where(w => !seen.Contains(w)).ToArray()) CollapsedSince.Remove(window);
            return unlocked.Distinct().ToArray();
        }
    });

    private static void SetFrame(nint window, string hex)
    {
        uint color = InstanceColors.ColorRef(hex), text = InstanceColors.PrefersDarkText(hex) ? 0x00202020u : 0x00FFFFFFu;
        DwmSetWindowAttribute(window, DWMWA_BORDER_COLOR, ref color, sizeof(uint));
        DwmSetWindowAttribute(window, DWMWA_CAPTION_COLOR, ref color, sizeof(uint));
        DwmSetWindowAttribute(window, DWMWA_TEXT_COLOR, ref text, sizeof(uint));
    }
    private static void ResetFrame(nint window)
    {
        uint value = DWMWA_COLOR_DEFAULT;
        DwmSetWindowAttribute(window, DWMWA_BORDER_COLOR, ref value, sizeof(uint));
        DwmSetWindowAttribute(window, DWMWA_CAPTION_COLOR, ref value, sizeof(uint));
        DwmSetWindowAttribute(window, DWMWA_TEXT_COLOR, ref value, sizeof(uint));
    }

    // ---- arrangement ----
    // Monitors in physical pixels, left to right then top to bottom.
    public static Screen[] Screens() => WithPerMonitorDpi(() => {
        var list = new List<Screen>();
        EnumDisplayMonitors(0, 0, (monitor, _, _, _) => {
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(monitor, ref info)) list.Add(new(new(info.rcWork.Left, info.rcWork.Top, info.rcWork.Right - info.rcWork.Left, info.rcWork.Bottom - info.rcWork.Top), (info.dwFlags & 1) != 0));
            return true;
        }, 0);
        return list.OrderBy(s => s.Work.X).ThenBy(s => s.Work.Y).ToArray();
    });
    public static string ScreenLabel(Screen screen, int index) => $"螢幕 {index + 1}{(screen.Primary ? "（主螢幕）" : "")} · {screen.Work.Width}×{screen.Work.Height}";

    // Tiles every visible window of the groups (group order, then window order); monitor -1 spreads them over all monitors.
    public static int Arrange(Group[] groups, int monitor, bool framed = false) => WithPerMonitorDpi(() => {
        var screens = Screens();
        var order = Live(groups);
        var windows = TopLevel(order.Keys.ToHashSet()).Select((w, i) => (w.Window, Group: order[w.Pid], Index: i)).OrderBy(w => w.Group).ThenBy(w => w.Index).Select(w => w.Window).ToArray();
        var cells = WindowGrid.Plan(windows.Length, screens.Select(s => s.Work).ToArray(), monitor);
        for (int i = 0; i < windows.Length && i < cells.Length; i++) {
            var cell = cells[i];
            if (framed) { int t = FrameThickness(GetDpiForWindow(windows[i])); cell = new(cell.X + t, cell.Y + t, Math.Max(1, cell.Width - 2 * t), Math.Max(1, cell.Height - 2 * t)); }
            Place(windows[i], cell);
        }
        return Math.Min(windows.Length, cells.Length);
    });
    private static void Place(nint window, LayoutRect cell)
    {
        if (IsIconic(window) || IsZoomed(window)) ShowWindow(window, SW_RESTORE);
        for (int pass = 0; pass < 2; pass++) { // a second pass settles windows that rescaled after moving to another DPI
            // Windows 10/11 frames have invisible resize borders; grow the rectangle so the visible frames meet.
            int left = 0, top = 0, right = 0, bottom = 0;
            if (GetWindowRect(window, out var outer) && DwmGetWindowAttribute(window, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT visible, Marshal.SizeOf<RECT>()) == 0) {
                left = Math.Max(0, visible.Left - outer.Left); top = Math.Max(0, visible.Top - outer.Top);
                right = Math.Max(0, outer.Right - visible.Right); bottom = Math.Max(0, outer.Bottom - visible.Bottom);
            }
            SetWindowPos(window, HWND_TOP, cell.X - left, cell.Y - top, cell.Width + left + right, cell.Height + top + bottom, SWP_NOACTIVATE | SWP_NOOWNERZORDER);
        }
    }

    // Fills a menu with one entry per monitor plus "all monitors".
    public static void FillArrangeMenu(ItemsControl menu, Func<Group[]> groups, Action<string> report)
    {
        menu.Items.Clear();
        var screens = Screens();
        void Add(string header, int monitor) {
            var item = new MenuItem { Header = header };
            item.Click += async (_, _) => {
                var selected = groups();
                if (selected.Length == 0) { report("沒有執行中的多開實例可排列。"); return; }
                try {
                    bool framed = UiPreferences.Current.ColorInstanceWindows;
                    int moved = await Task.Run(() => Arrange(selected, monitor, framed));
                    report(moved == 0 ? "找不到可排列的實例視窗（視窗可能尚未開啟或已最小化到系統匣）。" : $"已排列 {moved} 個視窗（{selected.Length} 個實例）。");
                } catch (Exception ex) when (ex is not OutOfMemoryException) { report("排列視窗失敗：" + ex.Message); }
            };
            menu.Items.Add(item);
        }
        for (int i = 0; i < screens.Length; i++) Add("排列到" + ScreenLabel(screens[i], i), i);
        if (screens.Length > 1) { menu.Items.Add(new Separator()); Add($"分散到全部 {screens.Length} 個螢幕", -1); }
    }

    // ---- window enumeration ----
    // Member PIDs whose process is still the one the service reported (creation time matches), mapped to the group index.
    private static Dictionary<int, int> Live(Group[] groups)
    {
        var result = new Dictionary<int, int>();
        for (int i = 0; i < groups.Length; i++)
            foreach (var member in groups[i].Members)
                if (!result.ContainsKey(member.Pid) && CreatedAt(member.Pid) is { } created && created == member.CreatedFileTime) result[member.Pid] = i;
        return result;
    }
    private static long? CreatedAt(int pid)
    {
        nint process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (process == 0) return null;
        try { return GetProcessTimes(process, out long created, out _, out _, out _) ? created : null; } finally { CloseHandle(process); }
    }
    // Visible, unowned, non-tool, non-cloaked top-level windows of the processes, in z-order.
    private static List<(nint Window, int Pid)> TopLevel(HashSet<int> pids)
    {
        var result = new List<(nint, int)>();
        EnumWindows((window, _) => {
            if (!IsWindowVisible(window) || GetWindow(window, GW_OWNER) != 0) return true;
            GetWindowThreadProcessId(window, out uint pid);
            if (!pids.Contains((int)pid)) return true;
            long exStyle = (long)GetWindowLongPtr(window, GWL_EXSTYLE);
            if ((exStyle & WS_EX_TOOLWINDOW) != 0) return true;
            if (DwmGetWindowAttribute(window, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
            if (!GetWindowRect(window, out var rect) || rect.Right - rect.Left < 120 || rect.Bottom - rect.Top < 80) return true;
            result.Add((window, (int)pid));
            return true;
        }, 0);
        return result;
    }
    private static T WithPerMonitorDpi<T>(Func<T> action)
    {
        nint previous = 0;
        try { previous = SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2); } catch (EntryPointNotFoundException) { }
        try { return action(); } finally { if (previous != 0) SetThreadDpiAwarenessContext(previous); }
    }

    private sealed class NaturalComparer : IComparer<string>
    {
        public static readonly NaturalComparer Instance = new();
        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] private static extern int StrCmpLogicalW(string a, string b);
        public int Compare(string? x, string? y) => StrCmpLogicalW(x ?? "", y ?? "");
    }

    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9, DWMWA_CLOAKED = 14, DWMWA_BORDER_COLOR = 34, DWMWA_CAPTION_COLOR = 35, DWMWA_TEXT_COLOR = 36;
    private const uint DWMWA_COLOR_DEFAULT = 0xFFFFFFFF;
    private const int GWL_EXSTYLE = -20, GW_OWNER = 4, SW_RESTORE = 9;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessTimes(nint process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
    private const long WS_EX_TOOLWINDOW = 0x80;
    private const uint SWP_NOACTIVATE = 0x10, SWP_NOOWNERZORDER = 0x200;
    private static readonly nint HWND_TOP = 0, DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = -4;
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }
    private delegate bool EnumWindowsProc(nint window, nint parameter);
    private delegate bool MonitorEnumProc(nint monitor, nint dc, nint rect, nint parameter);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, nint parameter);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint window);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(nint window);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint window, System.Text.StringBuilder name, int capacity);
    [DllImport("user32.dll")] private static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);
    private const uint WM_CLOSE = 0x0010;
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] private static extern bool IsZoomed(nint window);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, int command);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out RECT rect);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint window, int command);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(nint dc, nint clip, MonitorEnumProc callback, nint parameter);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(nint monitor, ref MONITORINFO info);
    [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint window, int attribute, ref uint value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out RECT value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);
}
