namespace WindowSocks.Core;

// Remaining lists programs that may still connect directly; Note explains what the list
// cannot cover (for example when the service gave no inventory at all).
public sealed record ForceStopReport(ProcessCloseOutcome[] Outcomes, string[] Remaining)
{
    public const int ListLimit = 10;
    public string Note { get; init; } = "";
    public int Failed => Outcomes.Count(p => p.State is not ("closed" or "exited"));

    // Short confirmation text: a plain summary and at most ListLimit names, so the dialog
    // buttons stay on screen. Detail carries the complete list for the log.
    public string Warning
    {
        get {
            var lines = new List<string> {
                "強制停止會失去代理保護。",
                $"已嘗試關閉 {Outcomes.Length} 個沙盒程序（失敗 {Failed}）；仍有 {Remaining.Length} 個程式可能直接連網。"
            };
            lines.AddRange(Remaining.Take(ListLimit).Select(name => "· " + name));
            if (Remaining.Length > ListLimit) lines.Add($"…另 {Remaining.Length - ListLimit} 個");
            if (Note.Length > 0) lines.Add(Note);
            lines.Add("完整清單已寫入紀錄。確定強制停止背景服務？");
            return string.Join("\n", lines);
        }
    }

    public string Detail =>
        $"強制停止清單：已嘗試關閉 {Outcomes.Length} 個沙盒程序（失敗 {Failed}）。\n" +
        string.Join("\n", Outcomes.Select(p => $"PID {p.Identity.Pid}：{p.State} · {p.Message}")) +
        $"\n仍可能直接連網的程式（{Remaining.Length}，以最後已知的 PID 列出，可能已結束或被重用）：\n" +
        string.Join("\n", Remaining) + (Note.Length > 0 ? "\n" + Note : "") +
        "\n背景服務沒有回應，清單可能不完整，之後產生的子程序也可能未列出。";
}

public static class ForceServiceStop
{
    public static Task<Snapshot?> TrySnapshotAsync() => TrySnapshotAsync(WindowsProxyService.Running,
        token => PipeTransport.CallAsync<Snapshot>(Command.Create("snapshot", new { }), token));

    internal static async Task<Snapshot?> TrySnapshotAsync(Func<bool> isRunning, Func<CancellationToken, Task<Snapshot>> read)
    {
        if (!isRunning()) return null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { return await read(timeout.Token); }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or InvalidOperationException) { return null; }
    }
    // Called only after the user selects the explicit force-stop option. A second
    // confirmation covers incomplete inventory and failures before SCM is touched.
    public static async Task ExecuteAsync(Snapshot? snapshot, string ownerSid,
        Func<ForceStopReport, Task<bool>> confirm,
        Func<ProcessIdentity[], string, Task<ProcessCloseOutcome[]>>? terminate = null,
        Func<Task>? stop = null)
    {
        var identities = snapshot?.Bindings.Where(b => b.Kind == "Sandbox").SelectMany(b => b.Processes.Concat(b.Descendants))
            .Where(p => p.Pid > 4 && p.CreatedFileTime > 0).Distinct().ToArray() ?? [];
        var outcomes = await (terminate ?? ManagedProcessTerminator.CloseAsync)(identities, ownerSid);
        var closed = outcomes.Where(p => p.State is "closed" or "exited").Select(p => p.Identity).ToHashSet();
        var remaining = snapshot?.Bindings.SelectMany(b => b.Processes.Concat(b.Descendants)
            .Where(p => !closed.Contains(p)).Select(p => $"{b.Name}（PID {p.Pid}）")).Distinct().ToArray() ?? [];
        string note = snapshot is null ? "無法取得服務清單，仍在執行的程式未知。" : "全局代理涵蓋的程式與之後新開的程式無法完整列出。";
        if (!await confirm(new(outcomes, remaining) { Note = note })) throw new OperationCanceledException("已取消強制停止，背景服務保持執行。");
        await (stop ?? StopScmAsync)();
    }
    private static async Task StopScmAsync()
    {
        WindowsProxyService.RequestStop();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { while (WindowsProxyService.Running()) await Task.Delay(150, timeout.Token); }
        catch (OperationCanceledException) { throw new IOException("背景服務在 30 秒內仍未停止；沒有覆寫任何程式檔案，請稍後再試。"); }
    }
}
