using WindowSocks.Core;
using Xunit;

namespace WindowSocks.Tests;
public class ReviewForceStopTests
{
    [Fact] public async Task R9_ExplicitRecoveryCanRecoverUnresponsiveService()
    {
        bool running = true, offered = false;
        await ServiceExit.StopAsync(_ => Task.CompletedTask, () => running, timeout: TimeSpan.FromMilliseconds(10),
            explicitRecovery: _ => { offered = true; running = false; return Task.CompletedTask; });
        Assert.True(offered);
        Assert.False(running);
    }
    [Theory] [InlineData(true)] [InlineData(false)]
    public async Task R9_PinnedTerminationAndRiskReviewPrecedeScm(bool approve)
    {
        var trace = new List<string>();
        var work = ForceServiceStop.ExecuteAsync(null, "test", report => {
            trace.Add("confirm"); Assert.Contains("未知", report.Warning); return Task.FromResult(approve);
        }, (_, _) => { trace.Add("pin-and-terminate"); return Task.FromResult<ProcessCloseOutcome[]>([]); },
            () => { trace.Add("scm"); return Task.CompletedTask; });
        if (approve) await work; else await Assert.ThrowsAsync<OperationCanceledException>(() => work);
        Assert.Equal(approve ? ["pin-and-terminate", "confirm", "scm"] : new[] { "pin-and-terminate", "confirm" }, trace);
    }
    [Fact] public void ConfirmationStaysShortAndPlainWhileTheLogKeepsEveryProgram()
    {
        var outcomes = new[] { new ProcessCloseOutcome(new(100, 1), "closed", "已結束"), new ProcessCloseOutcome(new(101, 1), "failed", "拒絕存取") };
        var remaining = Enumerable.Range(1, 14).Select(i => $"遊戲 {i}（PID {1000 + i}）").ToArray();
        var report = new ForceStopReport(outcomes, remaining) { Note = "全局代理涵蓋的程式無法完整列出。" };
        Assert.Contains("已嘗試關閉 2 個沙盒程序（失敗 1）；仍有 14 個程式可能直接連網。", report.Warning);
        Assert.Contains("遊戲 10（", report.Warning); Assert.DoesNotContain("遊戲 11（", report.Warning);
        Assert.Contains("…另 4 個", report.Warning);
        Assert.DoesNotContain("handle", report.Warning); Assert.DoesNotContain("SCM", report.Warning);
        Assert.All(remaining, name => Assert.Contains(name, report.Detail));
    }
}
