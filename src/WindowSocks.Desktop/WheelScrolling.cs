using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace WindowSocks.Desktop;

// WPF gives a wheel notch to the innermost list and stops there, even when that list has nothing (left) to scroll, so a
// page with a table in it does not move. A closed picker is worse: it takes the notch as "next item" and changes the
// node. Both now pass the notch on to whatever surrounds them. Applies to every window of the program.
internal static class WheelScrolling
{
    [ModuleInitializer]
    internal static void Register()
    {
        EventManager.RegisterClassHandler(typeof(ScrollViewer), UIElement.MouseWheelEvent, new MouseWheelEventHandler(OnScroller));
        // On the way down: the picker's own handler also runs for events that are already handled.
        EventManager.RegisterClassHandler(typeof(ComboBox), UIElement.PreviewMouseWheelEvent, new MouseWheelEventHandler(OnPicker));
    }
    private static void OnScroller(object sender, MouseWheelEventArgs e)
    {
        var scroller = (ScrollViewer)sender;
        if (e.Handled || scroller.TemplatedParent is TextBoxBase) return; // text boxes pass it on themselves at either end
        bool room = e.Delta > 0 ? scroller.VerticalOffset > 0.01 : scroller.VerticalOffset < scroller.ScrollableHeight - 0.01;
        if (!room) PassOn(scroller, e);
    }
    private static void OnPicker(object sender, MouseWheelEventArgs e)
    {
        if (!e.Handled && !((ComboBox)sender).IsDropDownOpen) PassOn((ComboBox)sender, e);
    }
    private static void PassOn(UIElement from, MouseWheelEventArgs e)
    {
        e.Handled = true;
        for (DependencyObject? parent = VisualTreeHelper.GetParent(from); parent is not null; parent = VisualTreeHelper.GetParent(parent))
            if (parent is UIElement outer) { outer.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = UIElement.MouseWheelEvent, Source = from }); return; }
    }
}
