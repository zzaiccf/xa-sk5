using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using WindowSocks.Core;
using WindowSocks.Desktop;

internal static partial class Program
{
    // What the player sees when a line, or the whole computer, loses its network: the state, one notification and the log.
    private static async Task RunOutageLog()
    {
        string output = Path.Combine(Root, "artifacts", "outage-log"); Directory.CreateDirectory(output);
        var self = LdPlayer.Identity(Environment.ProcessId)!.Value; var node = new ProxyProfile { Name = "線路 1", Host = "192.0.2.1", Port = 1080 };
        const string game = @"C:\Game\Game.exe"; var t = DateTimeOffset.UtcNow.AddMinutes(-9);
        RuntimeStatus Status(string state) => new("pid:1", state, "", 2048, 4096);
        var fixture = new Fixture(); fixture.Discovery.TrySetResult([]); fixture.Adapters.TrySetResult([]);
        fixture.State = fixture.State with { Proxies = [node], Targets = [new("pid:1", "遊戲一", "Process", game, -1, true, [self])],
            Bindings = [new() { TargetKey = "pid:1", Name = "遊戲一", Kind = "Process", Path = game, ProxyId = node.Id, Enabled = true, Processes = [self] }], Statuses = [Status("代理執行中")] };
        var backend = new FakeBackend(fixture); var alerts = new List<string>();
        var main = new MainWindow(backend, backgroundNotification: (title, message, _) => alerts.Add(title + "：" + message)) { ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -5000, Top = -5000 };
        ((System.Windows.Forms.NotifyIcon)typeof(MainWindow).GetField("tray", Private)!.GetValue(main)!).Visible = false;
        Task Refresh() => (Task)typeof(MainWindow).GetMethod("Refresh", Private)!.Invoke(main, [false, true])!;
        MainWindow.TargetRow Row() => ((DataGrid)main.FindName("TargetGrid")).Items.Cast<MainWindow.TargetRow>().Single();
        void ForgetNoticeTime() => typeof(MainWindow).GetField("lastProblemNotice", Private)!.SetValue(main, DateTimeOffset.MinValue);
        try {
            main.WindowState = WindowState.Minimized; main.Show(); await Until(() => ((DataGrid)main.FindName("TargetGrid")).Items.Count > 0);
            ((DispatcherTimer)typeof(MainWindow).GetField("timer", Private)!.GetValue(main)!).Stop();
            var log = (TextBox)main.FindName("OutageLog"); var panel = (Expander)main.FindName("OutagePanel");
            await Refresh(); Check(log.Text.Contains("請更新背景服務"), "An older service looks as if nothing had ever happened.");
            fixture.State = fixture.State with { SupportsOutageLog = true }; await Refresh();
            Check(log.Text.StartsWith("尚無斷線紀錄") && (string)panel.Header == "斷線紀錄" && alerts.Count == 0, "The empty log is wrong: " + log.Text);

            var line = new OutageRecord(Guid.NewGuid(), OutageKind.Line, node.Name, t, null, "線路 4 秒內沒有回應", ["遊戲一"]);
            fixture.State = fixture.State with { Statuses = [Status("代理執行中 · 線路中斷，自動重試中")], Outages = [line] }; await Refresh(); await Refresh();
            Check(Row().StateLabel == "線路中斷" && Row().Tone == "danger", "A line that is away does not stand out: " + Row().StateLabel);
            Check(alerts.Count == 1 && alerts[0].StartsWith("線路中斷：線路 1") && alerts[0].Contains("遊戲一") && alerts[0].Contains("不會改走直連"), "Wrong notification: " + string.Join("|", alerts));
            Check(log.Text.Contains("線路中斷 · 線路 1 · 尚未恢復") && log.Text.Contains("影響：遊戲一"), "The open outage is not listed: " + log.Text);

            line = line with { End = t.AddSeconds(95) }; ForgetNoticeTime();
            fixture.State = fixture.State with { Statuses = [Status("代理執行中")], Outages = [line] }; await Refresh();
            Check(Row().StateLabel == "代理中" && alerts.Count == 1 && log.Text.Contains("1 分 35 秒"), "The line is back, but the window does not show it.");
            fixture.State = fixture.State with { ComputerOffline = true, Statuses = [Status("代理執行中 · 電腦網路中斷，自動重試中")],
                Outages = [line, new(Guid.NewGuid(), OutageKind.Computer, "這台電腦", t.AddMinutes(5), null, "電腦無法連上網路，不是單一線路的問題", ["遊戲一"])] }; await Refresh();
            Check(Row().StateLabel == "電腦斷網" && alerts.Count == 2 && alerts[1].StartsWith("電腦網路中斷："), "A computer without network is reported as a line: " + string.Join("|", alerts));

            fixture.State = fixture.State with { ComputerOffline = false, Statuses = [Status("代理執行中")], Outages = [line,
                new(Guid.NewGuid(), OutageKind.Computer, "這台電腦", t.AddMinutes(5), t.AddMinutes(5.7), "電腦無法連上網路，不是單一線路的問題", ["遊戲一"]),
                new(Guid.NewGuid(), OutageKind.Game, "遊戲一", t.AddMinutes(8), t.AddMinutes(8), "遊戲伺服器或線路主動結束連線；1 條連線，最長已維持 41 分 3 秒（203.0.113.5:7000）", ["遊戲一"])] };
            main.WindowState = WindowState.Normal; ((TabControl)main.FindName("Pages")).SelectedIndex = 3; panel.IsExpanded = true; await Refresh(); main.UpdateLayout();
            Check((string)panel.Header == "斷線紀錄（24 小時內 3 次）" && log.LineCount >= 3, "The settings page does not count the outages: " + panel.Header);
            panel.BringIntoView(); await Dispatcher.Yield(DispatcherPriority.Background); main.UpdateLayout();
            SaveBulkImage(main, Path.Combine(output, "outage-log-normal.png"));
            main.Width = main.MinWidth; main.Height = main.MinHeight; main.UpdateLayout(); panel.BringIntoView(); await Dispatcher.Yield(DispatcherPriority.Background); main.UpdateLayout();
            SaveBulkImage(main, Path.Combine(output, "outage-log-minimum.png"));
            Console.WriteLine("Outage log WPF verification passed: " + output);
        } finally { typeof(MainWindow).GetField("quitting", Private)!.SetValue(main, true); main.Close(); }
    }
}
