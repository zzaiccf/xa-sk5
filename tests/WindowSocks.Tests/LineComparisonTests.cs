using System.Net;
using System.Net.Sockets;
using WindowSocks.Core;
using Xunit;

namespace WindowSocks.Tests;

// Why a program does not get to its server: what the line said, and whether another line gets there.
public sealed class LineComparisonTests
{
    private static readonly DateOnly Today = new(2026, 12, 26);
    private static readonly DateTimeOffset T0 = new(2026, 12, 26, 9, 0, 0, TimeSpan.Zero);
    private static ProxyProfile Line(string name, int port, DateOnly? end = null) => new() { Name = name, Host = "192.0.2.1", Port = port, ExpiresOn = end };
    private static UnreachableDestination Miss(ProxyProfile line, int port = 5502, string program = "game.exe") => new(line.Id, line.Name, program, "203.0.113.24", port, 2, T0, T0);
    private static Snapshot State(ProxyProfile[] lines, Guid? global = null, InstanceBinding[]? bindings = null) => new(lines, bindings ?? [], [], [], [], new(true, true, true, true, "", "", [])) { GlobalProxy = new() { Enabled = global.HasValue, ProxyId = global ?? Guid.Empty } };
    private static LineVerdict Verdict(Snapshot state, UnreachableDestination[] shown, Func<LineAttempt, LineOutcome> outcome) =>
        LineComparison.Conclude(state, LineComparison.Plan(state, shown, Today).Checks.Select(c => new LineAttemptResult(c, outcome(c), "原因", 5)).ToArray());

    [Theory]
    [InlineData(1, "沒有說明原因")] [InlineData(2, "規則不允許")] [InlineData(3, "到不了對方的網路")] [InlineData(4, "到不了對方的主機")]
    [InlineData(5, "對方拒絕連線")] [InlineData(6, "時限內回應")] [InlineData(7, "不支援這種連線")] [InlineData(8, "不支援這種位址")] [InlineData(0x5B, "5B")] [InlineData(-1, "沒有答覆就關閉")]
    public async Task TheLinesOwnAnswerIsKept(int reply, string expected)
    {
        await using var fixture = new SocksFixture { ConnectReply = reply };
        var result = await TargetConnectivityProbe.RunAsync(fixture.Profile, new(fixture.Profile.Id, "203.0.113.24", 5502, 1));
        Assert.False(result.Connected); Assert.False(result.LineAway); Assert.Contains(expected, result.Reason); Assert.Contains(expected, result.Message);
        Assert.Equal((byte)1, fixture.LastConnectType); // asked for the address as a relayed program does, not as a name
        Assert.Equal(1, fixture.Connects);
        Assert.DoesNotContain(fixture.Profile.Password, result.Message);
    }
    [Fact] public async Task ASilentLineAndALineThatIsAwayAreToldApart()
    {
        await using var silent = new SocksFixture { ConnectReply = -2 };
        var waited = await TargetConnectivityProbe.RunAsync(silent.Profile, new(silent.Profile.Id, "203.0.113.24", 5502, 1, 1));
        Assert.False(waited.LineAway); Assert.Contains("1 秒內沒有結果", waited.Reason); Assert.InRange(waited.ObservedMs, 900, 4000);
        var full = await TargetConnectivityProbe.RunAsync(silent.Profile, new(silent.Profile.Id, "203.0.113.24", 5502, 1, 12));
        Assert.Contains("沒有在時限內答覆", full.Reason);
        var closed = new TcpListener(IPAddress.Loopback, 0); closed.Start(); int port = ((IPEndPoint)closed.LocalEndpoint).Port; closed.Stop();
        var away = await TargetConnectivityProbe.RunAsync(new() { Host = "127.0.0.1", Port = port }, new(Guid.NewGuid(), "203.0.113.24", 5502, 1, 6));
        Assert.True(away.LineAway); Assert.Contains("連不到這條線路", away.Reason);
        await Assert.ThrowsAsync<InvalidOperationException>(() => TargetConnectivityProbe.RunAsync(silent.Profile, new(silent.Profile.Id, "203.0.113.24", 5502, 1, 60)));
    }
    [Fact] public void EventsSayWhatTheLineAnswered()
    {
        Assert.Equal("對方拒絕連線（線路回覆碼 05）", LineReply.Reason(0x50005)); Assert.Equal(5, LineReply.Code(0x50005)); Assert.Null(LineReply.Code(10054)); Assert.Null(LineReply.Code(0));
        Assert.Contains("沒有答覆就關閉", LineReply.Reason(0)); Assert.Contains("時限內答覆", LineReply.Reason(10060)); Assert.Contains("10054", LineReply.Reason(10054));
        NetworkFlowEvent Event(uint stage, uint error) => new(1, 1, T0, new(1, 1), "192.0.2.1:1080", "TCP", "10.0.0.2", 5000, "203.0.113.24", 5502, stage, NetworkFlowEvent.StageLabel(stage), error, 0, 0);
        Assert.Contains("協商失敗：對方拒絕連線", Event(21, 0x50005).Label); Assert.Contains("（錯誤 10054）", Event(24, 10054).Label); Assert.DoesNotContain("錯誤", Event(2, 0).Label);
        var log = new UnreachableTracker(); var line = Guid.NewGuid();
        log.Failed(line, "203.0.113.24", 5502, "game.exe", T0, "舊的原因"); log.Failed(line, "203.0.113.24", 5502, "game.exe", T0, "對方拒絕連線");
        var shown = Assert.Single(log.Current(T0, _ => "線路")); Assert.Equal("對方拒絕連線", shown.Reason); Assert.Contains("；對方拒絕連線）", shown.Label);
        Assert.Equal(shown, Json.Read<UnreachableDestination>(System.Text.Json.JsonSerializer.SerializeToElement(shown, Json.Options)));
        Assert.EndsWith(shown.Last.ToLocalTime().ToString("HH:mm:ss") + "）", (shown with { Reason = "" }).Label); // a service that does not tell
    }
    [Fact] public void TheLineInUseIsAskedFirstAndExpiredOrTooManyLinesAreLeftOut()
    {
        var lines = Enumerable.Range(1, 12).Select(i => Line("線路 " + i, 1000 + i)).ToArray(); lines[0].ExpiresOn = Today; lines[1].ExpiresOn = Today.AddDays(1);
        var state = State(lines, lines[11].Id) with { Probes = [new(lines[10].Id, true, true, true, true, "203.0.113.1", "203.0.113.1", 1, "", T0)] };
        var plan = LineComparison.Plan(state, [Miss(lines[11]), Miss(lines[11]), Miss(lines[11], 1), Miss(lines[11], 2), Miss(lines[11], 3)], Today);
        Assert.Equal((LineComparison.MaximumLines * LineComparison.MaximumAddresses, 3, 1), (plan.Checks.Length, plan.SkippedLines, plan.SkippedAddresses));
        Assert.Equal([lines[11].Id, lines[10].Id, lines[1].Id], plan.Checks.Take(3).Select(c => c.Line.Id)); Assert.True(plan.Checks[0].Current); Assert.Equal(3, plan.Checks.Count(c => c.Current));
        Assert.DoesNotContain(plan.Checks, c => c.Line.Id == lines[0].Id);
        // An expired line that is still in use is the one in question.
        lines[11].ExpiresOn = Today.AddDays(-3); Assert.True(LineComparison.Plan(state, [Miss(lines[11])], Today).Checks[0].Current);
    }
    [Fact] public void OnlyTheLineInUseFails()
    {
        ProxyProfile a = Line("A", 1), b = Line("B", 2), c = Line("C", 3); var state = State([a, b, c], a.Id);
        var verdict = Verdict(state, [Miss(a)], x => x.Line.Id == c.Id ? LineOutcome.Reached : LineOutcome.Missed);
        Assert.Contains("game.exe → 203.0.113.24:5502：換成「C」就連得到", verdict.Text); Assert.Equal(c.Id, verdict.SwitchTo); Assert.DoesNotContain("分不出", verdict.Text);
        // Only a line that helps with every address is offered.
        verdict = Verdict(state, [Miss(a), Miss(a, 80)], x => x.Line.Id == (x.Destination.Port == 80 ? b.Id : c.Id) ? LineOutcome.Reached : LineOutcome.Missed); Assert.Null(verdict.SwitchTo);
        // A line another game keeps to itself is named, not offered.
        verdict = Verdict(State([a, b], a.Id, [new() { TargetKey = "pid:1:1", Kind = "Process", Name = "另一個遊戲", ProxyId = b.Id, Enabled = true }]), [Miss(a)], x => x.Current ? LineOutcome.Missed : LineOutcome.Reached);
        Assert.Contains("「B」", verdict.Text); Assert.Contains("已被其他實例使用", verdict.Text); Assert.Null(verdict.SwitchTo);
        // A program with its own node is changed in the list, not through the global proxy.
        verdict = Verdict(State([a, b], b.Id), [Miss(a)], x => x.Current ? LineOutcome.Missed : LineOutcome.Reached); Assert.Null(verdict.SwitchTo); Assert.Contains("分配節點", verdict.Text);
    }
    [Fact] public void WhenNoLineGetsThereNoCauseIsClaimed()
    {
        ProxyProfile a = Line("A", 1), b = Line("B", 2); var state = State([a, b], a.Id);
        var verdict = Verdict(state, [Miss(a)], _ => LineOutcome.Missed);
        Assert.Contains("2 條線路都連不上", verdict.Text); Assert.Contains("這裡分不出是哪一種", verdict.Text); Assert.Contains("特定 IP", verdict.Text); Assert.Contains("版本太舊", verdict.Text); Assert.DoesNotContain("停擺", verdict.Text); Assert.Null(verdict.SwitchTo);
        Assert.Contains("1 條接通後馬上被關閉", Verdict(state, [Miss(a)], x => x.Current ? LineOutcome.Missed : LineOutcome.ClosedAtOnce).Text);
        Assert.Contains("沒有其他線路可以比對", Verdict(State([a], a.Id), [Miss(a)], _ => LineOutcome.Missed).Text);
        verdict = Verdict(state, [Miss(a)], x => x.Current ? LineOutcome.LineAway : LineOutcome.Unknown); Assert.Contains("還看不出", verdict.Text); Assert.DoesNotContain("分不出", verdict.Text);
        verdict = Verdict(state, [Miss(a)], x => x.Current ? LineOutcome.Reached : LineOutcome.Missed); Assert.Contains("現在連得到", verdict.Text); Assert.Null(verdict.SwitchTo); Assert.DoesNotContain("分不出", verdict.Text);
    }
    [Fact] public void ATunnelThatEndsAtOnceIsNotCalledReached()
    {
        var a = Line("A", 1); var check = LineComparison.Plan(State([a], a.Id), [Miss(a)], Today).Checks[0];
        TargetProbeResult Probe(bool connected, bool eof, int bytes) => new(a.Endpoint, check.Address, connected, 40, eof, bytes, 90, "", T0) { Reason = connected ? "" : "對方拒絕連線" };
        Assert.Equal(LineOutcome.Reached, LineComparison.Result(check, Probe(true, false, 0)).Outcome); Assert.Equal(LineOutcome.Reached, LineComparison.Result(check, Probe(true, true, 12)).Outcome);
        Assert.Equal(LineOutcome.ClosedAtOnce, LineComparison.Result(check, Probe(true, true, 0)).Outcome);
        Assert.Equal("連不上：對方拒絕連線", LineComparison.Result(check, Probe(false, false, 0)).Text); Assert.Equal(LineOutcome.LineAway, LineComparison.Result(check, Probe(false, false, 0) with { LineAway = true }).Outcome);
    }
}
