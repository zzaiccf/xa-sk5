using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using WindowSocks.Core;
using WindowSocks.Desktop;

internal static partial class Program
{
    // Every window, at its normal and its smallest size, against the same rules: the wheel scrolls the page wherever the
    // pointer is, a closed picker keeps its choice, no text or button is cut off, lists keep room for rows, and every
    // input has a name. All problems are collected, so one run shows the whole picture.
    private static async Task RunUiAudit()
    {
        string output = Path.Combine(Root, "artifacts", "ui-audit"); Directory.CreateDirectory(output);
        var issues = new List<string>(); int inspected = 0, wheeled = 0;
        var now = DateTimeOffset.UtcNow;
        var nodes = Enumerable.Range(1, 14).Select(i => new ProxyProfile { Name = $"台灣高速專線 {i:00}", Host = $"203.0.113.{i}", Port = 21800 + i, Username = "account" + i, ExpiresOn = new(2027, 1, 31) }).ToArray();
        var probes = nodes.Select(n => new ProbeResult(n.Id, true, true, true, true, "198.51.100." + n.Port % 100, "198.51.100." + n.Port % 100, 38, "ok", now)).ToArray();
        var games = Enumerable.Range(0, 4).Select(i => SandboxInstances.Create("範例遊戲 " + (char)('A' + i), @"C:\SyntheticGame\Launcher.exe", nodes[i].Id) with { ColorIndex = i }).ToArray();
        var browsers = Enumerable.Range(0, 7).Select(i => new BrowserInstanceProfile { Name = "Chrome " + (char)('A' + i), ProxyId = nodes[i].Id, ColorIndex = i, MirrorDirectory = @"C:\x\" + i + @"\Application" }).ToArray();
        var process = new TargetInstance("pid:1", "範例遊戲視窗標題", "Process", @"C:\SyntheticGame\Client\gameclient.exe", -1, true, [new(4242, 1)]);
        var fixture = new Fixture(); fixture.Discovery.TrySetResult([]); fixture.Adapters.TrySetResult([]);
        var machines = Enumerable.Range(1, 6).Select(i => new VmwareMapping($@"C:\SyntheticVM\windows{i}.vmx", "", nodes[i].Id) { Name = "虛擬機 " + i }).ToArray();
        fixture.State = fixture.State with {
            SupportsSandboxInstances = true, SupportsSandboxExperience = true, SupportsSandboxSafety = true, SupportsSandboxLocalNetwork = true, SupportsBrowserInstances = true, SupportsBulkActions = true, SupportsProxyCapacities = true, SupportsFixedEmulators = true, SupportsSequentialEmulators = true,
            Proxies = nodes, Probes = probes, SandboxInstances = games, SandboxStatuses = games.Select(g => new SandboxInstanceStatus(g.Id, "未啟動", "", [])).ToArray(),
            BrowserInstances = browsers, BrowserStatuses = browsers.Select(b => new BrowserInstanceStatus(b.Id, false, false, true, "120", "未啟動", "")).ToArray(), Targets = [process],
            Bindings = [new() { TargetKey = "pid:1", Name = process.Name, Kind = "Process", ProxyId = nodes[10].Id, Processes = process.Processes, Enabled = true }],
            Vmware = new(new() { Machines = machines }, [], false, false, "合成狀態")
        };
        await VerifyCrashIsNotShownAsRunning(fixture.State);
        var backend = new FakeBackend(fixture); await backend.Snapshot([]);
        backend.StorageEntries = games.Select(g => new SandboxStorageEntry(g, Path.GetDirectoryName(g.WorkingDirectory)!, 8L << 30, true, "")).ToArray();
        T Place<T>(T window) where T : Window { window.ShowInTaskbar = false; window.WindowStartupLocation = WindowStartupLocation.Manual; window.Left = -5000; window.Top = -5000; return window; }

        async Task Inspect(Window window, string name, bool minimum = true)
        {
            double width = window.Width, height = window.Height;
            foreach (bool small in minimum ? new[] { false, true } : [false]) {
                if (small) { window.Width = Math.Max(window.MinWidth, 300); window.Height = Math.Max(window.MinHeight, 200); }
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); window.UpdateLayout(); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                string at = name + (small ? "（最小）" : ""); inspected++;
                SaveBulkImage(window, Path.Combine(output, name.Replace('/', '-') + (small ? "-min" : "") + ".png"));
                wheeled += Wheel(window, at, issues); Cut(window, at, issues); Lists(window, at, small, issues); Names(window, at, issues);
            }
            window.Width = width; window.Height = height;
        }
        async Task Open(Window window, string name, Func<Task>? prepare = null)
        {
            Place(window).Show(); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            try { if (prepare is not null) await prepare(); await Inspect(window, name); }
            finally { window.Close(); }
        }

        var browser = new BrowserWindow(backend, fixture.State);
        await Open(browser, "瀏覽器多開", async () => await Until(() => ((ComboBox)browser.FindName("BrowserChoice")).IsEnabled));
        var filled = fixture.State; fixture.State = filled with { BrowserInstances = [], BrowserStatuses = [] };
        var none = new BrowserWindow(backend, fixture.State);
        await Open(none, "瀏覽器多開-空", () => { Check(((UIElement)none.FindName("EmptyInstances")).IsVisible && !((UIElement)none.FindName("InstancePanel")).IsVisible, "An empty browser list gives no hint what to do."); return Task.CompletedTask; });
        fixture.State = filled;
        await Open(new SandboxWindow(backend, fixture.State, games[0].SourceLauncherPath), "沙盒多開", () => Task.Delay(300));
        await Open(new SandboxWindow(backend, fixture.State with { SandboxInstances = [], SandboxStatuses = [] }), "沙盒多開-空", () => Task.Delay(300));
        foreach (var g in games.Take(2)) backend.GameUpdates[g.Id] = new(["gameclient.exe", "data.pak"], 3L << 30);
        await Open(new SandboxWindow(backend, fixture.State, games[0].SourceLauncherPath), "沙盒多開-原版較新", () => Task.Delay(500)); backend.GameUpdates.Clear();
        backend.TargetAnswer = request => new("", "", request.ProxyId == nodes[3].Id, 25, false, 0, 4021, "", DateTimeOffset.UtcNow) { Reason = request.ProxyId == nodes[3].Id ? "" : "對方拒絕連線（線路回覆碼 05）" };
        var compared = new LineComparisonWindow(backend, fixture.State with { GlobalProxy = new() { Enabled = true, ProxyId = nodes[12].Id } }, new[] { 80, 5001, 5502 }.Select(port => new UnreachableDestination(nodes[12].Id, nodes[12].Name, "gameclient.exe", "203.0.113.24", port, 3, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)).ToArray());
        await Open(compared, "比對線路", async () => { await compared.Finished; Check(((Button)compared.FindName("SwitchLine")).IsVisible || ((TextBlock)compared.FindName("Verdict")).Text.Contains("就連得到"), "The comparison has no verdict."); });
        await Open(new SandboxStorageWindow(backend, games[0].Id), "沙盒儲存空間", () => Task.Delay(200));
        var emulators = Enumerable.Range(0, 8).Select(i => new TargetInstance(LdPlayer.Key(@"C:\LD\ldconsole.exe", i), "雷電 " + i, "LDPlayer", @"C:\LD\ldconsole.exe", i, false, [])).ToArray();
        await Open(new AutoProxyWindow(new() { Kind = "Process", Pattern = "Login.exe" }, @"C:\LD\ldconsole.exe", nodes.Length, nodes, probes, emulators, "", fixture.State.Bindings), "自動代理-程式");
        await Open(new AutoProxyWindow(new() { Kind = "Emulator", EmulatorAssignments = emulators.Select((t, i) => new EmulatorAssignment("LDPlayer", t.Path, t.Index, t.Name, nodes[i].Id)).ToArray() }, @"C:\LD\ldconsole.exe", nodes.Length, nodes, probes, emulators, "", fixture.State.Bindings), "自動代理-固定編號");
        // Enter in a number field uses the number; it must not press the window's save button.
        string console = Path.Combine(output, "ldconsole.exe"); File.WriteAllText(console, "synthetic; never executed");
        var numbers = Place(new AutoProxyWindow(new() { Kind = "Emulator" }, console, nodes.Length, nodes, probes, [], "", []));
        numbers.Show(); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        try {
            var index = (TextBox)numbers.FindName("WindowIndex"); index.Text = "7";
            index.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(index), 0, Key.Enter) { RoutedEvent = Keyboard.KeyDownEvent });
            Check(numbers.IsVisible && ((DataGrid)numbers.FindName("MappingGrid")).Items.Count == 1, "Enter in the instance number field closed the window or did not add the number: " + ((TextBlock)numbers.FindName("Error")).Text);
        } finally { numbers.Close(); }
        await Open(new AssignmentWindow(nodes, Enumerable.Range(0, 9).Select(i => process with { Key = "pid:" + i, Processes = [new(5000 + i, 1)] }).ToArray(), true, probes: probes), "分配節點");
        await Open(new VmwareWindow(backend, fixture.State, []), "虛擬機規則", () => Task.Delay(300));
        var global = new GlobalProxyWindow(nodes, new() { RemoteControlExecutables = Enumerable.Range(1, 3).Select(i => $@"C:\Remote{i}\remote.exe").ToArray() }, probes, state: fixture.State);
        await Open(global, "全局代理", () => { ((Expander)global.FindName("CustomRemoteExpander")).IsExpanded = true; return Task.CompletedTask; });
        await Open(new ProxyEditWindow(nodes[0]), "修改節點");
        await Open(new SandboxLaunchWindow(backend, [games[0]], 1), "啟動遊戲", () => Task.Delay(300));
        var update = new UpdateWindow(new ReleaseClient(), Path.Combine(output, "update-preferences.json")); typeof(UpdateWindow).GetField("initialCheckStarted", Private)!.SetValue(update, true);
        await Open(update, "檢查更新", () => { var notes = (TextBox)update.FindName("ReleaseNotes"); notes.Text = string.Join("\n", Enumerable.Range(1, 30).Select(i => "更新內容第 " + i + " 行")); notes.Visibility = Visibility.Visible; return Task.CompletedTask; });

        var startup = new CrashingStartup(); var main = Place(new MainWindow(backend, startup)); ((System.Windows.Forms.NotifyIcon)typeof(MainWindow).GetField("tray", Private)!.GetValue(main)!).Visible = false;
        try {
            main.Show(); await Until(() => typeof(MainWindow).GetField("snapshot", Private)!.GetValue(main) is not null); await Task.Delay(300);
            ((DispatcherTimer)typeof(MainWindow).GetField("timer", Private)!.GetValue(main)!).Stop();
            string[] pages = ["窗口列表", "規則管理", "代理與檢測", "設定"];
            void Page(int index) => typeof(MainWindow).GetMethod("SelectWorkspace", Private)!.Invoke(main, [index]);
            for (int page = 0; page < pages.Length; page++) {
                Page(page); ((ComboBox)main.FindName("WindowFilter")).SelectedIndex = 1;
                if (page == 3) foreach (var expander in All<Expander>(main)) expander.IsExpanded = true;
                if (page == 2) { ((DataGrid)main.FindName("ProxyGrid")).SelectedIndex = 0; ((Expander)main.FindName("ProxyDetailExpander")).IsExpanded = true; }
                await Inspect(main, "主畫面-" + pages[page]);
            }
            fixture.State = fixture.State with { GlobalProxy = new() { Enabled = true, ProxyId = nodes[12].Id }, GlobalProxyRouting = true, GlobalProxyStatus = "全局：代理執行中", Targets = [] };
            Page(0); ((ComboBox)main.FindName("WindowFilter")).SelectedIndex = 0; await (Task)typeof(MainWindow).GetMethod("Refresh", Private)!.Invoke(main, [false, true])!;
            await Inspect(main, "主畫面-全局開啟");
            // The service dies: the banner says that the network is held, and only the user may lift the block.
            fixture.State = fixture.State with { GlobalGuarded = true }; await (Task)typeof(MainWindow).GetMethod("Refresh", Private)!.Invoke(main, [false, true])!;
            startup.Crashed = true;
            var online = typeof(Backend).GetProperty(nameof(Backend.Online))!; online.SetValue(backend, false);
            typeof(MainWindow).GetMethod("RenderGlobalProxy", Private)!.Invoke(main, []);
            var release = (Button)main.FindName("StopGlobalBanner");
            Check(release is { IsEnabled: true, Content: "恢復本地網路" } && ((TextBlock)main.FindName("GlobalHeading")).Text.Contains("外網已擋住"), "A crashed service does not say that the network is held.");
            await Inspect(main, "主畫面-服務中斷");
            // The nodes are kept by the service; an empty local list must not look as if they were gone.
            var shown = typeof(MainWindow).GetField("snapshot", Private)!; var last = (Snapshot)shown.GetValue(main)!;
            shown.SetValue(main, last with { Proxies = [], Probes = [] }); typeof(MainWindow).GetMethod("RenderSnapshot", Private)!.Invoke(main, []);
            Check(((TextBlock)main.FindName("ProxyCount")).Text == "14" && ((TextBlock)main.FindName("ProxyEmptyTitle")).Text == "背景服務未連線", "The nodes look deleted while the service is away.");
            Page(2); await Inspect(main, "主畫面-服務中斷節點"); Page(0);
            shown.SetValue(main, last); typeof(MainWindow).GetMethod("RenderSnapshot", Private)!.Invoke(main, []);
            var confirm = typeof(MainWindow).GetField("confirmBulkAction", Private)!; var ask = confirm.GetValue(main); bool agree = false;
            confirm.SetValue(main, new Func<string, string, bool>((_, _) => agree));
            release.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Check(startup.Releases == 0, "The block was lifted without the user's consent.");
            agree = true; release.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await Until(() => startup.Releases == 1);
            startup.Crashed = false; online.SetValue(backend, true);
            await Task.Delay(200); await (Task)typeof(MainWindow).GetMethod("Refresh", Private)!.Invoke(main, [false, true])!;
            Check((string)release.Content == "切換本地網路", "The banner keeps the crash state after the service is back.");
            // Turning the global proxy off shows the real address to every program: never with one stray click.
            agree = false; release.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await Task.Delay(100); Check(fixture.GlobalWrites == 0, "The global proxy was turned off without the user's consent.");
            agree = true; release.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await Until(() => fixture.GlobalWrites == 1);
            confirm.SetValue(main, ask);
            foreach (var (method, title) in new[] { ("ShowImportDialog", "匯入節點"), ("PickProcess", "加入一般程序") }) {
                _ = main.Dispatcher.BeginInvoke(new Action(() => typeof(MainWindow).GetMethod(method, Private)!.Invoke(main, [])));
                Window? dialog = null; await Until(() => (dialog = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w != main && w.IsVisible && w.Title.StartsWith(title))) is not null);
                await Task.Delay(300); try { await Inspect(dialog!, title); } finally { dialog!.Close(); }
            }
        } finally { typeof(MainWindow).GetField("quitting", Private)!.SetValue(main, true); main.Close(); await Task.Delay(100); }

        var found = issues.Distinct().ToArray();
        File.WriteAllLines(Path.Combine(output, "issues.txt"), found);
        Console.WriteLine($"UI audit: {inspected} window states, {wheeled} wheel targets, {found.Length} problems.");
        foreach (string issue in found) Console.WriteLine("  " + issue);
        Check(wheeled > 100 && found.Length == 0, $"{found.Length} UI problems, listed above.");
    }

    // A service that Windows reports as crashed is shown at once; one that only answers late keeps its last view for two refreshes.
    private static async Task VerifyCrashIsNotShownAsRunning(Snapshot state)
    {
        string directory = Path.Combine(Path.GetTempPath(), "xa-backend-" + Guid.NewGuid().ToString("N")); bool away = false, crashed = false;
        try {
            var backend = new Backend(directory, (command, _) => away ? throw new TimeoutException() : Task.FromResult(command.Action == "snapshot" ? Reply.Success(state) : Reply.Success(true)), () => crashed);
            await backend.Snapshot([]); away = true; await backend.Snapshot([]); await backend.Snapshot([]); Check(backend.Online, "A slow service is shown as gone.");
            await backend.Snapshot([]); Check(!backend.Online, "A missing service stays shown as connected.");
            away = false; await backend.Snapshot([]); away = crashed = true; await backend.Snapshot([]); Check(!backend.Online, "A crashed service is still shown as connected.");
        } finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }
    private sealed class CrashingStartup : IDesktopStartupController
    {
        public bool Crashed; public int Releases;
        public DesktopStartupState Read() => new(true, false, "Windows 登入時開啟主程式；關閉主程式會同步停止代理服務。");
        public Task SetEnabledAsync(bool enabled) => Task.CompletedTask;
        public Task StartServiceAsync() => Task.CompletedTask;
        public bool ServiceCrashed() => Crashed;
        public Task ReleaseNetworkAsync() { Releases++; return Task.CompletedTask; }
    }
    private static IEnumerable<T> All<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var inner in All<T>(child)) yield return inner;
        }
    }
    private static IEnumerable<DependencyObject> Up(DependencyObject? from) { for (; from is not null; from = from is Visual ? VisualTreeHelper.GetParent(from) : LogicalTreeHelper.GetParent(from)) yield return from; }
    // How a problem names its control: x:Name if there is one, else what it says or what it holds.
    private static string Who(DependencyObject element)
    {
        var control = Up(element).OfType<FrameworkElement>().FirstOrDefault(f => f.Name.Length > 0 && !f.Name.StartsWith("PART_") && f.TemplatedParent is null);
        string text = element is ContentControl { Content: string label } ? "「" + label + "」" : element is TextBlock t ? "「" + (t.Text.Length > 26 ? t.Text[..26] + "…" : t.Text) + "」" : "";
        return element.GetType().Name + text + (control is null ? "" : " @" + control.Name);
    }
    private static bool Shown(FrameworkElement e) => e.IsVisible && e.ActualWidth > 0 && e.ActualHeight > 0;

    // One wheel notch as Windows delivers it: down the tree, then up from the element under the pointer.
    private static void Notch(UIElement on, int delta)
    {
        var tunnel = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = Mouse.PreviewMouseWheelEvent };
        on.RaiseEvent(tunnel);
        if (!tunnel.Handled) on.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = Mouse.MouseWheelEvent });
    }
    private static int Wheel(Window window, string at, List<string> issues)
    {
        int tested = 0;
        foreach (var page in All<ScrollViewer>(window).Where(s => Shown(s) && s.TemplatedParent is null && s.ScrollableHeight > 1).ToArray()) {
            var seen = new HashSet<DependencyObject>();
            for (int step = 0; step <= 12; step++) {
                double offset = page.ScrollableHeight * step / 12;
                page.ScrollToVerticalOffset(offset); page.UpdateLayout();
                for (double y = 6; y < page.ViewportHeight; y += 22) for (double x = 12; x < page.ViewportWidth; x += 60) {
                    if (page.InputHitTest(new Point(x, y)) is not UIElement hit) continue;
                    var control = Up(hit).OfType<Control>().FirstOrDefault(c => c is DataGrid or ListBox or ComboBox or TextBox or ButtonBase or ScrollBar or Expander || c == page) ?? page;
                    if (control is ScrollBar || !seen.Add(control)) continue;
                    tested++;
                    // Down from the top and up from the bottom; inner lists are first run to their own end.
                    foreach (int delta in new[] { -120, 120 }) {
                        double start = delta < 0 ? Math.Max(0, Math.Min(offset, page.ScrollableHeight - 40)) : Math.Min(page.ScrollableHeight, Math.Max(offset, 40));
                        page.ScrollToVerticalOffset(start); page.UpdateLayout(); double before = page.VerticalOffset;
                        for (int i = 0; i < 40 && Math.Abs(page.VerticalOffset - before) < 0.5; i++) {
                            // Rows are recycled while the inner list runs: take what is under the pointer now.
                            Notch(page.InputHitTest(new Point(x, y + offset - before)) as UIElement ?? hit, delta); page.UpdateLayout();
                        }
                        if (Math.Abs(page.VerticalOffset - before) < 0.5) issues.Add($"{at}：滑鼠在 {Who(control)} 上時，滾輪{(delta < 0 ? "往下" : "往上")}不會捲動頁面");
                    }
                    page.ScrollToVerticalOffset(offset); page.UpdateLayout();
                }
            }
            page.ScrollToVerticalOffset(0); page.UpdateLayout();
        }
        foreach (var picker in All<ComboBox>(window).Where(c => Shown(c) && c.IsEnabled && c.Items.Count > 1).ToArray()) {
            picker.Focus(); int chosen = picker.SelectedIndex;
            Notch(picker, -120); Notch(picker, 120); Notch(picker, 120);
            if (picker.SelectedIndex != chosen) { issues.Add($"{at}：滾輪滑過 {Who(picker)} 會直接改掉選項"); picker.SelectedIndex = chosen; }
        }
        return tested;
    }
    private static void Cut(Window window, string at, List<string> issues)
    {
        var frame = (FrameworkElement)window.Content;
        foreach (var text in All<TextBlock>(window).Where(t => Shown(t) && t.Text.Trim().Length > 1).ToArray()) {
            if (text.TextWrapping != TextWrapping.NoWrap) continue;
            var natural = new FormattedText(text.Text, CultureInfo.CurrentCulture, text.FlowDirection, new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch), text.FontSize, Brushes.Black, null, TextFormattingMode.Display, 1).WidthIncludingTrailingWhitespace;
            bool cut = false;
            foreach (var parent in Up(text).OfType<FrameworkElement>().TakeWhile(p => p != window)) {
                if (LayoutInformation.GetLayoutClip(parent)?.Bounds is { IsEmpty: false } clip && text.TransformToAncestor(parent is Visual v && v != text ? v : text) is { } to && to.Transform(new Point(natural, 0)).X > clip.Right + 1.5) cut = true;
                else if (parent != text && parent.ClipToBounds && text.TransformToAncestor(parent).Transform(new Point(natural, 0)).X > parent.ActualWidth + 1.5) cut = true;
                if (cut || parent is ScrollContentPresenter) break;
            }
            if (text.TextTrimming == TextTrimming.None) { if (cut) issues.Add($"{at}：文字被切斷 {Who(text)}"); }
            else if (natural > text.ActualWidth + 1.5 && !Up(text).OfType<FrameworkElement>().TakeWhile(p => p is not Window).Any(p => p.ToolTip is not null)) issues.Add($"{at}：文字省略後看不到完整內容 {Who(text)}");
        }
        // Outside a scrolling page nothing may be squeezed out by its neighbours: what is there must be there completely.
        foreach (var control in All<Control>(window).Where(c => c.IsVisible && c.TemplatedParent is null && c is ButtonBase or DataGrid or TextBox or ComboBox && !Up(c).Skip(1).Any(p => p is ScrollViewer or DataGrid)).ToArray()) {
            var part = new Rect(control.RenderSize);
            foreach (var parent in Up(control).OfType<FrameworkElement>().TakeWhile(p => p != window))
                if (LayoutInformation.GetLayoutClip(parent)?.Bounds is { } clip) part.Intersect(parent == control ? clip : parent.TransformToDescendant(control).TransformBounds(clip));
            if (part.IsEmpty || control.ActualHeight < 14 || part.Height < control.ActualHeight - 2 || part.Width < control.ActualWidth - 2) issues.Add($"{at}：被擠掉或只露出一部分 {Who(control)}");
        }
        foreach (var button in All<ButtonBase>(window).Where(b => Shown(b) && b.TemplatedParent is null).ToArray()) {
            var outer = Up(button).OfType<ScrollViewer>().FirstOrDefault(); var box = button.TransformToAncestor(frame).TransformBounds(new Rect(button.RenderSize));
            if (box.Left < -1 || box.Right > frame.ActualWidth + 1 || outer is null && (box.Top < -1 || box.Bottom > frame.ActualHeight + 1)) issues.Add($"{at}：按鈕超出視窗 {Who(button)}");
            if (button is Button && button.ActualHeight < 24) issues.Add($"{at}：按鈕太小（高 {button.ActualHeight:F0}） {Who(button)}");
        }
    }
    private static void Lists(Window window, string at, bool small, List<string> issues)
    {
        foreach (var grid in All<DataGrid>(window).Where(g => Shown(g) && g.Items.Count > 0).ToArray()) {
            double needed = Math.Min(grid.Items.Count, small ? 1 : 3) * (double.IsNaN(grid.RowHeight) ? 40 : grid.RowHeight) + 42;
            if (grid.ActualHeight < needed - 2) issues.Add($"{at}：清單只剩 {grid.ActualHeight:F0} px，放不下 {(small ? 1 : Math.Min(3, grid.Items.Count))} 列 {Who(grid)}");
            if (All<ScrollBar>(grid).FirstOrDefault(b => b.Orientation == Orientation.Vertical && Shown(b)) is { } bar && All<Thumb>(bar).FirstOrDefault() is { ActualHeight: < 24 } thumb) issues.Add($"{at}：捲軸太小抓不到（{thumb.ActualHeight:F0} px） {Who(grid)}");
            if (!small && All<ScrollViewer>(grid).FirstOrDefault() is { ComputedHorizontalScrollBarVisibility: Visibility.Visible }) issues.Add($"{at}：清單需要左右捲動 {Who(grid)}");
        }
    }
    private static void Names(Window window, string at, List<string> issues)
    {
        foreach (var control in All<Control>(window).Where(c => Shown(c) && c.Focusable && c.TemplatedParent is null && c is ButtonBase or ComboBox or TextBox or PasswordBox or DatePicker or ListBox or DataGrid).Where(Shown).ToArray()) {
            string name = UIElementAutomationPeer.CreatePeerForElement(control)?.GetName() ?? "";
            if (name.Trim().Length == 0 || control is Button && name.Length == 1) issues.Add($"{at}：螢幕報讀沒有名稱 {Who(control)}");
        }
    }
}
