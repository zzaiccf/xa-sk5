using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using WindowSocks.Core;

namespace WindowSocks.Desktop;

public partial class MainWindow
{
    private SandboxLaunchWindow? sandboxLaunchWindow;
    // Batch launches share one remembered interval (edited in 沙盒多開). Bind the toolbar
    // button to SandboxBatchLabel and refresh it when SandboxBatchLabelChanged is raised.
    public static int SandboxLaunchIntervalSeconds => UiPreferences.Current.SandboxLaunchIntervalSeconds;
    public string SandboxBatchLabel => $"批量啟動沙盒（{SandboxLaunchIntervalSeconds} 秒）";
    public event EventHandler? SandboxBatchLabelChanged;
    private async Task OpenSandbox(string initialPath = "")
    {
        int interval = SandboxLaunchIntervalSeconds;
        var dialog = new SandboxWindow(backend, snapshot ?? backend.EditorState, initialPath) { Owner = this };
        dialog.ShowDialog();
        if (interval != SandboxLaunchIntervalSeconds) SandboxBatchLabelChanged?.Invoke(this, EventArgs.Empty);
        await Refresh(false, skipDiscovery: true);
    }
    private async void SandboxClick(object sender, RoutedEventArgs e) => await OpenSandboxGuarded(null);
    // key: an instance whose game is shown first.
    private async Task OpenSandboxGuarded(string? key)
    {
        if (closingService || quitting || ruleDialogOpen) return;
        ruleDialogOpen = true;
        string source = key is null ? "" : snapshot?.SandboxInstances.FirstOrDefault(p => p.TargetKey == key)?.SourceLauncherPath ?? "";
        try { await OpenSandbox(source); } catch (Exception ex) { StatusText.Text = ex.Message; } finally { ruleDialogOpen = false; }
    }
    private void OpenSandboxLaunch(SandboxInstanceProfile[] profiles) {
        if (closingService || quitting) return;
        if (sandboxLaunchWindow is { IsVisible: true, Finished: false }) { sandboxLaunchWindow.Activate(); return; }
        if (profiles.Length == 0) { StatusText.Text = "請先到「沙盒多開」準備遊戲環境。"; return; }
        sandboxLaunchWindow?.Close();
        sandboxLaunchWindow = new SandboxLaunchWindow(backend, profiles, SandboxLaunchIntervalSeconds) { Owner = this };
        sandboxLaunchWindow.Show();
    }
    private async void StartRuleClick(object sender, RoutedEventArgs e) {
        if (SelectedContextBrowsers() is { Length: > 0 } browsers) { await LaunchBrowsers(browsers); return; }
        var profiles = SelectedContextSandboxes();
        if (profiles.Length > 0) OpenSandboxLaunch(profiles);
    }
    private SandboxInstanceProfile[] SelectedContextSandboxes() {
        var profiles = contextRuleKeys.Select(key => snapshot?.SandboxInstances.FirstOrDefault(p => p.TargetKey == key)).ToArray();
        return profiles.Length > 0 && profiles.All(p => p is not null) ? profiles.Select(p => p!).ToArray() : [];
    }
    private void StartAllSandboxesClick(object sender, RoutedEventArgs e) => OpenSandboxLaunch(snapshot?.SandboxInstances.OrderBy(p => p.Name, StringComparer.Ordinal).ToArray() ?? []);
    private async void StopSandboxRuleClick(object sender, RoutedEventArgs e) {
        if (SelectedContextBrowsers() is { Length: > 0 } browsers) { await StopBrowsers(browsers); return; }
        var profiles = SelectedContextSandboxes();
        if (profiles.Length == 0 || backend.SandboxLaunchBusy) return;
        string names = string.Join("、", profiles.Take(5).Select(p => "「" + p.Name + "」")) + (profiles.Length > 5 ? $" 等 {profiles.Length} 個實例" : "");
        if (MessageBox.Show(this, $"將結束{names}內所有遊戲程序，未存檔進度會遺失。確定停止？", "停止實例",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await Run("正在停止選取實例…", async () => { foreach (var profile in profiles) await backend.StopSandbox(profile.Id); await Refresh(false, skipDiscovery: true); });
    }
}
