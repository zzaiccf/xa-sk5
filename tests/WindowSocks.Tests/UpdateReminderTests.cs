using System.Net;
using System.Text;
using System.Text.Json;
using WindowSocks.Core;
using Xunit;

namespace WindowSocks.Tests;

public sealed class UpdateReminderTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "xa-reminder-" + Guid.NewGuid().ToString("N"));
    private static readonly Uri Source = new("https://updates.example/latest.json");
    public UpdateReminderTests() => Directory.CreateDirectory(root);
    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } }

    [Fact] public void OnlyTheStartWithWindowsLaunchChecks()
    {
        Assert.True(UpdateReminder.IsAutostart(["--AUTOSTART"]));
        Assert.False(UpdateReminder.IsAutostart([]));
        Assert.False(UpdateReminder.IsAutostart(["--update-result", "x"]));
    }

    [Theory]
    [InlineData("0.1.43", "0.1.42", null, true)]
    [InlineData("0.1.42", "0.1.42", null, false)]
    [InlineData("0.1.41", "0.1.42", null, false)]
    [InlineData("0.1.43", "0.1.42", "0.1.43", false)]
    [InlineData("0.1.44", "0.1.42", "0.1.43", true)]
    public void RecommendsOnlyNewerVersionsThatWereNotSkipped(string available, string current, string? skipped, bool expected)
        => Assert.Equal(expected, UpdateReminder.ShouldRecommend(Release(available), current, new(skipped)));

    [Fact] public void SkippedVersionIsRememberedAndBadStateNeverBlocksAReminder()
    {
        string file = Path.Combine(root, "state", "update-reminder.json");
        Assert.Null(UpdateReminder.Read(file).SkippedVersion);
        UpdateReminder.Skip(file, "0.1.43");
        Assert.Equal("0.1.43", UpdateReminder.Read(file).SkippedVersion);
        File.WriteAllText(file, "{not json");
        Assert.Null(UpdateReminder.Read(file).SkippedVersion);
        Assert.Throws<InvalidDataException>(() => UpdateReminder.Skip(file, "0.1.43-beta"));
    }

    [Fact] public void ReadsTheSameSourceAsTheUpdateWindow()
    {
        string preferences = Path.Combine(root, "update-preferences.json"), bundled = Path.Combine(root, "app");
        Directory.CreateDirectory(bundled);
        Assert.Equal(ReleaseClient.DefaultSource, UpdateReminder.ReadSource(preferences, bundled));
        File.WriteAllText(Path.Combine(bundled, "update-source.json"), JsonSerializer.Serialize(new UpdateSourcePreference("https://bundled.example/latest.json"), Json.Options));
        Assert.Equal("https://bundled.example/latest.json", UpdateReminder.ReadSource(preferences, bundled));
        File.WriteAllText(preferences, JsonSerializer.Serialize(new UpdateSourcePreference(ReleaseClient.LegacyDefaultSource), Json.Options));
        Assert.Equal(ReleaseClient.DefaultSource, UpdateReminder.ReadSource(preferences, bundled));
        File.WriteAllText(preferences, JsonSerializer.Serialize(new UpdateSourcePreference("https://chosen.example/latest.json"), Json.Options));
        Assert.Equal("https://chosen.example/latest.json", UpdateReminder.ReadSource(preferences, bundled));
    }

    [Fact] public void LongOrMissingNotesStayReadable()
    {
        Assert.Equal("（此版本沒有附更新說明）", UpdateReminder.Notes("  "));
        string notes = UpdateReminder.Notes(new string('a', UpdateReminder.NotesLimit + 50));
        Assert.Equal(UpdateReminder.NotesLimit + 1, notes.Length); Assert.EndsWith("…", notes);
    }

    [Fact] public async Task RetriesQuietlyWhileTheNetworkIsNotReady()
    {
        int calls = 0; var waits = new List<TimeSpan>();
        using var client = new ReleaseClient(new Handler(() => ++calls < 3 ? throw new HttpRequestException("offline after sign-in") : Manifest(Release("0.1.43"))));
        var release = await UpdateReminder.CheckAsync(client, Source, (wait, _) => { waits.Add(wait); return Task.CompletedTask; }, default);
        Assert.Equal("0.1.43", release?.Version); Assert.Equal(3, calls); Assert.Equal(UpdateReminder.CheckDelays, waits);
    }

    [Fact] public async Task OpenedByHandItAsksWithinSeconds()
    {
        int calls = 0; var waits = new List<TimeSpan>();
        using var client = new ReleaseClient(new Handler(() => ++calls < 2 ? throw new HttpRequestException("offline") : Manifest(Release("0.1.43"))));
        Assert.Equal("0.1.43", (await UpdateReminder.CheckAsync(client, Source, (wait, _) => { waits.Add(wait); return Task.CompletedTask; }, default, UpdateReminder.OpenedDelays))?.Version);
        Assert.Equal(UpdateReminder.OpenedDelays[..2], waits); Assert.True(waits[0] <= TimeSpan.FromSeconds(3));
    }

    [Fact] public async Task GivesUpUntilTheNextStartWhenEveryAttemptFails()
    {
        int calls = 0;
        using var client = new ReleaseClient(new Handler(() => { calls++; return "{\"schemaVersion\":1}"; }));
        Assert.Null(await UpdateReminder.CheckAsync(client, Source, (_, _) => Task.CompletedTask, default));
        Assert.Equal(UpdateReminder.CheckDelays.Length, calls);
    }

    [Fact] public async Task ClosingTheProgramStopsTheCheck()
    {
        using var cancel = new CancellationTokenSource(); cancel.Cancel();
        using var client = new ReleaseClient(new Handler(() => Manifest(Release("0.1.43"))));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => UpdateReminder.CheckAsync(client, Source, Task.Delay, cancel.Token));
    }

    private static AppRelease Release(string version) => new(1, version, DateTimeOffset.Parse("2026-12-15T02:00:00Z"), "Fixes", new("update.zip", 3, new string('A', 64)));
    private static string Manifest(AppRelease release) => JsonSerializer.Serialize(release, Json.Options);
    private sealed class Handler(Func<string> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(reply())) });
        }
    }
}
