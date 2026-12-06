using System;
namespace WindowSocks.Desktop;

// Shared user-facing wording. Glossary (keep every window consistent):
//   節點 = one SOCKS5 proxy entry (never 線路／IP 節點／代理線路 for the entry itself)
//   窗口 = a managed program window or target (never 視窗／目標 in UI text)
//   實例 = an emulator, sandbox or VM instance (only for those)
//   實際 IP = exit IP seen by the internet; 連入 IP = proxy entry host
public static class UiText
{
    public const string RepairPath = "「設定 → 代理元件 → 安裝／修復」";

    public static string ServiceVersionRequired(string feature, Version required, string? current)
    {
        string now = string.IsNullOrWhiteSpace(current) ? "未連線" : current.Split(' ')[0];
        return $"{feature}需要背景服務 {required} 以上（目前 {now}）。請到{RepairPath}更新。";
    }

    public static string ServiceUpdateRequired(string feature) =>
        $"{feature}需要較新的背景服務。請到{RepairPath}更新，現有設定會保留。";

    public const string BusyClosing = "設定進行中，完成後才能關閉。";
}
