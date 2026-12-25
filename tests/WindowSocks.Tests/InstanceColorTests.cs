using WindowSocks.Core;
using Xunit;

namespace WindowSocks.Tests;

public sealed class InstanceColorTests : IDisposable
{
    private readonly string drafts = Path.Combine(Path.GetTempPath(), "WindowSocksTests", Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(drafts, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    [Fact] public void NextPicksFirstFreeColourAndWrapsWhenFull()
    {
        Assert.Equal(0, InstanceColors.Next([]));
        Assert.Equal(2, InstanceColors.Next([0, 1, 3, -1]));
        Assert.InRange(InstanceColors.Next(Enumerable.Range(0, InstanceColors.Palette.Length)), 0, InstanceColors.Palette.Length - 1);
    }
    [Fact] public void ResolveKeepsStoredColoursAndFillsOthersInNameOrder()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid();
        var colors = InstanceColors.Resolve([(c, "遊戲 C", -1), (a, "遊戲 A", 0), (b, "遊戲 B", -1)]);
        Assert.Equal(0, colors[a]); Assert.Equal(1, colors[b]); Assert.Equal(2, colors[c]);
    }
    [Fact] public void ColourRefSwapsToBgrAndTextContrastFollowsLuminance()
    {
        Assert.Equal(0x004D48E5u, InstanceColors.ColorRef("#E5484D"));
        Assert.True(InstanceColors.PrefersDarkText("#FFFFFF"));
        Assert.False(InstanceColors.PrefersDarkText("#3E63DD"));
    }
    [Fact] public void NewSandboxInstancesGetDistinctColoursAcrossGamesAndKeepThemOnResume()
    {
        var otherGame = SandboxPreparation.Resume(@"C:\OtherGame\Launcher.exe", [Guid.NewGuid(), Guid.NewGuid()], [], drafts);
        Assert.Equal([0, 1], otherGame.Select(p => p.ColorIndex));
        var lines = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        var first = SandboxPreparation.ResumeNetwork(@"C:\SyntheticGame\Launcher.exe", lines.Select(id => new SandboxNetworkChoice(id)).ToArray(), [], drafts, otherGame);
        Assert.Equal([2, 3, 4], first.Select(p => p.ColorIndex));
        var again = SandboxPreparation.ResumeNetwork(@"C:\SyntheticGame\Launcher.exe", lines.Select(id => new SandboxNetworkChoice(id)).ToArray(), first, drafts, otherGame.Concat(first));
        Assert.Equal(first.Select(p => p.ColorIndex), again.Select(p => p.ColorIndex));
        Assert.Equal("#4D48E5", InstanceColors.Sandboxie(Array.IndexOf(InstanceColors.Palette, "#E5484D"))); // Sandboxie reads #BBGGRR
        Assert.Equal(InstanceColors.Sandboxie(2) + ",on,3", SandboxCompatibility.Settings(first[0])["BorderColor"][0]);
    }
    [Fact] public void RuleListCarriesInstanceColours()
    {
        var proxy = new ProxyProfile { Id = Guid.NewGuid(), Name = "N1", Host = "127.0.0.1", Port = 1080 };
        var sandbox = SandboxInstances.Create("遊戲 A", @"C:\SyntheticGame\Launcher.exe", proxy.Id) with { ColorIndex = 3 };
        var state = new Snapshot([proxy], [], [], [], [], new(true, true, true, true, "0.1.40", "", [])) { SandboxInstances = [sandbox] };
        var row = ProxyRules.List(state).Single(r => r.Key == sandbox.TargetKey);
        Assert.Equal(InstanceColors.Hex(3), row.Color);
    }

    [Fact] public void GridKeepsWindowsUsableAndCoversTheWorkArea()
    {
        var area = new LayoutRect(0, 0, 2560, 1400);
        Assert.Equal((1, 1), WindowGrid.Shape(1, area.Width, area.Height));
        Assert.Equal((2, 1), WindowGrid.Shape(2, area.Width, area.Height));
        Assert.Equal((2, 2), WindowGrid.Shape(4, area.Width, area.Height));
        var cells = WindowGrid.Cells(6, area);
        Assert.Equal(6, cells.Length);
        Assert.Equal(area.Width, cells.Where(c => c.Y == 0).Sum(c => c.Width));
        Assert.All(cells, c => Assert.True(c.X >= 0 && c.Y >= 0 && c.X + c.Width <= area.Width && c.Y + c.Height <= area.Height));
        Assert.Equal(6, cells.Distinct().Count());
    }
    [Fact] public void SpreadSplitsByMonitorSizeAndPlacesEveryWindow()
    {
        LayoutRect big = new(0, 0, 2560, 1400), small = new(2560, 0, 1280, 700);
        Assert.Equal([8, 2], WindowGrid.Split(10, [big, small]));
        var plan = WindowGrid.Plan(5, [big, small], -1);
        Assert.Equal(5, plan.Length);
        Assert.Contains(plan, c => c.X >= 2560);
        Assert.All(WindowGrid.Plan(3, [big, small], 1), c => Assert.True(c.X >= 2560));
        Assert.Empty(WindowGrid.Plan(0, [big], 0));
    }
}

public sealed class StartPageTests
{
    [Fact] public void DefaultsOpenOnlyTheIpLookupPage()
    {
        Assert.Equal(["https://www.whatismyip.com.tw/tw/"], StartPages.Opened(StartPages.Defaults()));
        Assert.Equal(["https://ip.me/", "https://a.example/"], StartPages.WithBackup([StartPages.IpPage, "https://a.example/"]));
        Assert.Empty(StartPages.Opened(null));
    }
    [Fact] public void ListsSavedByOlderVersionsGetTheClearerIpPageInTheSamePlace()
    {
        BrowserStartPage other = new("https://example.com/", true), former = new("https://ipinfo.io/", true), current = new(StartPages.IpPage, true);
        Assert.Equal([other, current], StartPages.Upgrade([other, former]));
        Assert.Equal([current with { Enabled = false }], StartPages.Upgrade([former with { Enabled = false }])); // unticked stays unticked
        Assert.Equal([former, current], StartPages.Upgrade([former, current]));
        Assert.Empty(StartPages.Upgrade(null));
    }
    [Fact] public void AddressesAreNormalisedAndUnsafeOnesRejected()
    {
        Assert.Equal("https://ipinfo.io/", StartPages.Normalize("ipinfo.io"));
        Assert.Equal("http://example.com/a?b=%22c%22", StartPages.Normalize("http://example.com/a?b=\"c\""));
        foreach (var bad in new[] { "", "javascript:alert(1)", "file:///C:/x", "https://user:pw@example.com/", "--disable-web-security", "https://a b.com" })
            Assert.Throws<InvalidOperationException>(() => StartPages.Normalize(bad));
    }
    [Fact] public void TickedPagesOpenInOrderAfterTheSwitches()
    {
        var pages = new[] { new BrowserStartPage("https://b.example/", true), new BrowserStartPage("https://skip.example/", false), new BrowserStartPage("a.example", true), new BrowserStartPage("not a url", true) };
        string[] opened = StartPages.Opened(pages);
        Assert.Equal(["https://b.example/", "https://a.example/"], opened);
        string args = BrowserInstances.LaunchArguments(Guid.NewGuid(), opened);
        Assert.EndsWith("--no-default-browser-check \"https://b.example/\" \"https://a.example/\"", args);
    }
}
