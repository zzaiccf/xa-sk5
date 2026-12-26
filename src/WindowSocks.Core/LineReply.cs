namespace WindowSocks.Core;

// What a line said when it could not open a connection. The native core marks an RFC 1928 answer in the event's error field.
public static class LineReply
{
    private const uint Mark = 0x50000, TimedOut = 10060;
    public static int? Code(uint error) => (error & 0xFFFFFF00) == Mark ? (int)(error & 0xFF) : null;
    public static string Text(int code) => code switch {
        0 => "線路的回覆格式不正確", 1 => "線路只回報失敗，沒有說明原因", 2 => "線路的規則不允許連到這個位址", 3 => "線路到不了對方的網路", 4 => "線路到不了對方的主機",
        5 => "對方拒絕連線", 6 => "對方沒有在時限內回應", 7 => "線路不支援這種連線", 8 => "線路不支援這種位址", _ => "線路回報其他錯誤"
    } + $"（線路回覆碼 {code:X2}）";
    // From the error of a flow event.
    public static string Reason(uint error) => Code(error) is { } code ? Text(code) : error switch {
        0 => "線路沒有答覆就關閉連線", TimedOut => "線路沒有在時限內答覆", _ => $"和線路的連線中斷（Windows 錯誤 {error}）" };
    // From the result of Core_Connect.
    public static string FromConnect(int result) => result > 0 ? Text(result) : result == -2 ? Reason(TimedOut) : "線路沒有答覆就關閉連線，或不接受帳號密碼";
}
public sealed class SocksConnectException(int result) : IOException("SOCKS5 協商、驗證或目的端連線失敗：" + LineReply.FromConnect(result) + "。")
{
    public string Reason { get; } = LineReply.FromConnect(result);
}
