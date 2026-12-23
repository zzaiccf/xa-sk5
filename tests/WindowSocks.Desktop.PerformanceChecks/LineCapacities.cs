using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using WindowSocks.Core;
using WindowSocks.Desktop;

internal static partial class Program
{
    private static async Task RunLineCapacities()
    {
        var pool = Enumerable.Range(1, 3).Select(n => new ProxyProfile { Name = "測試線路 " + n, Host = "192.0.2." + n, Port = 1080 }).ToArray();
        var rule = new AutoProxyRule { Kind = "Process", Pattern = "Login.exe", IncludeChildren = true, Enabled = true, ConsolePath = @"C:\LegacyEmulator\ldconsole.exe" };
        var saved = ExerciseProgramEditor(rule, editor => {
            var grid = (DataGrid)editor.FindName("CapacityGrid"); var rows = grid.Items.Cast<AutoProxyWindow.CapacityRow>().ToArray();
            Check(rows.Length == 3 && rows.All(r => r.CountText == "1"), "New lines did not default to one automatic slot.");
            Check(((FrameworkElement)editor.FindName("FixedLimitPanel")).Visibility == Visibility.Collapsed, "Automatic allocation still requires a per-window setup.");
            var mode = (ComboBox)editor.FindName("Mode"); mode.SelectedIndex = 0;
            Check(((ComboBox)editor.FindName("AllocationMode")).SelectedIndex == 0 && ((FrameworkElement)editor.FindName("FixedMappingPanel")).Visibility == Visibility.Collapsed,
                "Emulator allocation did not default to automatic assignment.");
            mode.SelectedIndex = 1; editor.UpdateLayout(); grid.ScrollIntoView(rows[0]); grid.UpdateLayout();
            var input = CapacityVisuals<TextBox>(grid).Single(t => ReferenceEquals(t.DataContext, rows[0]));
            input.Text = "4"; input.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
            Check(rows[0].CountText == "4", "Editing a row did not update its line capacity.");
            rows[1].Selected = true; rows[2].Selected = true;
            ((TextBox)editor.FindName("BatchCapacity")).Text = "2";
            ((Button)editor.FindName("ApplyCapacityButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(rows[0].CountText == "4" && rows[1].CountText == "2" && rows[2].CountText == "2", "Batch update changed an unchecked line.");
            ((TextBox)editor.FindName("BatchCapacity")).Text = "11";
            ((Button)editor.FindName("ApplyCapacityButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(rows[1].CountText == "2" && ((TextBlock)editor.FindName("Error")).Text.Length > 0, "Invalid batch partially changed rows.");
            rows[2].CountText = "bad"; SaveProgramEditor(editor);
            Check(editor.IsVisible && editor.Rule is null, "An invalid row was saved.");
            rows[2].CountText = "0";
            ((TextBlock)editor.FindName("Error")).Text = "";
            ((TextBox)editor.FindName("BatchCapacity")).Text = "2";
            Check(grid.Columns[1].ActualWidth > 400, "Line label did not use the available table width.");
            SaveImage(editor, "line-capacities-normal.png");
            editor.Width = 760; editor.Height = 650; SaveImage(editor, "line-capacities-minimum.png");
            SaveProgramEditor(editor);
        }, pool);
        Check(saved.ProxyCapacities[pool[0].Id] == 4 && saved.ProxyCapacities[pool[1].Id] == 2 && saved.ProxyCapacities[pool[2].Id] == 0, "Saved capacities did not match the edited lines.");
        Check(saved.ConsolePath == rule.ConsolePath, "Changing capacities altered legacy rule scope metadata.");
        var roundtrip = ExerciseProgramEditor(saved, editor => {
            var rows = ((DataGrid)editor.FindName("CapacityGrid")).Items.Cast<AutoProxyWindow.CapacityRow>().ToArray();
            Check(rows.Select(r => r.CountText).SequenceEqual(new[] { "4", "2", "0" }), "Reopening lost per-line quantities.");
            SaveProgramEditor(editor);
        }, pool);
        Check(roundtrip.ProxyCapacities.Count == 3, "Round trip changed custom line counts.");
        var fixture = new Fixture(); fixture.State = fixture.State with { Proxies = pool };
        var backend = new FakeBackend(fixture); await backend.Snapshot([]);
        bool rejected = false;
        try { await backend.ConfigureAutomatic(saved); } catch (InvalidOperationException ex) { rejected = ex.Message.Contains("0.1.26"); }
        Check(rejected && fixture.Saves == 0, "An older service silently accepted unsupported line capacities.");
        fixture.State = fixture.State with { SupportsProxyCapacities = true };
        Check(await backend.ConfigureAutomatic(saved) && fixture.Saves == 1 && fixture.State.AutoProxy.ProxyCapacities[pool[2].Id] == 0, "Supported service did not receive custom capacities.");
        await CheckNodeAllocation();
        await CheckGamesWithoutPlace();
        File.WriteAllText(Path.Combine(Output, "line-capacities.json"), System.Text.Json.JsonSerializer.Serialize(new {
            version = AppReleasePackage.CurrentVersion, passed = true,
            checks = new[] { "default automatic assignment", "single row edit through WPF binding", "selected-only batch edit", "invalid batch and row validation", "zero stops additions", "remaining places per node", "reopen preserves counts", "legacy capability rejection", "supported backend receives capacities" },
            scope = "Synthetic modal editors and transport; no live service changes."
        }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine("Line capacity UI/backend checks passed: " + Output);
    }
    // One running game, one waiting for a place, one launcher whose game was closed.
    private static async Task CheckGamesWithoutPlace()
    {
        var self = LdPlayer.Identity(Environment.ProcessId)!.Value; var node = new ProxyProfile { Name = "線路 1", Host = "192.0.2.1", Port = 1080 };
        InstanceBinding Group(string key, bool idle) => new() { TargetKey = key, Kind = "Process", Name = "Login", Path = @"C:\Game\Login.exe", ProxyId = node.Id, SharedProxy = true, AutoManaged = true, IncludeChildren = true, Enabled = true, Processes = [self], Idle = idle };
        TargetInstance Target(string key) => new(key, "Login", "Process", @"C:\Game\Login.exe", -1, true, [self]);
        var fixture = new Fixture();
        fixture.State = fixture.State with { Proxies = [node], Bindings = [Group("pid:1", false), Group("pid:2", true)], Targets = [Target("pid:1"), Target("pid:2"), Target("pid:3")],
            Statuses = [new("pid:1", "代理執行中", "", 2048, 4096), new("pid:2", "代理執行中", "", 0, 0), new("pid:3", "名額已滿 · 已封鎖", "名額已滿，為避免用真實 IP 連線，這個遊戲暫停連網。", 0, 0)],
            AutoProxy = new() { Enabled = true, Configured = true, Kind = "Process", Pattern = @"C:\Game\Login.exe", PerProxy = 1 } };
        var backend = new FakeBackend(fixture); var alerts = new List<string>();
        var main = new MainWindow(backend, backgroundNotification: (title, message, _) => alerts.Add(title + "：" + message)) { ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -5000, Top = -5000 };
        try {
            // Notifications are for a player looking at the game, not at this window.
            main.WindowState = WindowState.Minimized; main.Show(); var grid = (DataGrid)main.FindName("TargetGrid"); await Until(() => grid.Items.Count > 0 && alerts.Count > 0);
            main.WindowState = WindowState.Normal; main.UpdateLayout();
            var rows = grid.Items.Cast<MainWindow.TargetRow>().ToArray();
            Check(rows.Select(r => r.Target.Key).Order().SequenceEqual(new[] { "pid:1", "pid:3" }), "A launcher without a game is still listed as a running window.");
            var waiting = rows.Single(r => r.Target.Key == "pid:3");
            Check(waiting.StateLabel == "名額已滿" && waiting.Tone == "danger", "A game without a place does not stand out: " + waiting.StateLabel + "/" + waiting.Tone);
            Check((waiting with { State = "接續遊戲中 · 保留 IP" }).StateLabel == "接續中", "A game that is just restarting looks as if it were not proxied.");
            Check(((TextBlock)main.FindName("AutoStatus")).Text.Contains("另有 1 個"), "The hidden launcher is not mentioned.");
            Check(((TextBlock)main.FindName("TargetCount")).Text == "2", "The hidden launcher is counted as a window.");
            Check(alerts.Any(a => a.StartsWith("節點名額已滿")), "No notification for a game that lost its network: " + string.Join("|", alerts));
            SaveBulkImage(main, Path.Combine(Output, "game-without-place.png"));
            ((ComboBox)main.FindName("WindowFilter")).SelectedIndex = 1; main.UpdateLayout();
            Check(grid.Items.Cast<MainWindow.TargetRow>().Single(r => r.Target.Key == "pid:2").StateLabel == "待命", "All windows does not show the waiting launcher.");
        } finally { typeof(MainWindow).GetField("quitting", Private)!.SetValue(main, true); main.Close(); }
        var rule = fixture.State.AutoProxy;
        Check(!ExerciseProgramEditor(rule, editor => {
            var own = (CheckBox)editor.FindName("OverflowToLocal"); Check(own.IsVisible && own.IsChecked == false, "Using the real address without a place is not an explicit choice.");
            SaveProgramEditor(editor);
        }, [node]).OverflowToLocal, "Saving silently allowed the real address.");
        var chosen = ExerciseProgramEditor(rule, editor => { ((CheckBox)editor.FindName("OverflowToLocal")).IsChecked = true; SaveImage(editor, "overflow-choice.png"); SaveProgramEditor(editor); }, [node]);
        Check(chosen.OverflowToLocal, "The chosen own-network option was not saved.");
        ExerciseProgramEditor(chosen, editor => {
            Check(((CheckBox)editor.FindName("OverflowToLocal")).IsChecked == true, "Reopening lost the own-network option.");
            ((ComboBox)editor.FindName("Mode")).SelectedIndex = 0; Check(((CheckBox)editor.FindName("OverflowToLocal")).Visibility == Visibility.Collapsed, "Emulators offer an option they ignore.");
            ((ComboBox)editor.FindName("Mode")).SelectedIndex = 1; SaveProgramEditor(editor);
        }, [node]);
    }
    private static async Task CheckNodeAllocation()
    {
        ProxyProfile[] nodes = Enumerable.Range(1, 5).Select(n => new ProxyProfile { Name = "線路 " + n, Host = "192.0.2." + n, Port = 1080, Username = "user" + n, ExpiresOn = DateOnly.FromDateTime(DateTime.Today.AddDays(2)) }).ToArray();
        InstanceBinding Window(int n, int node) => new() { TargetKey = "pid:" + n, Kind = "Process", Name = "遊戲 " + n, ProxyId = nodes[node].Id, SharedProxy = true, AutoManaged = true };
        var fixture = new Fixture();
        fixture.State = fixture.State with { Proxies = nodes, Bindings = [Window(1, 0), Window(2, 0), Window(3, 1), Window(4, 1)], SandboxInstances = [new() { Name = "沙盒甲", ProxyId = nodes[2].Id }],
            Probes = nodes.Select((p, i) => new ProbeResult(p.Id, true, true, true, true, "203.0.113." + i, "203.0.113." + i, 5, "synthetic", DateTimeOffset.UtcNow) { ConnectLatencyMs = 12 }).ToArray(),
            AutoProxy = new() { Enabled = true, Configured = true, Kind = "Process", Pattern = "Login.exe", PerProxy = 5, ProxyCapacities = new() { [nodes[1].Id] = 2, [nodes[3].Id] = 0, [nodes[4].Id] = 10 } } };
        var backend = new FakeBackend(fixture);
        var main = new MainWindow(backend) { ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -5000, Top = -5000 };
        try {
            main.Show(); await Until(() => backend.Snapshots > 0 && ((DataGrid)main.FindName("ProxyGrid")).Items.Count == 5);
            ((TabControl)main.FindName("Pages")).SelectedIndex = 2; main.UpdateLayout();
            var grid = (DataGrid)main.FindName("ProxyGrid"); var rows = grid.Items.Cast<MainWindow.ProxyRow>().ToArray();
            Check(rows.Select(r => r.Allocation.Label).SequenceEqual(new[] { "剩 3 / 5", "已滿 2/2", "專用", "不分配", "剩 10 / 10" }), "Remaining allocations per node are wrong: " + string.Join("、", rows.Select(r => r.Allocation.Label)));
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle); grid.UpdateLayout();
            Border[] Places(int row) => CapacityVisuals<Border>((DataGridRow)grid.ItemContainerGenerator.ContainerFromIndex(row)).Where(b => b.Name == "Place").ToArray();
            Check(Places(0).Length == 5 && Places(0).Select(b => ((SolidColorBrush)b.Background).Color).Distinct().Count() == 2, "Used and free places are not drawn differently.");
            Check(Places(1).Length == 2 && Places(2).Length == 0 && Places(3).Length == 0 && Places(4).Length == 10, "The number of drawn places does not match the limit.");
            Check(((TextBlock)main.FindName("ProxyListSummary")).Text.Contains("還可分配 6 個窗口"), "The overall limit of ten windows is not reflected in the summary.");
            SaveBulkImage(main, Path.Combine(Output, "node-allocation-normal.png"));
            main.Width = main.MinWidth; main.UpdateLayout(); SaveBulkImage(main, Path.Combine(Output, "node-allocation-minimum.png"));
            var last = Places(4)[^1]; var cell = CapacityVisuals<DataGridCell>((DataGridRow)grid.ItemContainerGenerator.ContainerFromIndex(4)).ElementAt(1);
            Check(last.TransformToAncestor(grid).Transform(new Point(last.ActualWidth, 0)).X <= grid.ActualWidth, "Remaining places need scrolling at the minimum window size.");
            Check(last.TransformToAncestor(cell).Transform(new Point(last.ActualWidth, 0)).X <= cell.ActualWidth, "Ten places do not fit in the column.");
            grid.RowHeight = 44; main.Width = 1280; main.UpdateLayout(); SaveBulkImage(main, Path.Combine(Output, "node-allocation-compact.png"));
            var compact = CapacityVisuals<DataGridCell>((DataGridRow)grid.ItemContainerGenerator.ContainerFromIndex(0)).ElementAt(1); last = Places(0)[^1];
            Check(last.TransformToAncestor(compact).Transform(new Point(0, last.ActualHeight)).Y <= compact.ActualHeight, "Places are cut off in compact rows.");
        } finally { typeof(MainWindow).GetField("quitting", Private)!.SetValue(main, true); main.Close(); }
    }
    private static IEnumerable<T> CapacityVisuals<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++) {
            var child = VisualTreeHelper.GetChild(parent, i); if (child is T match) yield return match;
            foreach (var nested in CapacityVisuals<T>(child)) yield return nested;
        }
    }
}
