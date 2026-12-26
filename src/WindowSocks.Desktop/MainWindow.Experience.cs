using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using WindowSocks.Core;

namespace WindowSocks.Desktop;

// Layout memory, incremental list updates, tray status and problem notifications.
public partial class MainWindow
{
    private readonly ObservableCollection<TargetRow> targetItems = [];
    private ObservableCollection<ProxyRow> proxyItems = [];
    private readonly ObservableCollection<ProxyRuleItem> ruleItems = [];
    private readonly DispatcherTimer searchTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private UiPreferences preferences = new();
    private bool preferencesLoaded;
    private System.Windows.Forms.ToolStripMenuItem? trayStatusItem, trayGlobalItem;
    private readonly Dictionary<string, System.Drawing.Icon> trayStatusIcons = [];
    private string trayTone = "normal";
    private HashSet<string> blockedTargets = [];
    private bool? lastOnlineState;
    private bool lastGlobalProblem;
    private DateTimeOffset lastProblemNotice = DateTimeOffset.MinValue;
    private bool trayHintShown;
    private readonly HashSet<string> hiddenUnreachable = [], notifiedUnreachable = [];
    private static readonly TimeSpan ForegroundRefresh = TimeSpan.FromSeconds(5), BackgroundRefresh = TimeSpan.FromSeconds(15);

    private void InitializeExperience()
    {
        TargetGrid.ItemsSource = targetItems; ProxyGrid.ItemsSource = proxyItems; RuleGrid.ItemsSource = ruleItems;
        searchTimer.Tick += (_, _) => { searchTimer.Stop(); RenderProxyList(); };
        if (integrateShell) { preferences = UiPreferences.Current; preferencesLoaded = true; }
        CloseToTrayOption.IsChecked = preferences.CloseToTray; CompactRowsOption.IsChecked = preferences.CompactRows; NotifyProblemsOption.IsChecked = preferences.NotifyProblems; ColorInstanceWindowsOption.IsChecked = preferences.ColorInstanceWindows;
        ApplyRowDensity();
        MuMuPath.Text = backend.MuMuConsolePath;
        SandboxBatchLabelChanged += (_, _) => BatchSandboxButton.Content = SandboxBatchLabel;
        SourceInitialized += (_, _) => RestorePlacement();
        IsVisibleChanged += (_, _) => UpdateRefreshCadence();
        StateChanged += (_, _) => UpdateRefreshCadence();
    }

    private static void SyncRows<T>(ObservableCollection<T> items, IReadOnlyList<T> source, Func<T, string> key, Func<T, string> signature) => RowSync.Sync(items, source, key, signature);
    // Hundreds of single inserts (clearing a search over a 2000-node pool) are slower than one
    // reset; swap in a new collection and carry the user's column sort over.
    private void SyncProxyRows(IReadOnlyList<ProxyRow> source)
    {
        var existing = proxyItems.Select(r => r.Profile.Id).ToHashSet();
        int added = source.Count(r => !existing.Contains(r.Profile.Id)), removed = proxyItems.Count - (source.Count - added);
        if (added + removed <= 200) { RowSync.Sync(proxyItems, source, r => r.Profile.Id.ToString(), ProxySignature); return; }
        var view = CollectionViewSource.GetDefaultView(ProxyGrid.ItemsSource);
        var sorts = view?.SortDescriptions.ToArray() ?? [];
        var directions = ProxyGrid.Columns.Select(c => c.SortDirection).ToArray();
        proxyItems = new ObservableCollection<ProxyRow>(source);
        ProxyGrid.ItemsSource = proxyItems;
        var next = CollectionViewSource.GetDefaultView(proxyItems);
        foreach (var sort in sorts) next.SortDescriptions.Add(sort);
        for (int i = 0; i < directions.Length && i < ProxyGrid.Columns.Count; i++) ProxyGrid.Columns[i].SortDirection = directions[i];
    }
    private static string TargetSignature(TargetRow r) => string.Join("\u001f", r.Name, r.Proxy, r.Exit, r.State, r.Traffic, r.Protocols, r.ConnectedAt?.UtcTicks, r.Connections,
        r.Members, r.AccountPort, r.EntryIp, r.InstanceDetail, r.Target.Running, r.Node?.Account, r.Node?.Profile.Port, r.Color, r.Idle);
    private static string ProxySignature(ProxyRow r) => string.Join("\u001f", r.Profile.Name, r.Profile.Host, r.Profile.Port, r.Profile.Username, r.Expiration, r.Probe?.At.UtcTicks,
        r.Probe?.CheckId, r.Probe?.UdpPending, r.Probe?.TcpExit, r.Probe?.UdpExit, r.Probe?.Location?.Label, r.Count, r.Owners, r.Probing, r.Queued, r.StaleAtBuild, r.Latency, r.Allocation.Label, r.Allocation.Detail);

    private static void SetLogText(TextBox box, string text)
    {
        if (box.Text == text) return;
        bool atEnd = box.ExtentHeight <= box.ViewportHeight || box.VerticalOffset + box.ViewportHeight >= box.ExtentHeight - 2;
        double offset = box.VerticalOffset;
        box.Text = text;
        if (atEnd) box.ScrollToEnd(); else box.ScrollToVerticalOffset(offset);
    }

    private void RenderOutages()
    {
        var recent = DateTimeOffset.UtcNow.AddHours(-24);
        int today = snapshot!.Outages.Count(o => o.Start >= recent);
        OutagePanel.Header = today > 0 ? $"斷線紀錄（24 小時內 {today} 次）" : "斷線紀錄";
        SetLogText(OutageLog, snapshot.Outages.Length > 0 ? string.Join(Environment.NewLine, snapshot.Outages.Select(o => o.Label))
            : !backend.Online ? "背景服務未連線，連線後顯示。" : snapshot.SupportsOutageLog ? "尚無斷線紀錄。線路中斷、整台電腦斷網、睡眠、服務中斷及遊戲連線中斷都會記錄在這裡。" : "目前的背景服務版本尚不支援，請更新背景服務。");
    }

    // The line works, yet a program does not get through to its server: name both instead of leaving it at "代理中".
    private void RenderUnreachable()
    {
        var current = backend.Online && snapshot is not null ? snapshot.Unreachable : [];
        hiddenUnreachable.IntersectWith(current.Select(u => u.Key));
        var shown = current.Where(u => !hiddenUnreachable.Contains(u.Key)).ToArray();
        // Small windows keep their list: one line there, the rest in the tooltip.
        bool brief = Workspace.ActualHeight is > 0 and < 650;
        string full = UnreachableDestination.Summary(shown), text = brief ? UnreachableDestination.Brief(shown) : full;
        if (UnreachableText.Text != text) UnreachableText.Text = text;
        UnreachableBanner.ToolTip = brief && full.Length > 0 ? full : null;
        UnreachableBanner.Padding = brief ? new(14, 2, 6, 2) : new(14, 9, 14, 9); UnreachableBanner.Margin = new(0, 0, 0, brief ? 6 : 10);
        CompareLines.Padding = HideUnreachable.Padding = brief ? new(8, 2, 8, 2) : new(10, 5, 10, 5); UnreachableText.VerticalAlignment = brief ? VerticalAlignment.Center : VerticalAlignment.Top;
        UnreachableBanner.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
    private DateTimeOffset comparedAt = DateTimeOffset.MinValue;
    // Shows the comparison; a dialog in use, replaced by the UI checks.
    private Func<LineComparisonWindow, bool?> showComparison = window => window.ShowDialog();
    private async void CompareLinesClick(object sender, RoutedEventArgs e)
    {
        if (snapshot is null || !backend.Online) return;
        var shown = snapshot.Unreachable.Where(u => !hiddenUnreachable.Contains(u.Key)).ToArray(); if (shown.Length == 0) return;
        var wait = comparedAt + LineComparison.Cooldown - DateTimeOffset.UtcNow;
        if (wait > TimeSpan.Zero && wait <= LineComparison.Cooldown) { StatusText.Text = $"剛比對過，請等 {Math.Ceiling(wait.TotalSeconds)} 秒再試，避免對方把連線當成攻擊。"; return; }
        comparedAt = DateTimeOffset.UtcNow;
        var window = new LineComparisonWindow(backend, snapshot, shown) { Owner = this };
        if (showComparison(window) != true || window.SwitchTo is not { } line || snapshot is null) return;
        string name = snapshot.Proxies.FirstOrDefault(p => p.Id == line) is { } chosen ? new LineAttempt(shown[0], chosen, false).LineName : "";
        if (!confirmBulkAction($"全局代理換成「{name}」？\n\n使用全局代理的程式會中斷一次，出口 IP 也會改變；遊戲可能要重新登入。", "比對線路")) return;
        await Run("正在套用全局代理…", async () => {
            await Refresh(false, skipDiscovery: true);
            if (snapshot is not { GlobalProxy.Enabled: true }) throw new InvalidOperationException("全局代理已停用，沒有變更節點。");
            try { await backend.Act("setGlobalProxy", snapshot.GlobalProxy with { ProxyId = line }); }
            finally { await Refresh(false, skipDiscovery: true); }
        });
    }
    private void HideUnreachableClick(object sender, RoutedEventArgs e)
    {
        if (snapshot is null) return;
        hiddenUnreachable.UnionWith(snapshot.Unreachable.Select(u => u.Key)); RenderUnreachable();
    }

    private void UpdateRefreshCadence()
    {
        var interval = !IsVisible || WindowState == WindowState.Minimized ? BackgroundRefresh : ForegroundRefresh;
        if (timer.Interval != interval) timer.Interval = interval;
    }

    private void ApplyRowDensity()
    {
        double height = preferences.CompactRows ? 44 : 60;
        TargetGrid.RowHeight = ProxyGrid.RowHeight = RuleGrid.RowHeight = height;
    }

    private void RestorePlacement()
    {
        var work = SystemParameters.WorkArea;
        if (preferencesLoaded && preferences.Width is > 0 && preferences.Height is > 0) { Width = preferences.Width.Value; Height = preferences.Height.Value; }
        Width = Math.Min(Width, work.Width); Height = Math.Min(Height, work.Height);
        MinWidth = Math.Min(MinWidth, work.Width); MinHeight = Math.Min(MinHeight, work.Height);
        if (!integrateShell) return; // previews and UI checks place the window themselves
        bool restored = false;
        if (preferencesLoaded && preferences.Left is { } left && preferences.Top is { } top && MonitorWorkArea(new System.Windows.Point(left + 60, top + 16)) is { } monitor
            && monitor.Contains(new System.Windows.Point(left + Math.Min(Width, 300) - 60, top + 16))) {
            // Restore only when the title bar is on a connected monitor; fit that monitor.
            Width = Math.Min(Width, monitor.Width); Height = Math.Min(Height, monitor.Height);
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = Math.Min(left, monitor.Right - Width); Top = Math.Max(monitor.Top, Math.Min(top, monitor.Bottom - Height)); restored = true;
        }
        if (!restored) { WindowStartupLocation = WindowStartupLocation.Manual; Left = work.Left + (work.Width - Width) / 2; Top = work.Top + (work.Height - Height) / 2; }
        if (preferencesLoaded && preferences.Maximized) WindowState = WindowState.Maximized;
    }

    // Work area (in WPF units) of the monitor that contains the point, or null when no monitor does.
    private Rect? MonitorWorkArea(System.Windows.Point point)
    {
        var toDevice = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformToDevice ?? System.Windows.Media.Matrix.Identity;
        var fromDevice = toDevice; if (fromDevice.HasInverse) fromDevice.Invert();
        var device = toDevice.Transform(point);
        foreach (var screen in System.Windows.Forms.Screen.AllScreens) {
            var area = screen.WorkingArea;
            if (!area.Contains((int)device.X, (int)device.Y)) continue;
            var topLeft = fromDevice.Transform(new System.Windows.Point(area.Left, area.Top));
            var bottomRight = fromDevice.Transform(new System.Windows.Point(area.Right, area.Bottom));
            return new Rect(topLeft, bottomRight);
        }
        return null;
    }

    private void SavePlacement()
    {
        if (!preferencesLoaded) return;
        var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, ActualWidth, ActualHeight) : RestoreBounds;
        if (bounds.Width > 0 && bounds.Height > 0 && !double.IsInfinity(bounds.Left)) {
            preferences.Left = bounds.Left; preferences.Top = bounds.Top; preferences.Width = bounds.Width; preferences.Height = bounds.Height;
        }
        preferences.Maximized = WindowState == WindowState.Maximized;
        preferences.LastPage = Pages.SelectedIndex;
        preferences.Save();
    }

    private void UiPreferenceClick(object sender, RoutedEventArgs e)
    {
        preferences.CloseToTray = CloseToTrayOption.IsChecked == true;
        preferences.CompactRows = CompactRowsOption.IsChecked == true;
        preferences.NotifyProblems = NotifyProblemsOption.IsChecked == true;
        bool recolor = preferences.ColorInstanceWindows != (ColorInstanceWindowsOption.IsChecked == true);
        preferences.ColorInstanceWindows = ColorInstanceWindowsOption.IsChecked == true;
        ApplyRowDensity();
        if (recolor && preferencesLoaded) PaintInstanceWindows();
        if (preferencesLoaded) preferences.Save();
    }

    private async void BrowseMuMuClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "MuMu 命令列|MuMuManager.exe" };
        if (dialog.ShowDialog(this) == true) await Run("正在設定 MuMu 路徑…", async () => { backend.MuMuConsolePath = dialog.FileName; MuMuPath.Text = dialog.FileName; await Refresh(true); });
    }

    private void BuildTrayMenu(System.Windows.Forms.ContextMenuStrip menu)
    {
        trayStatusItem = new System.Windows.Forms.ToolStripMenuItem("狀態讀取中") { Enabled = false };
        trayGlobalItem = new System.Windows.Forms.ToolStripMenuItem("開啟全局代理…", null, (_, _) => Dispatcher.Invoke(TrayGlobalClick));
        menu.Items.Add(trayStatusItem);
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add(trayGlobalItem);
        menu.Items.Add("立即檢測全部節點", null, (_, _) => Dispatcher.Invoke(TrayProbeAllClick));
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("開啟 xa sk5", null, (_, _) => Dispatcher.Invoke(Restore));
        menu.Items.Add("退出", null, (_, _) => Dispatcher.Invoke(RequestExit));
    }

    // A tray click must not stack a second modal dialog on top of one that is already open.
    private bool FocusOpenDialog()
    {
        var open = OwnedWindows.OfType<Window>().FirstOrDefault(w => w.IsVisible);
        if (open is null) return false;
        Restore(); open.Activate(); return true;
    }
    private void TrayGlobalClick()
    {
        if (FocusOpenDialog() || busy) return;
        if (snapshot?.GlobalProxy.Enabled == true && StopGlobal.IsEnabled) {
            Restore(); // the confirmation needs a visible owner
            StopGlobalClick(this, new RoutedEventArgs());
        }
        else { Restore(); GlobalProxyClick(this, new RoutedEventArgs()); }
    }
    private void TrayProbeAllClick() { if (!FocusOpenDialog()) ProbeAllClick(this, new RoutedEventArgs()); }

    // Only real failures alert: a window the user paused, or one assigned but not yet enabled,
    // is also reported as 已封鎖 by the service and must not turn the tray red.
    internal static bool IsFailureState(string state) =>
        WaitsForPlace(state) || WaitsForLine(state) || !state.Contains("暫停", StringComparison.Ordinal) && !state.Contains("UDP 異常", StringComparison.Ordinal) &&
        (state.Contains("異常", StringComparison.Ordinal) || state.Contains("重複", StringComparison.Ordinal) || state.Contains("失敗", StringComparison.Ordinal) ||
         state.Contains("容量不足", StringComparison.Ordinal) || state.Contains("未就緒", StringComparison.Ordinal) || state.Contains("未通過", StringComparison.Ordinal) ||
         state.Contains("身分變更", StringComparison.Ordinal) || state.Contains("不可用", StringComparison.Ordinal));

    internal static bool WaitsForPlace(string state) => state is "名額已滿 · 已封鎖" or "沒有節點 · 已封鎖";

    // The game keeps its rule and its connections; the line or the computer's own network is away.
    internal static bool WaitsForLine(string state) => state.Contains("線路中斷", StringComparison.Ordinal) || state.Contains("電腦網路中斷", StringComparison.Ordinal);

    // Called after every render: tray icon/tooltip reflect health, and problems that start while
    // the window is in the background raise one Windows notification.
    private void ObserveProblems(GlobalProxyDisplay state)
    {
        if (snapshot is null) return;
        bool online = backend.Online;
        bool globalProblem = snapshot.GlobalProxy.Enabled && online && (state.Title.Contains("受阻", StringComparison.Ordinal) || state.Title.Contains("封鎖", StringComparison.Ordinal) || WaitsForLine(state.Title) || state.Title.Contains("尚未生效", StringComparison.Ordinal));
        var blocked = windowRows.Where(r => IsFailureState(r.State)).ToArray();
        var newlyBlocked = blocked.Where(r => !blockedTargets.Contains(r.Target.Key)).ToArray();
        bool serviceLost = lastOnlineState == true && !online;
        bool newGlobalProblem = globalProblem && !lastGlobalProblem;
        bool sandboxesCut = serviceLost && (lastConnectedSnapshot?.SandboxInstances.Length ?? 0) > 0;
        // Offline rows only say "待服務套用"; keep the last known failures so a reconnect does not
        // report every existing failure as new.
        var previousBlocked = blockedTargets;
        if (online) blockedTargets = blocked.Select(r => r.Target.Key).ToHashSet();
        lastOnlineState = online; lastGlobalProblem = globalProblem;

        string tone = serviceLost || !online && lastConnectedSnapshot is not null || globalProblem || blocked.Length > 0 ? "error" : !online ? "warning" : "normal";
        string status = !online ? (lastConnectedSnapshot is null ? "離線模式（背景服務未連線）" : "背景服務中斷，正在重新連線")
            : blocked.Length > 0 ? $"{blocked.Length} 個窗口受阻 · {state.Title}" : state.Title;
        if (trayStatusItem is not null) trayStatusItem.Text = "狀態：" + status;
        if (trayGlobalItem is not null) {
            bool enabled = snapshot.GlobalProxy.Enabled && online;
            trayGlobalItem.Text = enabled ? "停用全局代理" : "開啟全局代理…";
            trayGlobalItem.Enabled = enabled ? StopGlobal.IsEnabled : online && snapshot.Proxies.Length > 0;
        }
        string tip = "xa sk5 · " + status;
        tray.Text = tip.Length > 63 ? tip[..62] + "…" : tip;
        if (tone != trayTone) { trayTone = tone; tray.Icon = TrayIconFor(tone); }

        var unreachable = online ? snapshot.Unreachable : [];
        if (online) notifiedUnreachable.IntersectWith(unreachable.Select(u => u.Key));
        if (!preferences.NotifyProblems || IsActive && WindowState != WindowState.Minimized && IsVisible) { notifiedUnreachable.UnionWith(unreachable.Select(u => u.Key)); return; }
        var newlyUnreachable = unreachable.Where(u => !notifiedUnreachable.Contains(u.Key)).ToArray();
        string? title = null, message = null;
        if (sandboxesCut) { title = "背景服務中斷"; message = "沙盒遊戲副本目前無法連網（防直連保護）。請開啟 xa sk5 到「設定」啟動背景服務。"; }
        else if (serviceLost) { title = "背景服務中斷"; message = state.CanRelease ? "為避免露出真實 IP，已暫停連外網，正在自動恢復；可開啟 xa sk5 查看。" : "代理中的窗口暫停連網，正在自動重新連線；可開啟 xa sk5 查看。"; }
        else if (snapshot.ComputerOffline && (newGlobalProblem || newlyBlocked.Any(r => WaitsForLine(r.State)))) { title = "電腦網路中斷"; message = "這台電腦目前無法連上網路，不是單一線路的問題。網路恢復後會自動接續。"; }
        else if (newGlobalProblem) { title = WaitsForLine(state.Title) ? state.Title : "全局代理受阻"; message = state.Hint.Length > 0 ? state.Hint : "全局代理節點目前無法使用，其餘外網保持封鎖。"; }
        else if (online && newlyBlocked.Length > 0) {
            title = "窗口代理受阻";
            message = string.Join("、", newlyBlocked.Take(3).Select(r => r.Name)) + (newlyBlocked.Length > 3 ? $" 等 {newlyBlocked.Length} 個窗口" : "") + " 已暫停連網，請檢查節點。";
            if (newlyBlocked.Where(r => WaitsForLine(r.State)).ToArray() is { Length: > 0 } waitingLine) {
                title = "線路中斷";
                message = string.Join("、", waitingLine.Select(r => r.Node?.Name ?? r.Proxy).Distinct().Take(3)) + " 沒有回應，正在自動重試；恢復後自動接續，期間不會改走直連。影響：" + string.Join("、", waitingLine.Take(3).Select(r => r.Name)) + (waitingLine.Length > 3 ? $" 等 {waitingLine.Length} 個窗口" : "");
            }
            if (newlyBlocked.FirstOrDefault(r => WaitsForPlace(r.State)) is { } waiting) {
                title = waiting.State.StartsWith("名額", StringComparison.Ordinal) ? "節點名額已滿" : "沒有可用節點";
                message = waiting.Name + " 沒有分配到節點，已暫停連網以免露出真實 IP。請增加可分配數量，或關閉不用的窗口。";
            }
        }
        bool reach = title is null && newlyUnreachable.Length > 0;
        if (reach) {
            title = "代理正常，但連不到伺服器";
            message = string.Join("、", newlyUnreachable.Take(2).Select(u => $"{u.Program} → {u.Address}:{u.Port}")) + (newlyUnreachable.Length > 2 ? $" 等 {newlyUnreachable.Length} 個位址" : "") + "。可能是線路到不了，或對方沒有開放；詳情請看 xa sk5。";
        }
        if (title is null || message is null) return;
        var now = DateTimeOffset.UtcNow;
        if (!serviceLost && now - lastProblemNotice < TimeSpan.FromSeconds(30)) {
            // Rate-limited: report these windows on a later refresh instead of forgetting them.
            if (online) blockedTargets = previousBlocked.Union(blocked.Select(r => r.Target.Key).Except(newlyBlocked.Select(r => r.Target.Key))).ToHashSet();
            return;
        }
        lastProblemNotice = now;
        if (reach) notifiedUnreachable.UnionWith(newlyUnreachable.Select(u => u.Key));
        if (backgroundNotification is not null) backgroundNotification(title, message, 5000);
        else if (integrateShell) tray.ShowBalloonTip(5000, title, message, System.Windows.Forms.ToolTipIcon.Warning);
    }

    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint handle);
    private System.Drawing.Icon TrayIconFor(string tone)
    {
        if (tone == "normal") return trayIcon;
        if (trayStatusIcons.TryGetValue(tone, out var cached)) return cached;
        using var bitmap = new System.Drawing.Bitmap(32, 32);
        using (var g = System.Drawing.Graphics.FromImage(bitmap)) {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(System.Drawing.Color.Transparent);
            using (var sized = new System.Drawing.Icon(trayIcon, 32, 32)) g.DrawIcon(sized, new System.Drawing.Rectangle(0, 0, 32, 32));
            var color = tone == "error" ? System.Drawing.Color.FromArgb(0xC2, 0x41, 0x41) : System.Drawing.Color.FromArgb(0xD8, 0x9A, 0x38);
            using var ring = new System.Drawing.SolidBrush(System.Drawing.Color.White);
            using var dot = new System.Drawing.SolidBrush(color);
            g.FillEllipse(ring, 16, 16, 16, 16); g.FillEllipse(dot, 18, 18, 12, 12);
        }
        nint handle = bitmap.GetHicon();
        try { using var temporary = System.Drawing.Icon.FromHandle(handle); cached = (System.Drawing.Icon)temporary.Clone(); }
        finally { DestroyIcon(handle); }
        trayStatusIcons[tone] = cached;
        return cached;
    }
    private void DisposeTrayStatusIcons() { foreach (var icon in trayStatusIcons.Values) icon.Dispose(); trayStatusIcons.Clear(); }

    private void HideToTray()
    {
        Hide();
        if (trayHintShown) return;
        trayHintShown = true;
        const string title = "xa sk5 在系統匣繼續運作";
        const string message = "按兩下右下角 xa sk5 圖示可開啟視窗；右鍵選「退出」才會停止代理。";
        if (backgroundNotification is not null) backgroundNotification(title, message, 3000);
        else if (integrateShell) tray.ShowBalloonTip(3000, title, message, System.Windows.Forms.ToolTipIcon.Info);
    }

    // ---- Window list: right-click menu and double-click like the other two tables ----
    private static T? RowItemAt<T>(DataGrid grid, MouseButtonEventArgs e) where T : class
    {
        for (var source = e.OriginalSource as DependencyObject; source is not null && source != grid;) {
            if (source is System.Windows.Controls.Primitives.DataGridColumnHeader or System.Windows.Controls.Primitives.ScrollBar) return null;
            if (source is DataGridRow row) return row.Item as T;
            source = source is FrameworkContentElement content ? content.Parent :
                source is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D ? System.Windows.Media.VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }
        return null;
    }
    private bool targetContextOnRow;
    private void TargetGridRightMouseDown(object sender, MouseButtonEventArgs e)
    {
        var item = RowItemAt<TargetRow>(TargetGrid, e);
        targetContextOnRow = item is not null;
        if (item is not null && !TargetGrid.SelectedItems.Contains(item)) { TargetGrid.UnselectAll(); TargetGrid.SelectedItem = item; }
    }
    private void TargetContextOpening(object sender, ContextMenuEventArgs e)
    {
        if (!targetContextOnRow && TargetGrid.SelectedItems.Count == 0 || busy) { e.Handled = true; return; }
        targetContextOnRow = false;
        ContextBindTarget.IsEnabled = RuntimeBind.IsEnabled; ContextBindTarget.Header = RuntimeBind.Content is string text ? text + "…" : "分配節點…";
        ContextEnableTarget.IsEnabled = EnableTargetAction.IsEnabled; ContextPauseTarget.IsEnabled = PauseTargetAction.IsEnabled; ContextUnbindTarget.IsEnabled = UnbindTargetAction.IsEnabled;
    }
    private void TargetGridDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (RowItemAt<TargetRow>(TargetGrid, e) is null || !RuntimeBind.IsEnabled) return;
        BindClick(sender, e);
    }

    // ---- Confirmations for deletes ----
    private bool ConfirmProxyDelete(Guid[] ids)
    {
        if (ids.Length == 0 || snapshot is null) return false;
        var names = snapshot.Proxies.Where(p => ids.Contains(p.Id)).Select(p => "• " + (p.Name.Length > 0 ? p.Name : p.Endpoint)).ToArray();
        string list = string.Join("\n", names.Take(8)) + (names.Length > 8 ? $"\n…另 {names.Length - 8} 個" : "");
        int inUse = snapshot.Bindings.Count(b => ids.Contains(b.ProxyId)) + (snapshot.GlobalProxy.Enabled && ids.Contains(snapshot.GlobalProxy.ProxyId) ? 1 : 0);
        string warning = inUse > 0 ? "\n\n其中有節點正分配給窗口或全局代理，請先解除分配，否則可能無法刪除。" : "";
        return confirmBulkAction($"刪除 {ids.Length} 個節點？刪除後無法復原。\n\n{list}{warning}", "刪除節點");
    }
    private bool ConfirmRuleDelete(string key)
    {
        string name = ruleItems.FirstOrDefault(r => r.Key == key)?.Name ?? key;
        return confirmBulkAction($"刪除規則「{name}」？\n\n由這條規則代理的窗口會停止使用它的節點（不會關閉程式）；全局代理開啟時會改走全局規則。", "刪除規則");
    }

    // ---- Import dialog: validate in place, keep pasted text, import valid rows ----
    private ImportInspection? ShowImportDialog()
    {
        var dialog = new Window { Owner = this, Title = "匯入節點", Width = 660, Height = 500, MinWidth = 480, MinHeight = 360, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        WindowFit.Attach(dialog);
        var panel = new Grid { Margin = new Thickness(28) };
        panel.RowDefinitions.Add(new() { Height = GridLength.Auto }); panel.RowDefinitions.Add(new()); panel.RowDefinitions.Add(new() { Height = GridLength.Auto }); panel.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 16) };
        header.Children.Add(new TextBlock { Text = "匯入節點", FontSize = 24, FontWeight = FontWeights.SemiBold });
        header.Children.Add(new TextBlock { Text = "每行一個節點，匯入後自動檢測實際 IP。常用格式：\nhost:port:帳號:密碼　·　host:port　·　host/port/帳號/密碼/到期日（yyyy-MM-dd，可省略）　·　socks5://帳號:密碼@host:port　·　CSV",
            TextWrapping = TextWrapping.Wrap, Foreground = (System.Windows.Media.Brush)FindResource("Muted"), FontSize = 12, Margin = new Thickness(0, 8, 0, 0) });
        panel.Children.Add(header);
        var box = new TextBox { AcceptsReturn = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontFamily = new System.Windows.Media.FontFamily("Consolas"), FontSize = 13, Padding = new Thickness(14), Tag = "貼上代理資料…" };
        System.Windows.Automation.AutomationProperties.SetName(box, "代理資料，每行一個節點");
        Grid.SetRow(box, 1); panel.Children.Add(box);
        var feedback = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };
        Grid.SetRow(feedback, 2); panel.Children.Add(feedback);
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        footer.Children.Add(new Button { Content = "取消", IsCancel = true });
        var button = new Button { Content = "匯入節點", Style = (Style)FindResource("PrimaryButton"), IsDefault = true, Margin = new Thickness(0) };
        footer.Children.Add(button); Grid.SetRow(footer, 3); panel.Children.Add(footer); dialog.Content = panel;
        ImportInspection? accepted = null; string? confirmedText = null;
        box.TextChanged += (_, _) => { confirmedText = null; button.Content = "匯入節點"; feedback.Visibility = Visibility.Collapsed; };
        button.Click += (_, _) => {
            var inspection = ProxyImport.Inspect(box.Text);
            if (inspection.Valid.Count == 0) {
                feedback.Text = inspection.InvalidRows.Length == 0 ? "尚未貼上節點資料。" : $"沒有可匯入的節點：第 {RowList(inspection.InvalidRows)} 行格式不正確。";
                feedback.Foreground = System.Windows.Media.Brushes.Firebrick; feedback.Visibility = Visibility.Visible; box.Focus(); return;
            }
            if (inspection.InvalidRows.Length > 0 && confirmedText != box.Text) {
                feedback.Text = $"第 {RowList(inspection.InvalidRows)} 行格式不正確，會略過。再按一次匯入其餘 {inspection.Valid.Count} 個節點，或先修正內容。";
                feedback.Foreground = (System.Windows.Media.Brush)FindResource("Muted"); feedback.Visibility = Visibility.Visible;
                button.Content = $"匯入 {inspection.Valid.Count} 個有效節點"; confirmedText = box.Text; return;
            }
            accepted = inspection; dialog.DialogResult = true;
        };
        dialog.Loaded += (_, _) => box.Focus();
        return dialog.ShowDialog() == true ? accepted : null;
    }
    private static string RowList(int[] rows) => string.Join("、", rows.Take(10)) + (rows.Length > 10 ? $" 等 {rows.Length} 行" : "");

    private async Task ImportInspected(ImportInspection inspection)
    {
        var before = snapshot?.Proxies.Select(p => p.Id).ToHashSet() ?? [];
        var ids = await backend.Import(ProxyImport.ExportForServiceTransfer(inspection.Valid, includeExpiration: true));
        await Refresh(false, skipDiscovery: true);
        probeSchedule.Request(ids); RenderSnapshot(); StartProbeWorker();
        int added = ids.Count(id => !before.Contains(id)), updated = ids.Length - added;
        StatusText.Text = $"已匯入 {added} 個新節點" + (updated > 0 ? $"，更新 {updated} 個既有節點" : "") + (inspection.InvalidRows.Length > 0 ? $"，略過 {inspection.InvalidRows.Length} 行格式錯誤" : "") + "；正在檢測實際 IP。";
    }

    // ---- Process picker: searchable, double-click to add, then assign a node right away ----
    private TargetInstance? PickProcess()
    {
        var dialog = new Window { Owner = this, Title = "加入一般程序", Width = 820, Height = 560, MinWidth = 520, MinHeight = 380, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        WindowFit.Attach(dialog);
        using var query = new CancellationTokenSource();
        var root = new Grid { Margin = new Thickness(18) };
        root.RowDefinitions.Add(new() { Height = GridLength.Auto }); root.RowDefinitions.Add(new() { Height = GridLength.Auto }); root.RowDefinitions.Add(new()); root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        root.Children.Add(new TextBlock { Text = "選取要代理的程式。加入後會接著分配節點；未分配的程序在重新開啟 xa sk5 後不會保留。", TextWrapping = TextWrapping.Wrap, Foreground = (System.Windows.Media.Brush)FindResource("Muted"), FontSize = 12, Margin = new Thickness(0, 0, 0, 10) });
        var search = new TextBox { Tag = "搜尋程式名稱或路徑", Margin = new Thickness(0, 0, 0, 10) }; Grid.SetRow(search, 1); System.Windows.Automation.AutomationProperties.SetName(search, "搜尋程式名稱或路徑"); root.Children.Add(search);
        var grid = new DataGrid { AutoGenerateColumns = false, SelectionMode = DataGridSelectionMode.Single, CanUserSortColumns = true, RowHeight = 44 };
        System.Windows.Automation.AutomationProperties.SetName(grid, "執行中的程式"); var cell = (Style)FindResource("CellText");
        grid.Columns.Add(new DataGridTextColumn { Header = "窗口／程序", Binding = new Binding("Name"), Width = new DataGridLength(1, DataGridLengthUnitType.Star), MinWidth = 140, SortMemberPath = "Name", ElementStyle = cell });
        grid.Columns.Add(new DataGridTextColumn { Header = "路徑", Binding = new Binding("Path"), Width = new DataGridLength(1.6, DataGridLengthUnitType.Star), MinWidth = 180, ElementStyle = cell });
        Grid.SetRow(grid, 2); root.Children.Add(grid);
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        footer.Children.Add(new Button { Content = "取消", IsCancel = true });
        var add = new Button { Content = "加入並分配節點", Style = (Style)FindResource("PrimaryButton"), IsDefault = true, Margin = new Thickness(0), IsEnabled = false };
        footer.Children.Add(add); Grid.SetRow(footer, 3); root.Children.Add(footer); dialog.Content = root;
        ICollectionView? view = null;
        search.TextChanged += (_, _) => view?.Refresh();
        grid.SelectionChanged += (_, _) => add.IsEnabled = grid.SelectedItem is TargetInstance;
        grid.MouseDoubleClick += (_, e) => { if (RowItemAt<TargetInstance>(grid, e) is not null) dialog.DialogResult = true; };
        add.Click += (_, _) => { if (grid.SelectedItem is TargetInstance) dialog.DialogResult = true; };
        dialog.Closed += (_, _) => query.Cancel();
        dialog.Loaded += async (_, _) => {
            dialog.Title = "加入一般程序 · 正在載入…"; search.Focus();
            try {
                var found = await Task.Run(() => ProcessCatalog.List(), query.Token);
                if (query.IsCancellationRequested) return;
                grid.ItemsSource = found.OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
                view = CollectionViewSource.GetDefaultView(grid.ItemsSource);
                view.Filter = item => item is TargetInstance t && (search.Text.Trim().Length == 0 || t.Name.Contains(search.Text.Trim(), StringComparison.OrdinalIgnoreCase) || t.Path.Contains(search.Text.Trim(), StringComparison.OrdinalIgnoreCase));
                dialog.Title = $"加入一般程序（{found.Length} 個）";
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { if (!query.IsCancellationRequested) dialog.Title = "程序載入失敗：" + ex.Message; }
        };
        return dialog.ShowDialog() == true ? grid.SelectedItem as TargetInstance : null;
    }

    private async Task AddProcessAndAssign(TargetInstance target)
    {
        extraTargets.Add(target);
        bool refreshed = false;
        await Run("正在加入程序…", async () => { await Refresh(true); refreshed = true; });
        if (!refreshed) return; // Run already showed why
        WindowFilter.SelectedIndex = 1; SelectWorkspace(0);
        var row = TargetGrid.Items.OfType<TargetRow>().FirstOrDefault(r => r.Target.Key == target.Key);
        if (row is null) { StatusText.Text = "已加入，但程序可能已結束；請重新整理後再分配。"; return; }
        TargetGrid.UnselectAll(); TargetGrid.SelectedItem = row; TargetGrid.ScrollIntoView(row);
        if (RuntimeBind.IsEnabled) BindClick(this, new RoutedEventArgs());
    }
}
