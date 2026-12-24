using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using WindowSocks.Core;
using WindowSocks.Desktop;

internal static partial class Program
{
    // The line works and the banner is green, but a program does not get through to its server.
    private static async Task RunUnreachable()
    {
        string output = Path.Combine(Root, "artifacts", "unreachable"); Directory.CreateDirectory(output);
        var node = new ProxyProfile { Name = "線路 1", Host = "192.0.2.1", Port = 21821, Username = "demo" }; var t = DateTimeOffset.UtcNow;
        var fixture = new Fixture(); fixture.Discovery.TrySetResult([]); fixture.Adapters.TrySetResult([]);
        fixture.State = fixture.State with { Proxies = [node], Targets = [], Bindings = [], Statuses = [], SupportsOutageLog = true,
            GlobalProxy = new() { Enabled = true, ProxyId = node.Id }, GlobalProxyRouting = true, GlobalProxyStatus = "全局：線路 1 · 代理執行中",
            Diagnostics = fixture.State.Diagnostics with { ServiceOnline = true, EngineRunning = true } };
        var backend = new FakeBackend(fixture); var alerts = new List<string>();
        var main = new MainWindow(backend, backgroundNotification: (title, message, _) => alerts.Add(title + "：" + message)) { ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -5000, Top = -5000 };
        ((System.Windows.Forms.NotifyIcon)typeof(MainWindow).GetField("tray", Private)!.GetValue(main)!).Visible = false;
        Task Refresh() => (Task)typeof(MainWindow).GetMethod("Refresh", Private)!.Invoke(main, [false, true])!;
        void ForgetNoticeTime() => typeof(MainWindow).GetField("lastProblemNotice", Private)!.SetValue(main, DateTimeOffset.MinValue);
        UnreachableDestination Miss(string program, string address, int port, int attempts) => new(node.Id, node.Name, program, address, port, attempts, t, t.AddSeconds(attempts));
        try {
            main.WindowState = WindowState.Minimized; main.Show(); await Until(() => ((TextBlock)main.FindName("GlobalHeading")).Text == "全局代理中");
            ((DispatcherTimer)typeof(MainWindow).GetField("timer", Private)!.GetValue(main)!).Stop();
            var banner = (Border)main.FindName("UnreachableBanner"); var text = (TextBlock)main.FindName("UnreachableText"); var hide = (Button)main.FindName("HideUnreachable");
            await Refresh(); Check(banner.Visibility == Visibility.Collapsed && alerts.Count == 0, "A warning without a cause: " + string.Join("|", alerts));

            var update = Miss("YongOrigin.EXE", "203.0.113.142", 80, 2);
            fixture.State = fixture.State with { Unreachable = [update] }; await Refresh(); await Refresh();
            Check(banner.Visibility == Visibility.Visible && text.Text.Contains("YongOrigin.EXE → 203.0.113.142:80 連不到"), "The banner does not name program and address: " + text.Text);
            Check(alerts.Count == 1 && alerts[0].StartsWith("代理正常，但連不到伺服器：YongOrigin.EXE → 203.0.113.142:80"), "Wrong notification: " + string.Join("|", alerts));
            Check(((TextBlock)main.FindName("GlobalHeading")).Text == "全局代理中", "The proxy itself still works.");

            // Rate-limited, not forgotten.
            var game = Miss("gameclient.exe", "203.0.113.21", 5001, 10); fixture.State = fixture.State with { Unreachable = [game, update with { Attempts = 3 }] };
            await Refresh(); Check(alerts.Count == 1, "Two notifications at once."); ForgetNoticeTime(); await Refresh(); await Refresh();
            Check(alerts.Count == 2 && alerts[1].Contains("gameclient.exe → 203.0.113.21:5001") && !alerts[1].Contains("YongOrigin"), "The second address was lost or the first repeated: " + string.Join("|", alerts));

            main.WindowState = WindowState.Normal; main.UpdateLayout(); await Dispatcher.Yield(DispatcherPriority.Background); SaveBulkImage(main, Path.Combine(output, "unreachable-normal.png"));
            Check(text.Text.Contains("YongOrigin.EXE → 203.0.113.142:80（節點「線路 1」，連續失敗 3 次") && text.Text.Contains("節點有回應，但連不到這個位址") && banner.ToolTip is null, "The full window does not explain the address: " + text.Text);
            fixture.State = fixture.State with { Unreachable = [game, update, Miss("a.exe", "203.0.113.30", 443, 2), Miss("b.exe", "203.0.113.31", 443, 2)] }; await Refresh();
            Check(text.Text.Contains("另有 1 個位址"), "More than three addresses fill the window: " + text.Text);
            main.Width = main.MinWidth; main.Height = main.MinHeight; main.UpdateLayout(); await Dispatcher.Yield(DispatcherPriority.Background); main.UpdateLayout();
            var grid = (DataGrid)main.FindName("TargetGrid"); Check(hide.ActualWidth > 30 && banner.ActualHeight < 60 && grid.ActualHeight >= 80 && text.Text.Contains("等 4 個位址") && banner.ToolTip is string rest && rest.Contains("a.exe"), $"The banner leaves no room in the smallest window: banner {banner.ActualHeight:0}, list {grid.ActualHeight:0}, {text.Text}");
            SaveBulkImage(main, Path.Combine(output, "unreachable-minimum.png")); Console.WriteLine($"Smallest window: banner {banner.ActualHeight:0}, list {grid.ActualHeight:0}");

            hide.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); Check(banner.Visibility == Visibility.Collapsed, "The banner cannot be hidden.");
            await Refresh(); Check(banner.Visibility == Visibility.Collapsed, "A hidden address came back at once.");
            fixture.State = fixture.State with { Unreachable = [Miss("c.exe", "203.0.113.40", 7000, 2), game] }; await Refresh();
            Check(banner.Visibility == Visibility.Visible && text.Text.Contains("c.exe") && !text.Text.Contains("gameclient.exe"), "A new address is not shown on its own: " + text.Text);
            fixture.State = fixture.State with { Unreachable = [] }; await Refresh(); Check(banner.Visibility == Visibility.Collapsed && text.Text == "", "The warning outlives its cause.");
            fixture.State = fixture.State with { Unreachable = [game] }; await Refresh(); Check(banner.Visibility == Visibility.Visible, "An address that fails again stays hidden.");
            Console.WriteLine("Unreachable address WPF verification passed: " + output);
        } finally { typeof(MainWindow).GetField("quitting", Private)!.SetValue(main, true); main.Close(); }
    }
}
