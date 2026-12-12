namespace WindowSocks.Core;

// A web page a browser instance opens when xa sk5 starts it; ticked pages open in list order (first = first tab).
public sealed record BrowserStartPage(string Url, bool Enabled);

public static class StartPages
{
    public const int Max = 10;
    // Default: an IP lookup page ticked, so the instance shows its exit IP right away.
    public static List<BrowserStartPage> Defaults() => [new("https://ipinfo.io/", true), new("https://browserleaks.com/ip", false), new("https://www.google.com/", false)];

    // Only http(s) addresses, in canonical escaped form so they pass safely on the browser command line.
    public static string Normalize(string text)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0 || text.Any(char.IsWhiteSpace) || text.StartsWith('-')) throw new InvalidOperationException("請輸入網址，例如 ipinfo.io。");
        if (!text.Contains("://", StringComparison.Ordinal)) text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0 || uri.UserInfo.Length > 0)
            throw new InvalidOperationException("只能使用 http 或 https 網址，例如 ipinfo.io。");
        return uri.AbsoluteUri;
    }
    public static string[] Opened(IEnumerable<BrowserStartPage>? pages) =>
        (pages ?? []).Where(p => p.Enabled).Select(p => { try { return Normalize(p.Url); } catch (InvalidOperationException) { return null; } })
            .OfType<string>().Distinct(StringComparer.Ordinal).Take(Max).ToArray();
}
