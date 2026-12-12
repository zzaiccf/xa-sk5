using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using WindowSocks.Core;
using Forms = System.Windows.Forms;

namespace WindowSocks.Desktop;

// Thick identification frame around running instance windows: a click-through, never-activated overlay kept
// directly above each window in z-order. It sits outside the window where there is room (inside at screen edges
// and when maximised), follows moves/resizes through WinEvent hooks and hides with the window.
public static partial class InstanceWindows
{
    public const int FrameDip = 6;
    public static int FrameThickness(uint dpi) => Math.Max(3, (int)Math.Round(FrameDip * (dpi == 0 ? 96 : dpi) / 96.0));

    // A bare native window (no WinForms Form logic): popup, layered + transparent (click-through), tool window, never activated.
    private sealed class Frame : Forms.NativeWindow
    {
        private nint brush;
        public Frame(nint target, string color)
        {
            Target = target;
            CreateHandle(new Forms.CreateParams { Caption = "", Style = unchecked((int)WS_POPUP), ExStyle = WS_EX_LAYERED | WS_EX_TRANSPARENT | (int)WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, Width = 1, Height = 1 });
            Window = Handle; SetLayeredWindowAttributes(Window, 0, 255, LWA_ALPHA); SetColor(color);
        }
        public nint Target { get; }
        public nint Window { get; }
        public string Color { get; private set; } = "";
        public (int X, int Y, int W, int H, int L, int T, int R, int B) Shape;
        public void SetColor(string color)
        {
            Color = color; nint old = brush; brush = CreateSolidBrush(InstanceColors.ColorRef(color));
            if (old != 0) DeleteObject(old);
            InvalidateRect(Window, 0, true);
        }
        public void Destroy() { DestroyHandle(); if (brush != 0) DeleteObject(brush); brush = 0; }
        protected override void WndProc(ref Forms.Message m)
        {
            switch (m.Msg) {
                case WM_ERASEBKGND: GetClientRect(Window, out var client); FillRect(m.WParam, ref client, brush); m.Result = 1; return;
                case WM_DPICHANGED: m.Result = 0; return; // geometry is always set explicitly in physical pixels
                case WM_MOUSEACTIVATE: m.Result = MA_NOACTIVATE; return;
                case WM_NCHITTEST: m.Result = HTTRANSPARENT; return;
            }
            base.WndProc(ref m);
        }
    }

    private static readonly Dictionary<nint, Frame> Frames = [];
    private static readonly HashSet<nint> FrameHandles = [];
    private static readonly List<nint> Hooks = [];
    private static WinEventProc? hookProc;
    private static Dispatcher? frameDispatcher;
    private static bool repositionQueued, restackAll;
    private static readonly HashSet<nint> Dirty = [];

    // Creates, recolours and removes frames for the instance windows (UI thread). enabled=false removes every frame.
    public static void UpdateFrames(Group[] groups, bool enabled)
    {
        frameDispatcher ??= Dispatcher.CurrentDispatcher;
        var wanted = new Dictionary<nint, string>();
        if (enabled && groups.Length > 0) {
            var live = Live(groups);
            if (live.Count > 0) foreach (var (window, pid) in TopLevel(live.Keys.ToHashSet())) wanted[window] = groups[live[pid]].Color;
        }
        foreach (var target in Frames.Keys.Where(t => !wanted.ContainsKey(t)).ToArray()) RemoveFrame(target);
        WithPerMonitorDpi(() => {
            foreach (var (target, color) in wanted) {
                if (Frames.TryGetValue(target, out var frame)) {
                    if (frame.Color != color) frame.SetColor(color);
                } else {
                    frame = new Frame(target, color); // window created under the per-monitor DPI context
                    Frames[target] = frame; FrameHandles.Add(frame.Window);
                }
                PlaceFrame(frame, true);
            }
            return 0;
        });
        if (Frames.Count > 0) InstallHooks(); else RemoveHooks();
    }
    public static int FrameCount => Frames.Count;
    public static bool IsFrame(nint window) => FrameHandles.Contains(window);
    private static void RemoveFrame(nint target)
    {
        if (!Frames.Remove(target, out var frame)) return;
        FrameHandles.Remove(frame.Window); frame.Destroy();
    }

    private static void PlaceFrame(Frame frame, bool restack)
    {
        nint target = frame.Target, handle = frame.Window;
        if (!IsWindow(target) || !IsWindowVisible(target) || IsIconic(target) || DwmGetWindowAttribute(target, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) {
            if (IsWindowVisible(handle)) ShowWindow(handle, SW_HIDE);
            return;
        }
        if (DwmGetWindowAttribute(target, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT r, Marshal.SizeOf<RECT>()) != 0 && !GetWindowRect(target, out r)) return;
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(MonitorFromWindow(target, MONITOR_DEFAULTTONEAREST), ref info)) return;
        int t = FrameThickness(GetDpiForWindow(target));
        bool zoomed = IsZoomed(target); var w = info.rcWork;
        // Per side: outside the window when it fits on the monitor's work area, otherwise inside.
        int oL, iL, oT, iT, oR, iR, oB, iB;
        if (!zoomed && r.Left - t >= w.Left) { oL = r.Left - t; iL = r.Left; } else { oL = Math.Max(r.Left, w.Left); iL = oL + t; }
        if (!zoomed && r.Top - t >= w.Top) { oT = r.Top - t; iT = r.Top; } else { oT = Math.Max(r.Top, w.Top); iT = oT + t; }
        if (!zoomed && r.Right + t <= w.Right) { oR = r.Right + t; iR = r.Right; } else { oR = Math.Min(r.Right, w.Right); iR = oR - t; }
        if (!zoomed && r.Bottom + t <= w.Bottom) { oB = r.Bottom + t; iB = r.Bottom; } else { oB = Math.Min(r.Bottom, w.Bottom); iB = oB - t; }
        if (iR - iL < 1 || iB - iT < 1) { if (IsWindowVisible(handle)) ShowWindow(handle, SW_HIDE); return; }
        var shape = (oL, oT, oR - oL, oB - oT, iL - oL, iT - oT, iR - oL, iB - oT);
        if (shape != frame.Shape) {
            nint ring = CreateRectRgn(0, 0, shape.Item3, shape.Item4), hole = CreateRectRgn(shape.Item5, shape.Item6, shape.Item7, shape.Item8);
            CombineRgn(ring, ring, hole, RGN_DIFF); DeleteObject(hole);
            if (SetWindowRgn(handle, ring, false) == 0) DeleteObject(ring); // on success the system owns the region
        }
        // Directly above the target: below whatever is above it (top of the normal band when that is a topmost window).
        nint above = GetWindow(target, GW_HWNDPREV);
        uint flags = SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_SHOWWINDOW;
        nint after = above == handle || !restack ? 0 : above == 0 || ((long)GetWindowLongPtr(above, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0 ? HWND_TOP : above;
        if (above == handle || !restack) flags |= SWP_NOZORDER;
        if (shape == frame.Shape && (flags & SWP_NOZORDER) != 0 && IsWindowVisible(handle)) return;
        SetWindowPos(handle, after, shape.Item1, shape.Item2, shape.Item3, shape.Item4, flags | (shape == frame.Shape ? SWP_NOMOVE | SWP_NOSIZE : 0));
        frame.Shape = shape;
    }

    // ---- following the windows ----
    private static void InstallHooks()
    {
        if (Hooks.Count > 0) return;
        hookProc ??= OnWinEvent;
        foreach (var (min, max) in new[] { (EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND), (EVENT_SYSTEM_MOVESIZESTART, EVENT_SYSTEM_MINIMIZEEND), (EVENT_OBJECT_DESTROY, EVENT_OBJECT_REORDER), (EVENT_OBJECT_LOCATIONCHANGE, EVENT_OBJECT_LOCATIONCHANGE), (EVENT_OBJECT_CLOAKED, EVENT_OBJECT_UNCLOAKED) }) {
            nint hook = SetWinEventHook(min, max, 0, hookProc, 0, 0, WINEVENT_OUTOFCONTEXT);
            if (hook != 0) Hooks.Add(hook);
        }
    }
    private static void RemoveHooks()
    {
        foreach (var hook in Hooks) UnhookWinEvent(hook);
        Hooks.Clear();
    }
    private static void OnWinEvent(nint hook, uint ev, nint window, int idObject, int idChild, uint thread, uint time)
    {
        if (idObject != OBJID_WINDOW || idChild != 0) return;
        bool tracked = Frames.ContainsKey(window);
        if (ev is EVENT_SYSTEM_FOREGROUND or EVENT_OBJECT_REORDER or EVENT_OBJECT_SHOW or EVENT_SYSTEM_MINIMIZEEND) restackAll = true;
        else if (tracked) Dirty.Add(window);
        else return;
        if (ev == EVENT_OBJECT_DESTROY && tracked) { RemoveFrame(window); return; }
        if (repositionQueued || frameDispatcher is null) return;
        repositionQueued = true;
        frameDispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() => {
            repositionQueued = false; bool all = restackAll; restackAll = false;
            var targets = all ? Frames.Keys.ToArray() : Dirty.ToArray(); Dirty.Clear();
            WithPerMonitorDpi(() => { foreach (var target in targets) if (Frames.TryGetValue(target, out var frame)) PlaceFrame(frame, true); return 0; });
        }));
    }

    private const int WS_EX_LAYERED = 0x80000, WS_EX_TRANSPARENT = 0x20, WS_EX_NOACTIVATE = 0x8000000;
    private const uint WS_POPUP = 0x80000000;
    private const long WS_EX_TOPMOST = 0x8;
    private const int WM_ERASEBKGND = 0x0014, WM_NCHITTEST = 0x0084, HTTRANSPARENT = -1;
    private const int WM_DPICHANGED = 0x02E0, WM_MOUSEACTIVATE = 0x0021, MA_NOACTIVATE = 3, LWA_ALPHA = 2, RGN_DIFF = 4, SW_HIDE = 0, GW_HWNDPREV = 3, OBJID_WINDOW = 0;
    private const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_SHOWWINDOW = 0x40, MONITOR_DEFAULTTONEAREST = 2;
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003, EVENT_SYSTEM_MOVESIZESTART = 0x000A, EVENT_SYSTEM_MINIMIZEEND = 0x0017;
    private const uint EVENT_OBJECT_DESTROY = 0x8001, EVENT_OBJECT_SHOW = 0x8002, EVENT_OBJECT_REORDER = 0x8004, EVENT_OBJECT_LOCATIONCHANGE = 0x800B, EVENT_OBJECT_CLOAKED = 0x8017, EVENT_OBJECT_UNCLOAKED = 0x8018;
    private const uint WINEVENT_OUTOFCONTEXT = 0;
    private delegate void WinEventProc(nint hook, uint ev, nint window, int idObject, int idChild, uint thread, uint time);
    [DllImport("user32.dll")] private static extern nint SetWinEventHook(uint min, uint max, nint module, WinEventProc proc, uint pid, uint thread, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(nint window, uint key, byte alpha, uint flags);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(nint window, nint region, bool redraw);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("gdi32.dll")] private static extern nint CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern int CombineRgn(nint destination, nint a, nint b, int mode);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint handle);
    [DllImport("gdi32.dll")] private static extern nint CreateSolidBrush(uint color);
    [DllImport("user32.dll")] private static extern int FillRect(nint dc, ref RECT rect, nint brush);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint window, out RECT rect);
    [DllImport("user32.dll")] private static extern bool InvalidateRect(nint window, nint rect, bool erase);
}
