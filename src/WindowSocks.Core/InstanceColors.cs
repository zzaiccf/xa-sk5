namespace WindowSocks.Core;

// Fixed identification colours for multi-instance windows (sandbox and browser instances).
// An instance keeps its colour index once assigned; older instances without one get the
// first free colour in name order.
public static class InstanceColors
{
    public static readonly string[] Palette = ["#E5484D", "#3E63DD", "#30A46C", "#F76B15", "#8E4EC6", "#12A594", "#D6409F", "#D4A017", "#0090FF", "#8D6E63"];
    public static readonly string[] Names = ["紅", "藍", "綠", "橘", "紫", "青", "粉", "金", "天藍", "棕"];
    public static string Hex(int index) => Palette[((index % Palette.Length) + Palette.Length) % Palette.Length];
    public static string Name(int index) => Names[((index % Names.Length) + Names.Length) % Names.Length];
    public static bool Valid(int index) => index is >= -1 && index < Palette.Length;

    public static int Next(IEnumerable<int> used)
    {
        var taken = used.Where(i => i >= 0).ToHashSet();
        for (int i = 0; i < Palette.Length; i++) if (!taken.Contains(i)) return i;
        return taken.Count % Palette.Length;
    }
    // Colour index per instance: the stored one, otherwise the next free one in name order.
    public static Dictionary<Guid, int> Resolve(IEnumerable<(Guid Id, string Name, int Stored)> instances)
    {
        var list = instances.ToArray();
        var result = list.Where(i => i.Stored >= 0).ToDictionary(i => i.Id, i => i.Stored % Palette.Length);
        foreach (var item in list.Where(i => i.Stored < 0).OrderBy(i => i.Name, StringComparer.CurrentCulture).ThenBy(i => i.Id)) {
            int index = Next(result.Values); result[item.Id] = index;
        }
        return result;
    }
    public static Dictionary<Guid, int> ForSandboxes(IEnumerable<SandboxInstanceProfile> profiles) => Resolve(profiles.Select(p => (p.Id, p.Name, p.ColorIndex)));
    public static Dictionary<Guid, int> ForBrowsers(IEnumerable<BrowserInstanceProfile> profiles) => Resolve(profiles.Select(p => (p.Id, p.Name, p.ColorIndex)));

    // COLORREF (0x00BBGGRR) for DWM window attributes.
    public static uint ColorRef(string hex)
    {
        uint rgb = Convert.ToUInt32(hex.TrimStart('#'), 16);
        return ((rgb & 0xFF) << 16) | (rgb & 0xFF00) | ((rgb >> 16) & 0xFF);
    }
    // Readable caption text on the colour.
    public static bool PrefersDarkText(string hex)
    {
        uint rgb = Convert.ToUInt32(hex.TrimStart('#'), 16);
        double r = (rgb >> 16 & 0xFF) / 255d, g = (rgb >> 8 & 0xFF) / 255d, b = (rgb & 0xFF) / 255d;
        return 0.2126 * r + 0.7152 * g + 0.0722 * b > 0.6;
    }
}
