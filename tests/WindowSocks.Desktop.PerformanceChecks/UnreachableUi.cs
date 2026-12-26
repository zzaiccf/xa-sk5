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

            // Comparing: every line is asked once, the difference is named, and nothing changes without the user's yes.
            var other = new ProxyProfile { Name = "線路 2", Host = "192.0.2.2", Port = 21822, Username = "demo" }; var old = new ProxyProfile { Name = "過期", Host = "192.0.2.3", Port = 1, ExpiresOn = DateOnly.FromDateTime(DateTime.Now) };
            main.Width = 1180; main.Height = 820; fixture.State = fixture.State with { Proxies = [node, other, old], Unreachable = [game, update], SupportsRemoteControlBypass = true, SupportsGlobalExpiryFallback = true }; await Refresh(); main.UpdateLayout();
            var compare = (Button)main.FindName("CompareLines"); Check(compare.IsVisible && compare.ActualWidth > 50, "The banner offers no comparison.");
            string question = ""; bool agree = false; var confirm = typeof(MainWindow).GetField("confirmBulkAction", Private)!; confirm.SetValue(main, new Func<string, string, bool>((message, _) => { question = message; return agree; }));
            bool otherWorks = true; backend.TargetAnswer = request => new("", request.Address + ":" + request.Port, request.ProxyId == other.Id && otherWorks, 21, false, 0, 1021, "", t) { Reason = request.ProxyId == other.Id && otherWorks ? "" : "對方拒絕連線（線路回覆碼 05）" };
            LineComparisonWindow? shown = null; bool takeSwitch = false;
            typeof(MainWindow).GetField("showComparison", Private)!.SetValue(main, new Func<LineComparisonWindow, bool?>(window => {
                shown = window; window.ShowInTaskbar = false; window.WindowStartupLocation = WindowStartupLocation.Manual; window.Left = window.Top = -5000;
                window.Loaded += async (_, _) => {
                    await Dispatcher.Yield(DispatcherPriority.Background); await window.Finished; window.UpdateLayout(); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    SaveBulkImage(window, Path.Combine(output, otherWorks ? "compare-other-line.png" : "compare-no-line.png"));
                    if (takeSwitch) ((Button)window.FindName("SwitchLine")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); else window.Close();
                };
                return window.ShowDialog();
            }));
            async Task Compare() { typeof(MainWindow).GetField("comparedAt", Private)!.SetValue(main, DateTimeOffset.MinValue); compare.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); await Task.Delay(200); }
            string Verdict() => ((TextBlock)shown!.FindName("Verdict")).Text;
            await Compare(); var asked = backend.TargetProbes.ToArray();
            Check(asked.Length == 4 && asked.All(r => r.ProxyId != old.Id && r.ObserveSeconds == 1 && r.LimitSeconds == LineComparison.LimitSeconds) && asked.Select(r => (r.ProxyId, r.Port)).Distinct().Count() == 4, "Not every usable line was asked exactly once: " + asked.Length);
            Check(Verdict().Contains("換成「線路 2」就連得到") && ((Button)shown!.FindName("SwitchLine")).Visibility == Visibility.Visible, "The line that works is not offered: " + Verdict());
            var results = ((DataGrid)shown!.FindName("Results")).Items.Cast<LineComparisonWindow.Row>().ToArray();
            Check(results[0].Line.Contains("目前使用") && results[0].Result.Contains("對方拒絕連線") && results[1].Result.Contains("線路回報已連上") && results[1].Milliseconds == "21", "Wrong rows: " + string.Join("|", results.Select(r => r.ToString())));
            Check(fixture.GlobalWrites == 0 && question == "", "Looking at the comparison changed the proxy.");
            compare.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); Check(backend.TargetProbes.Count == 4 && ((TextBlock)main.FindName("StatusText")).Text.Contains("剛比對過"), "The addresses can be asked again and again without a pause.");
            takeSwitch = true; await Compare(); Check(question.Contains("線路 2") && question.Contains("重新登入") && fixture.GlobalWrites == 0, "The line was changed without the user's consent: " + question);
            agree = true; await Compare(); await Until(() => fixture.GlobalWrites == 1); Check(fixture.LastGlobal is { Enabled: true } applied && applied.ProxyId == other.Id, "The wrong line was applied.");
            otherWorks = takeSwitch = false; await Compare(); Check(Verdict().Contains("2 條線路都連不上") && Verdict().Contains("分不出是哪一種") && ((Button)shown!.FindName("SwitchLine")).Visibility == Visibility.Collapsed, "A cause is claimed that cannot be known: " + Verdict());
            // Many lines: a few at a time, and it says what was left out.
            var many = Enumerable.Range(1, 12).Select(i => new ProxyProfile { Name = "線路 " + i, Host = "192.0.2." + i, Port = 21000 + i }).ToArray(); fixture.State = fixture.State with { Proxies = [node, .. many] }; await Refresh();
            backend.MostProbes = 0; backend.TargetProbes.Clear(); await Compare(); Check(backend.TargetProbes.Count == 16 && backend.MostProbes <= LineComparison.AtOnce && ((TextBlock)shown!.FindName("Intro")).Text.Contains("另有 5 條沒有測"), $"Too many connections at once: {backend.TargetProbes.Count}, {backend.MostProbes}");
            // One line that cannot be asked does not hide the others; closing the window ends the rest.
            backend.TargetAnswer = request => request.ProxyId == node.Id ? throw new InvalidOperationException("合成：服務忙碌") : new("", "", true, 5, false, 0, 5, "", t); await Compare();
            Check(((DataGrid)shown!.FindName("Results")).Items.Cast<LineComparisonWindow.Row>().First().Result.Contains("合成：服務忙碌") && Verdict().Contains("就連得到"), "One failed question ended the comparison: " + Verdict());
            backend.Disconnect(); backend.TargetProbes.Clear(); await Compare(); Check(backend.TargetProbes.IsEmpty, "The comparison ran without the service.");
            Console.WriteLine("Unreachable address WPF verification passed: " + output);
        } finally { typeof(MainWindow).GetField("quitting", Private)!.SetValue(main, true); main.Close(); }
    }
}
