using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using WindowSocks.Core;

namespace WindowSocks.Desktop;

public partial class MainWindow
{
    private async Task OpenBrowsers(Guid? select = null, Guid[]? selectMany = null)
    {
        if (!backend.Online) {
            MessageBox.Show(this, "瀏覽器多開需要背景服務。請到「設定」啟動背景服務後再試。", "瀏覽器多開", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dialog = new BrowserWindow(backend, snapshot ?? backend.EditorState, select, selectMany) { Owner = this };
        dialog.ShowDialog();
        await Run("", () => Refresh(false, skipDiscovery: true), false);
    }
    private async void BrowserClick(object sender, RoutedEventArgs e) => await OpenBrowsersGuarded(null);
    private async Task OpenBrowsersGuarded(Guid? select, Guid[]? selectMany = null)
    {
        if (closingService || quitting || ruleDialogOpen) return;
        ruleDialogOpen = true;
        try { await OpenBrowsers(select, selectMany); } catch (Exception ex) { StatusText.Text = ex.Message; } finally { ruleDialogOpen = false; }
    }
    private void ArrangeInstancesMenuOpened(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource != ArrangeInstancesMenu) return;
        InstanceWindows.FillArrangeMenu(ArrangeInstancesMenu, () => InstanceWindows.Groups(snapshot), text => StatusText.Text = text);
    }
    private static Guid? BrowserIdFromKey(string? key) =>
        key is not null && key.StartsWith(BrowserInstances.KeyPrefix, StringComparison.Ordinal) && Guid.TryParseExact(key[BrowserInstances.KeyPrefix.Length..], "N", out var id) ? id : null;
    private BrowserInstanceProfile[] SelectedContextBrowsers()
    {
        var profiles = contextRuleKeys.Select(key => snapshot?.BrowserInstances.FirstOrDefault(p => p.TargetKey == key)).ToArray();
        return profiles.Length > 0 && profiles.All(p => p is not null) ? profiles.Select(p => p!).ToArray() : [];
    }
    private async Task LaunchBrowsers(BrowserInstanceProfile[] profiles) => await Run("正在啟動瀏覽器實例…", async () => {
        string note = "";
        foreach (var profile in profiles) note = await backend.LaunchBrowser(profile.Id, new Progress<string>(text => StatusText.Text = text));
        await Refresh(false, skipDiscovery: true);
        StatusText.Text = profiles.Length == 1 ? $"已啟動「{profiles[0].Name}」。{note}" : $"已啟動 {profiles.Length} 個瀏覽器實例。";
    });
    private async Task StopBrowsers(BrowserInstanceProfile[] profiles)
    {
        string names = string.Join("、", profiles.Take(5).Select(p => "「" + p.Name + "」")) + (profiles.Length > 5 ? $" 等 {profiles.Length} 個實例" : "");
        if (MessageBox.Show(this, $"關閉{names}的所有視窗？未儲存的網頁內容可能遺失。", "關閉瀏覽器實例", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await Run("正在關閉瀏覽器實例…", async () => { foreach (var profile in profiles) await backend.StopBrowser(profile.Id); await Refresh(false, skipDiscovery: true); });
    }
}
