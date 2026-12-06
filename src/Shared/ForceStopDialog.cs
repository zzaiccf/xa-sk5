using System.Security.Principal;
using WindowSocks.Core;

namespace WindowSocks.Recovery;

internal static class ForceStopDialog
{
    // Elevated setup/update workers have no visible window of their own. They set these so the
    // wizard or updater can tell the user why progress paused, and so the full inventory reaches
    // the existing install/update log instead of the dialog.
    public static Action<string>? StatusSink { get; set; }
    public static Action<string>? LogSink { get; set; }
    public const string PromptStatus = "請在彈出視窗確認是否強制停止";

    public static void Stop() => Task.Run(() => StopAsync()).GetAwaiter().GetResult();
    public static async Task StopAsync(Action<string>? status = null, Action<string>? log = null)
    {
        status ??= StatusSink; log ??= LogSink;
        var snapshot = await ForceServiceStop.TrySnapshotAsync();
        await WindowsProxyService.StopGracefullyAsync(explicitRecovery: async error => {
            Safe(log, "一般停止未完成：" + error.Message);
            Safe(status, PromptStatus);
            if (Ask("背景服務沒有在時限內停止（" + error.Message + "）。\n\n強制停止會先關閉本程式管理的沙盒程序，再列出仍可能直接連網的程式讓你確認。是否繼續？",
                "強制停止（會失去保護）") != DialogResult.Yes) {
                Safe(log, "已取消強制停止。");
                throw new OperationCanceledException("已取消強制停止。");
            }
            string ownerFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "WindowSocks", "owner.sid");
            string ownerSid = File.Exists(ownerFile) ? File.ReadAllText(ownerFile).Trim() : WindowsIdentity.GetCurrent().User!.Value;
            await ForceServiceStop.ExecuteAsync(snapshot, ownerSid, report => {
                Safe(log, report.Detail);
                Safe(status, PromptStatus);
                bool confirmed = Ask(report.Warning, "確認強制停止（會失去保護）") == DialogResult.Yes;
                Safe(log, confirmed ? "已確認強制停止背景服務。" : "已取消強制停止，背景服務保持執行。");
                return Task.FromResult(confirmed);
            }, terminate: (ids, sid) => Task.Run(() => ManagedProcessTerminator.CloseAsync(ids, sid)));
        });
    }
    // The callers run in hidden or elevated workers, so an ownerless box could open behind the
    // wizard. DefaultDesktopOnly shows it on the active desktop in front of other windows.
    private static DialogResult Ask(string text, string caption) =>
        MessageBox.Show(text, caption, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2, MessageBoxOptions.DefaultDesktopOnly);
    private static void Safe(Action<string>? sink, string message)
    {
        if (sink is null) return;
        try { sink(message); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException) { }
    }
}
