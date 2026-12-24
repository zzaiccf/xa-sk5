using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using WindowSocks.Core;
using WindowSocks.Desktop;
using Xunit;

public sealed class UiExperienceTests
{
    [Fact]
    public void ImportInspectionKeepsValidRowsAndReportsEveryInvalidRow()
    {
        var inspection = ProxyImport.Inspect("1.2.3.4:1080:u:p\nbroken line\n5.6.7.8:1080\nhost:notaport\n# comment\n9.9.9.9/1080/a/b/2027-01-31");
        Assert.Equal(3, inspection.Valid.Count);
        Assert.Equal(new[] { 2, 4 }, inspection.InvalidRows);
        Assert.Equal(new DateOnly(2027, 1, 31), inspection.Valid.Single(p => p.Host == "9.9.9.9").ExpiresOn);
    }

    [Fact]
    public void ImportInspectionSurvivesAPasswordWithAnUnbalancedQuote()
    {
        var inspection = ProxyImport.Inspect("1.2.3.4:1080:user:pa\"ss\n5.6.7.8:1080");
        Assert.Equal(2, inspection.Valid.Count);
        Assert.Equal("pa\"ss", inspection.Valid[0].Password);
        Assert.Empty(inspection.InvalidRows);
    }

    [Fact]
    public void ParseStillRejectsTheWholeTextAtTheFirstInvalidRow()
    {
        var error = Assert.Throws<FormatException>(() => ProxyImport.Parse("1.2.3.4:1080\nbad\nworse"));
        Assert.Contains("第 2 筆", error.Message);
        Assert.Throws<FormatException>(() => ProxyImport.Parse("\n# only comments\n"));
    }

    [Fact]
    public void InspectedValidRowsRoundTripThroughServiceTransferText()
    {
        var inspection = ProxyImport.Inspect("socks5://user:pa%3Ass@proxy.example:1080\nnope");
        var again = ProxyImport.Parse(ProxyImport.ExportForServiceTransfer(inspection.Valid, includeExpiration: true));
        var p = Assert.Single(again);
        Assert.Equal(("proxy.example", 1080, "user", "pa:ss"), (p.Host, p.Port, p.Username, p.Password));
    }

    [Fact]
    public void PausedAutomaticChecksSurviveABackendReconnect()
    {
        var schedule = new AutomaticProbeSchedule(); var id = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
        schedule.Synchronize("service", [id], now);
        schedule.Stop();
        schedule.Synchronize("local", [id], now);
        Assert.True(schedule.Paused);
        Assert.False(schedule.TryStart(out _));
        schedule.Synchronize("service", [id], now);
        Assert.True(schedule.Paused);
    }

    private sealed record Row(string Key, string Text);

    [Fact]
    public void RowSyncKeepsUnchangedInstancesAndOnlyReplacesChangedRows()
    {
        var a = new Row("a", "1"); var b = new Row("b", "1"); var c = new Row("c", "1");
        var items = new ObservableCollection<Row> { a, b, c };
        int resets = 0, replaces = 0;
        items.CollectionChanged += (_, e) => {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) resets++;
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Replace) replaces++;
        };
        var b2 = new Row("b", "2"); var d = new Row("d", "1");
        RowSync.Sync(items, new[] { new Row("c", "1"), b2, d }, r => r.Key, r => r.Text);
        Assert.Equal(new[] { "c", "b", "d" }, items.Select(r => r.Key));
        Assert.Same(c, items[0]);
        Assert.Same(b2, items[1]);
        Assert.Equal(0, resets);
        Assert.Equal(1, replaces);
        RowSync.Sync(items, Array.Empty<Row>(), r => r.Key, r => r.Text);
        Assert.Empty(items);
    }

    [Fact]
    public void UiPreferencesRoundTripAndClampTheLaunchInterval()
    {
        string folder = Path.Combine(Path.GetTempPath(), "xa-sk5-ui-" + Guid.NewGuid().ToString("N"));
        string original = UiPreferences.FilePath;
        try {
            UiPreferences.FilePath = Path.Combine(folder, "ui-preferences.json"); UiPreferences.Reset();
            var prefs = UiPreferences.Current;
            Assert.Equal(10, prefs.SandboxLaunchIntervalSeconds);
            Assert.True(prefs.NotifyProblems);
            prefs.CloseToTray = true; prefs.LastPage = 2; prefs.SandboxLaunchIntervalSeconds = 9999; prefs.Save();
            UiPreferences.Reset();
            var loaded = UiPreferences.Current;
            Assert.True(loaded.CloseToTray);
            Assert.Equal(2, loaded.LastPage);
            Assert.Equal(UiPreferences.MaxLaunchInterval, loaded.SandboxLaunchIntervalSeconds);
            // The former IP page is replaced once; adding it back afterwards is the user's choice.
            Assert.Equal(StartPages.Revision, loaded.StartPagesRevision);
            File.WriteAllText(UiPreferences.FilePath, "{\"browserStartPages\":[{\"url\":\"https://ipinfo.io/\",\"enabled\":true}]}");
            UiPreferences.Reset();
            Assert.Equal([StartPages.IpPage], StartPages.Opened(UiPreferences.Current.BrowserStartPages));
            UiPreferences.Current.BrowserStartPages = [new("https://ipinfo.io/", true)]; UiPreferences.Current.Save(); UiPreferences.Reset();
            Assert.Equal(["https://ipinfo.io/"], StartPages.Opened(UiPreferences.Current.BrowserStartPages));
            File.WriteAllText(UiPreferences.FilePath, "{ not json");
            UiPreferences.Reset();
            Assert.False(UiPreferences.Current.CloseToTray);
        } finally {
            UiPreferences.FilePath = original; UiPreferences.Reset();
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
    }

    [Fact]
    public void ServiceVersionMessagesNameTheFeatureVersionsAndWhereToUpdate()
    {
        string message = UiText.ServiceVersionRequired("全局代理", new Version(0, 1, 9), "0.1.8 預覽版");
        Assert.Contains("全局代理", message); Assert.Contains("0.1.9", message); Assert.Contains("目前 0.1.8", message); Assert.Contains("安裝／修復", message);
        Assert.Contains("未連線", UiText.ServiceVersionRequired("x", new Version(1, 0), null));
    }
}
