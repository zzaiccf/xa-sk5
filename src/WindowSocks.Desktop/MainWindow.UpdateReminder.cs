using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using WindowSocks.Core;

namespace WindowSocks.Desktop;

// Whenever the user opens xa sk5, ask whether to install a newer release. Nothing is downloaded until
// the user opens the update window and presses 升級 there.
public partial class MainWindow
{
    private enum ReminderChoice { Later, Update, Skip }
    private AppRelease? pendingRecommendation;
    private bool updateWindowOpen, recommendationShowing, lookingForUpdate, wasOpen;
    private string? askedVersion;
    private DateTimeOffset lastUpdateLook = DateTimeOffset.MinValue, lastUpdateQuestion = DateTimeOffset.MinValue;
    private string updateReminderFile = UpdateReminder.StateFile;
    // Where a newer release is looked up; null in previews and UI checks, which never go online.
    private Func<TimeSpan[], CancellationToken, Task<AppRelease?>>? findRelease;

    private static async Task<AppRelease?> FindRelease(TimeSpan[] delays, CancellationToken ct)
    {
        var source = ReleaseClient.SourceUri(UpdateReminder.ReadSource(UpdatePaths.Preferences, AppContext.BaseDirectory));
        using var client = new ReleaseClient();
        return await UpdateReminder.CheckAsync(client, source, Task.Delay, ct, delays);
    }

    // The window came back from the tray or the taskbar, by whatever way it was opened.
    private void NoteWindowOpened()
    {
        bool open = IsVisible && WindowState != WindowState.Minimized, opened = open && !wasOpen;
        wasOpen = open;
        if (opened && IsLoaded && lastUpdateLook != DateTimeOffset.MinValue && DateTimeOffset.UtcNow - lastUpdateLook >= UpdateReminder.LookAgain) _ = RecommendUpdate([TimeSpan.Zero]);
    }

    private async Task RecommendUpdate(TimeSpan[] delays)
    {
        if (findRelease is null || lookingForUpdate) return;
        lookingForUpdate = true;
        try {
            var release = await findRelease(delays, lifetime.Token);
            lastUpdateLook = DateTimeOffset.UtcNow;
            if (release is null || quitting || closingService || updateWindowOpen || !UpdateReminder.ShouldRecommend(release, AppReleasePackage.CurrentVersion, UpdateReminder.Read(updateReminderFile))) return;
            if (release.Version == askedVersion && lastUpdateLook - lastUpdateQuestion < UpdateReminder.AskAgain) return;
            pendingRecommendation = release;
            if (IsVisible && WindowState != WindowState.Minimized && IsActive) _ = Dispatcher.BeginInvoke(new Action(ShowPendingRecommendation)); // never from inside the window's own opening
            else {
                // Do not pull a background window to the front; the prompt waits until the user opens xa sk5.
                string title = "xa sk5 有新版本 " + release.Version, message = "打開 xa sk5 視窗即可查看更新內容並升級。";
                if (backgroundNotification is not null) backgroundNotification(title, message, 8000);
                else if (integrateShell) tray.ShowBalloonTip(8000, title, message, System.Windows.Forms.ToolTipIcon.Info);
            }
        } catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or InvalidDataException or OperationCanceledException or ObjectDisposedException) { }
        finally { lookingForUpdate = false; }
    }

    private void ShowPendingRecommendation()
    {
        if (pendingRecommendation is not { } release || recommendationShowing || updateWindowOpen || quitting || closingService) return;
        pendingRecommendation = null; recommendationShowing = true; askedVersion = release.Version;
        try {
            switch (AskToUpdate(release)) {
                case ReminderChoice.Update: OpenUpdateWindow(); break;
                case ReminderChoice.Skip:
                    try { UpdateReminder.Skip(updateReminderFile, release.Version); StatusText.Text = $"已略過 {release.Version}；之後有更新的版本時會再提醒。"; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { StatusText.Text = "無法記錄略過的版本：" + ex.Message; }
                    break;
                default: StatusText.Text = $"有新版本 {release.Version}，可在「設定 › 軟體更新」升級；下次打開 xa sk5 時會再詢問。"; break;
            }
        } finally { recommendationShowing = false; lastUpdateQuestion = DateTimeOffset.UtcNow; }
    }

    private ReminderChoice AskToUpdate(AppRelease release)
    {
        var choice = ReminderChoice.Later;
        var dialog = new Window {
            Owner = this, Title = "xa sk5 有新版本", Width = 520, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false
        };
        WindowFit.Attach(dialog);
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock { Text = $"有新版本 {release.Version}，要現在更新嗎？", Style = (Style)FindResource("SectionTitle") });
        panel.Children.Add(new TextBlock {
            Text = $"目前使用 {AppReleasePackage.CurrentVersion}，發布時間 {release.PublishedAt.ToLocalTime():yyyy-MM-dd HH:mm}。建議更新以取得最新修正。",
            Foreground = (System.Windows.Media.Brush)FindResource("Muted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 12)
        });
        panel.Children.Add(new TextBlock { Text = "更新內容", Style = (Style)FindResource("FieldLabel") });
        panel.Children.Add(new TextBox {
            Text = UpdateReminder.Notes(release.Notes), IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 220,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalContentAlignment = VerticalAlignment.Top
        });
        panel.Children.Add(new TextBlock {
            Text = "升級時會中斷代理並重新開啟 xa sk5，正在玩遊戲請先選「下次再說」。代理帳密、到期日與各項配置都會保留。",
            Foreground = (System.Windows.Media.Brush)FindResource("Muted"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 18)
        });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        Button Add(string text, string style, ReminderChoice result, bool primary = false)
        {
            var button = new Button { Content = text, Style = (Style)FindResource(style), IsDefault = primary, IsCancel = result == ReminderChoice.Later };
            button.Click += (_, _) => { choice = result; dialog.Close(); };
            buttons.Children.Add(button); return button;
        }
        Add("略過這個版本", "QuietButton", ReminderChoice.Skip);
        Add("下次再說", "QuietButton", ReminderChoice.Later);
        Add("查看並升級", "PrimaryButton", ReminderChoice.Update, primary: true).Margin = new Thickness(0);
        panel.Children.Add(buttons);
        dialog.Content = panel;
        dialog.ShowDialog();
        return choice;
    }

    private void OpenUpdateWindow()
    {
        if (updateWindowOpen) return;
        pendingRecommendation = null; updateWindowOpen = true;
        try {
            var dialog = new UpdateWindow { Owner = this };
            dialog.ShowDialog();
            if (dialog.ReadyToExit) { quitting = true; Close(); }
        } finally { updateWindowOpen = false; }
    }
}
