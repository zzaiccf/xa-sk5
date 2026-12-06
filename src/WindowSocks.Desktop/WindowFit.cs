using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace WindowSocks.Desktop;

// Keeps windows inside the usable screen area at any DPI. 1366×768 at 125 % leaves only
// about 614 DIP of height, so a fixed 760–820 DIP window would hide its footer buttons.
public static class WindowFit
{
    // Fits once when the window handle exists (before it is shown) and re-checks the
    // position after layout, when WPF has applied CenterOwner/CenterScreen.
    public static void Attach(Window window)
    {
        window.SourceInitialized += (_, _) => ClampToWorkArea(window);
        RoutedEventHandler? loaded = null;
        loaded = (_, _) => { window.Loaded -= loaded; ClampToWorkArea(window); };
        window.Loaded += loaded;
    }

    // Shrinks Width/Height (and MinWidth/MinHeight) to the work area of the monitor showing
    // the owner (or the window), then recenters a resized window. Windows placed manually
    // keep their position; only centred windows are pulled back inside the work area.
    public static void ClampToWorkArea(Window window)
    {
        if (window.WindowState != WindowState.Normal) return;
        Rect area = WorkAreaFor(window);
        if (area.Width < 1 || area.Height < 1) return;
        if (window.MinWidth > area.Width) window.MinWidth = Math.Floor(area.Width);
        if (window.MinHeight > area.Height) window.MinHeight = Math.Floor(area.Height);
        double width = Extent(window.Width, window.ActualWidth), height = Extent(window.Height, window.ActualHeight);
        bool resized = false;
        if (width > area.Width) { window.Width = width = Math.Floor(area.Width); resized = true; }
        if (height > area.Height) { window.Height = height = Math.Floor(area.Height); resized = true; }
        if (width <= 0 || height <= 0 || window.WindowStartupLocation == WindowStartupLocation.Manual) return;
        double left = window.Left, top = window.Top;
        if (resized || double.IsNaN(left) || double.IsNaN(top)) {
            Rect anchor = area;
            if (window.WindowStartupLocation == WindowStartupLocation.CenterOwner && window.Owner is { WindowState: WindowState.Normal } owner
                && !double.IsNaN(owner.Left) && !double.IsNaN(owner.Top) && owner.ActualWidth > 0)
                anchor = new Rect(owner.Left, owner.Top, owner.ActualWidth, owner.ActualHeight);
            left = anchor.Left + (anchor.Width - width) / 2; top = anchor.Top + (anchor.Height - height) / 2;
        }
        left = Math.Max(area.Left, Math.Min(left, area.Right - width));
        top = Math.Max(area.Top, Math.Min(top, area.Bottom - height));
        if (double.IsNaN(window.Left) || Math.Abs(window.Left - left) > 0.5) window.Left = left;
        if (double.IsNaN(window.Top) || Math.Abs(window.Top - top) > 0.5) window.Top = top;
    }

    // Work area in device-independent units of the monitor that shows the owner or window;
    // falls back to the primary monitor before a window handle exists.
    public static Rect WorkAreaFor(Window window)
    {
        try {
            Window reference = window.Owner is { } owner && new WindowInteropHelper(owner).Handle != IntPtr.Zero ? owner : window;
            IntPtr handle = new WindowInteropHelper(reference).Handle;
            if (handle != IntPtr.Zero && PresentationSource.FromVisual(reference)?.CompositionTarget is { } target) {
                var pixels = System.Windows.Forms.Screen.FromHandle(handle).WorkingArea;
                var transform = target.TransformFromDevice;
                return new Rect(transform.Transform(new Point(pixels.Left, pixels.Top)), transform.Transform(new Point(pixels.Right, pixels.Bottom)));
            }
        } catch (InvalidOperationException) { }
        return SystemParameters.WorkArea;
    }

    private static double Extent(double requested, double actual) => double.IsNaN(requested) || requested <= 0 ? actual : requested;
}

// Hard-coded tints (note backgrounds, warning amber, error red) become unreadable or invisible
// under Windows High Contrast. Swap them for system colours there; the normal look is unchanged.
public static class HighContrastFallback
{
    public static bool Active => SystemParameters.HighContrast;

    public static void Note(Border border, params TextBlock[] texts)
    {
        if (!Active) return;
        border.SetResourceReference(Border.BackgroundProperty, SystemColors.WindowBrushKey);
        border.SetResourceReference(Border.BorderBrushProperty, SystemColors.WindowTextBrushKey);
        border.BorderThickness = new Thickness(1);
        Text(texts);
    }

    public static void Text(params TextBlock[] texts)
    {
        if (!Active) return;
        foreach (var text in texts) text.SetResourceReference(TextBlock.ForegroundProperty, SystemColors.WindowTextBrushKey);
    }

    public static void Surface(Border border)
    {
        if (!Active) return;
        border.SetResourceReference(Border.BackgroundProperty, SystemColors.WindowBrushKey);
        border.SetResourceReference(Border.BorderBrushProperty, SystemColors.WindowTextBrushKey);
    }

    public static void Surface(Control control)
    {
        if (!Active) return;
        control.SetResourceReference(Control.BackgroundProperty, SystemColors.WindowBrushKey);
        control.SetResourceReference(Control.ForegroundProperty, SystemColors.WindowTextBrushKey);
    }
}
