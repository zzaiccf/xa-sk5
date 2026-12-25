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
        // With more instances than colours, the colour seen least so far.
        var times = new int[Palette.Length];
        foreach (int i in used) if (i >= 0) times[i % Palette.Length]++;
        return Array.IndexOf(times, times.Min());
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
    // Sandbox and browser instances share one palette: their windows stand side by side on the same screen.
    public static Dictionary<Guid, int> For(IEnumerable<SandboxInstanceProfile> sandboxes, IEnumerable<BrowserInstanceProfile> browsers) =>
        Resolve(sandboxes.Select(p => (p.Id, p.Name, p.ColorIndex)).Concat(browsers.Select(p => (p.Id, p.Name, p.ColorIndex))));
    // Versions up to 0.1.49 counted the two kinds separately, so both began with red. Browsers move to a free colour while
    // there is one; sandboxes keep theirs, because Sandboxie draws its own border with it.
    public static Dictionary<Guid, int> Separate(IEnumerable<SandboxInstanceProfile> sandboxes, IEnumerable<BrowserInstanceProfile> browsers)
    {
        var list = browsers.OrderBy(p => p.Name, StringComparer.CurrentCulture).ThenBy(p => p.Id).ToArray(); var result = For(sandboxes, list);
        foreach (var p in list) {
            var others = result.Where(r => r.Key != p.Id).Select(r => r.Value).ToArray();
            if (others.Contains(result[p.Id]) && Next(others) is var free && !others.Contains(free)) result[p.Id] = free;
        }
        return result;
    }

    // COLORREF (0x00BBGGRR) for DWM window attributes.
    public static uint ColorRef(string hex)
    {
        uint rgb = Convert.ToUInt32(hex.TrimStart('#'), 16);
        return ((rgb & 0xFF) << 16) | (rgb & 0xFF00) | ((rgb >> 16) & 0xFF);
    }
    // Sandboxie writes its border colour the other way round: #BBGGRR.
    public static string Sandboxie(int index) => "#" + ColorRef(Hex(index)).ToString("X6");
    // Readable caption text on the colour.
    public static bool PrefersDarkText(string hex)
    {
        uint rgb = Convert.ToUInt32(hex.TrimStart('#'), 16);
        double r = (rgb >> 16 & 0xFF) / 255d, g = (rgb >> 8 & 0xFF) / 255d, b = (rgb & 0xFF) / 255d;
        return 0.2126 * r + 0.7152 * g + 0.0722 * b > 0.6;
    }
}
