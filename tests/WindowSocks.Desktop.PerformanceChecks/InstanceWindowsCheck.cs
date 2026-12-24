using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using WindowSocks.Core;
using WindowSocks.Desktop;

internal static partial class Program
{
    // Real desktop check: two windows of this process are coloured and tiled on the primary monitor, then closed.
    private static async Task RunInstanceWindows()
    {
        var self = Process.GetCurrentProcess();
        var identity = new ProcessIdentity(self.Id, self.StartTime.ToUniversalTime().ToFileTimeUtc());
        var windows = Enumerable.Range(0, 2).Select(i => new Window { Title = "xa sk5 排列測試 " + (i + 1), Width = 420, Height = 300, Left = 80 + i * 40, Top = 80 + i * 40, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual }).ToArray();
        try {
            foreach (var w in windows) w.Show();
            // The colours are read from the screen: windows shown without focus can start behind the one in use.
            foreach (var w in windows) foreach (nint place in new nint[] { -1, -2 }) RaiseForSample(new WindowInteropHelper(w).Handle, place, 0, 0, 0, 0, 0x13);
            await Task.Delay(400);
            var group = new InstanceWindows.Group("sandbox:test", "測試實例", InstanceColors.Hex(0), [identity]);
            var stale = new InstanceWindows.Group("sandbox:stale", "舊程序", InstanceColors.Hex(1), [identity with { CreatedFileTime = identity.CreatedFileTime - 1 }]);
            InstanceWindows.Paint([stale]);
            Check(Sample(windows[0]) is var untouched && !Near(untouched, InstanceColors.Hex(1)), "A reused PID with another creation time was coloured.");
            InstanceWindows.Paint([group]); await Task.Delay(500);
            var caption = Sample(windows[0]);
            Check(Near(caption, InstanceColors.Hex(0)), $"Caption colour was not applied (got #{caption:X6}).");
            await CheckFrames(group, windows[0]);
            var screens = InstanceWindows.Screens(); int primary = Array.FindIndex(screens, s => s.Primary);
            Check(primary >= 0, "No primary monitor found.");
            int moved = await Task.Run(() => InstanceWindows.Arrange([group], primary));
            await Task.Delay(300);
            Check(moved == 2, $"Expected 2 arranged windows, got {moved}.");
            var work = screens[primary].Work;
            var bounds = windows.Select(Visible).ToArray();
            foreach (var b in bounds) Check(b.Left >= work.X - 2 && b.Top >= work.Y - 2 && b.Right <= work.X + work.Width + 2 && b.Bottom <= work.Y + work.Height + 2, $"Window outside work area: {b.Left},{b.Top},{b.Right},{b.Bottom}.");
            Check(bounds[0].Right <= bounds[1].Left + 2 || bounds[1].Right <= bounds[0].Left + 2 || bounds[0].Bottom <= bounds[1].Top + 2 || bounds[1].Bottom <= bounds[0].Top + 2, "Arranged windows overlap.");
            Check(bounds.Sum(b => (long)(b.Right - b.Left) * (b.Bottom - b.Top)) > (long)work.Width * work.Height * 0.9, "Arranged windows do not fill the work area.");
            InstanceWindows.Paint([]); await Task.Delay(500);
            Check(!Near(Sample(windows[0]), InstanceColors.Hex(0)), "Caption colour was not reset when the option is off.");
            await CheckCollapsedDialog(identity, windows[1]);
            Console.WriteLine($"Instance window colour/arrange PASS; monitors {screens.Length}; work {work.Width}x{work.Height}.");
        } finally { foreach (var w in windows) w.Close(); }
    }
    // Thick frame: drawn just outside the window, follows a move, never takes clicks, removed when switched off.
    private static async Task CheckFrames(InstanceWindows.Group group, Window window)
    {
        InstanceWindows.UpdateFrames([group], true); await Task.Delay(500);
        Check(InstanceWindows.FrameCount == 2, $"Expected 2 frames, got {InstanceWindows.FrameCount}.");
        int t = InstanceWindows.FrameThickness((uint)Math.Round(96 * System.Windows.Media.VisualTreeHelper.GetDpi(window).DpiScaleX));
        var b = Visible(window);
        int left = Pixel(b.Left - t / 2 - 1, (b.Top + b.Bottom) / 2);
        Check(Near(left, InstanceColors.Hex(0)), $"Frame is not drawn left of the window (got #{left:X6}, thickness {t}).");
        nint handle = new WindowInteropHelper(window).Handle;
        Check(PointWindow(b.Left - t / 2 - 1, (b.Top + b.Bottom) / 2) is var hit && hit != 0 && !InstanceWindows.IsFrame(hit), "The frame takes mouse input.");
        window.Top += 420; await Task.Delay(700); // clear of the other test window
        var moved = Visible(window);
        int follow = Pixel(moved.Left - t / 2 - 1, (moved.Top + moved.Bottom) / 2);
        Check(Near(follow, InstanceColors.Hex(0)), $"Frame did not follow the moved window (got #{follow:X6}).");
        var extra = new Window { Title = "xa sk5 外框關閉測試", Width = 300, Height = 200, Left = 700, Top = 120, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual };
        extra.Show(); await Task.Delay(300);
        InstanceWindows.UpdateFrames([group], true); await Task.Delay(300);
        Check(InstanceWindows.FrameCount == 3, $"Expected a frame for the new window, got {InstanceWindows.FrameCount}.");
        extra.Close(); await Task.Delay(500);
        Check(InstanceWindows.FrameCount == 2, $"Frame of a closed window was not removed ({InstanceWindows.FrameCount}).");
        InstanceWindows.UpdateFrames([], false); await Task.Delay(400);
        Check(InstanceWindows.FrameCount == 0 && !Near(Pixel(moved.Left - t / 2 - 1, (moved.Top + moved.Bottom) / 2), InstanceColors.Hex(0)), "Frame stayed after switching off.");
        window.Top -= 420;
    }
    private static int Pixel(int x, int y)
    {
        nint previous = SetThreadDpiAwarenessContext(-4);
        try {
            nint dc = GetDC(0);
            try { uint bgr = GetPixel(dc, x, y); return (int)((bgr & 0xFF) << 16 | (bgr & 0xFF00) | (bgr >> 16 & 0xFF)); }
            finally { ReleaseDC(0, dc); }
        } finally { SetThreadDpiAwarenessContext(previous); }
    }
    private static nint PointWindow(int x, int y)
    {
        nint previous = SetThreadDpiAwarenessContext(-4);
        try { return WindowFromPhysicalPoint(new PhysicalPoint { X = x, Y = y }); } finally { SetThreadDpiAwarenessContext(previous); }
    }
    [StructLayout(LayoutKind.Sequential)] private struct PhysicalPoint { public int X, Y; }
    [DllImport("user32.dll")] private static extern nint WindowFromPhysicalPoint(PhysicalPoint point);
    // A tiny owned dialog that disables its browser window is closed after the grace period, and only for browser instances.
    private static async Task CheckCollapsedDialog(ProcessIdentity identity, Window owner)
    {
        Check(InstanceWindows.LooksCollapsed("Chrome_WidgetWin_1", 40, 79), "Edge's collapsed sync dialog size was not recognised.");
        Check(!InstanceWindows.LooksCollapsed("Chrome_WidgetWin_1", 448, 220) && !InstanceWindows.LooksCollapsed("#32770", 40, 79), "A normal dialog was treated as collapsed.");
        var dialog = new Window { Owner = owner, Width = 40, Height = 79, Left = owner.Left + 20, Top = owner.Top + 40, ShowActivated = false, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.Manual };
        bool closed = false; dialog.Closed += (_, _) => closed = true;
        dialog.Show(); nint ownerHandle = new WindowInteropHelper(owner).Handle; EnableWindow(ownerHandle, false); await Task.Delay(300); // a modal dialog disables its owner HWND
        Func<string, int, int, bool> anyClass = (_, width, height) => InstanceWindows.LooksCollapsed("Chrome_WidgetWin_1", width, height);
        var sandbox = new InstanceWindows.Group("sandbox:test", "沙盒", InstanceColors.Hex(0), [identity]);
        var browser = new InstanceWindows.Group(BrowserInstances.KeyPrefix + "test", "Edge 測試", InstanceColors.Hex(1), [identity]);
        try {
            InstanceWindows.CloseCollapsedDialogs([sandbox], TimeSpan.Zero, anyClass); InstanceWindows.CloseCollapsedDialogs([sandbox], TimeSpan.Zero, anyClass);
            await Task.Delay(300); Check(!closed, "A sandbox instance dialog was closed.");
            Check(InstanceWindows.CloseCollapsedDialogs([browser], TimeSpan.FromMilliseconds(400), anyClass).Length == 0, "The dialog was closed before the grace period.");
            await Task.Delay(500);
            var unlocked = InstanceWindows.CloseCollapsedDialogs([browser], TimeSpan.FromMilliseconds(400), anyClass);
            await Task.Delay(500);
            Check(closed && unlocked.SequenceEqual(["Edge 測試"]), $"Collapsed dialog was not closed (closed={closed}, unlocked={unlocked.Length}).");
        } finally { EnableWindow(ownerHandle, true); if (!closed) dialog.Close(); }
    }
    private static bool Near(int rgb, string hex)
    {
        int want = Convert.ToInt32(hex.TrimStart('#'), 16);
        return Enumerable.Range(0, 3).All(i => Math.Abs((rgb >> (i * 8) & 0xFF) - (want >> (i * 8) & 0xFF)) <= 24);
    }
    // Screen pixel in the caption bar (physical pixels), as 0xRRGGBB.
    [DllImport("user32.dll", EntryPoint = "SetWindowPos")] private static extern bool RaiseForSample(nint window, nint after, int x, int y, int width, int height, uint flags);
    private static int Sample(Window window)
    {
        var bounds = Visible(window);
        nint previous = SetThreadDpiAwarenessContext(-4);
        try {
            nint dc = GetDC(0);
            try { uint bgr = GetPixel(dc, bounds.Left + 60, bounds.Top + 10); return (int)((bgr & 0xFF) << 16 | (bgr & 0xFF00) | (bgr >> 16 & 0xFF)); }
            finally { ReleaseDC(0, dc); }
        } finally { SetThreadDpiAwarenessContext(previous); }
    }
    private static VisibleRect Visible(Window window)
    {
        nint handle = new WindowInteropHelper(window).Handle;
        nint previous = SetThreadDpiAwarenessContext(-4);
        try { DwmGetWindowAttribute(handle, 9, out VisibleRect rect, Marshal.SizeOf<VisibleRect>()); return rect; }
        finally { SetThreadDpiAwarenessContext(previous); }
    }
    [StructLayout(LayoutKind.Sequential)] private struct VisibleRect { public int Left, Top, Right, Bottom; }
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out VisibleRect value, int size);
    [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32.dll")] private static extern bool EnableWindow(nint window, bool enable);
    [DllImport("user32.dll")] private static extern nint GetDC(nint window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint window, nint dc);
    [DllImport("gdi32.dll")] private static extern uint GetPixel(nint dc, int x, int y);
}
