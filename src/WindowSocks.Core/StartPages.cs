namespace WindowSocks.Core;

// A web page a browser instance opens when xa sk5 starts it; ticked pages open in list order (first = first tab).
public sealed record BrowserStartPage(string Url, bool Enabled);

public static class StartPages
{
    public const int Max = 10;
    // Default: a page that shows the visitor's IP at the top, so the instance shows its exit IP right away.
    public const string IpPage = "https://www.whatismyip.com.tw/tw/";
    // Opened instead when the instance's node cannot reach IpPage (the site turns some addresses away).
    public const string BackupIpPage = "https://ip.me/";
    // Up to 0.1.49; it buries the address in a long page.
    private const string FormerIpPage = "https://ipinfo.io/";
    public const int Revision = 1;
    // Lists saved by older versions get the new IP page in place of the former one, ticked or not as it was.
    public static List<BrowserStartPage> Upgrade(IEnumerable<BrowserStartPage>? pages)
    {
        var list = (pages ?? []).ToList();
        return list.Any(p => p.Url == IpPage) ? list : list.Select(p => p.Url == FormerIpPage ? p with { Url = IpPage } : p).ToList();
    }
    public static string[] WithBackup(string[] opened) => opened.Select(url => url == IpPage ? BackupIpPage : url).Distinct(StringComparer.Ordinal).ToArray();
    public static List<BrowserStartPage> Defaults() => [new(IpPage, true), new("https://browserleaks.com/ip", false), new("https://www.google.com/", false)];

    // Only http(s) addresses, in canonical escaped form so they pass safely on the browser command line.
    public static string Normalize(string text)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0 || text.Any(char.IsWhiteSpace) || text.StartsWith('-')) throw new InvalidOperationException("請輸入網址，例如 whatismyip.com.tw。");
        if (!text.Contains("://", StringComparison.Ordinal)) text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0 || uri.UserInfo.Length > 0)
            throw new InvalidOperationException("只能使用 http 或 https 網址，例如 whatismyip.com.tw。");
        return uri.AbsoluteUri;
    }
    public static string[] Opened(IEnumerable<BrowserStartPage>? pages) =>
        (pages ?? []).Where(p => p.Enabled).Select(p => { try { return Normalize(p.Url); } catch (InvalidOperationException) { return null; } })
            .OfType<string>().Distinct(StringComparer.Ordinal).Take(Max).ToArray();
}
