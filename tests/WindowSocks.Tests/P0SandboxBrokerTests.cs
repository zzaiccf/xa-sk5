using System.Text.Json;
using WindowSocks.Core;
using WindowSocks.Service;
using Xunit;
namespace WindowSocks.Tests;
public sealed class P0SandboxBrokerTests
{
    [Fact] public void C01_ValidationUsesResidentBrokerAndAcceptsSlowReplyWithoutRestart()
    {
        int requests = 0, closed = 0;
        var profile = SandboxInstances.Create("Synthetic", @"C:\Synthetic\Launcher.exe", Guid.NewGuid());
        using var runtime = new SandboxieServiceRuntime(request => {
            Assert.Equal("validate", request.Action); Assert.Equal(profile, request.Profile);
            if (++requests == 1) Thread.Sleep(1300);
            return JsonSerializer.Serialize(new SandboxBrokerReply(request.RequestId, Reply.Success(true)), Json.Options);
        }, () => closed++);
        runtime.ValidateSettings(profile); runtime.ValidateSettings(profile);
        Assert.Equal(2, requests); Assert.Equal(0, closed);
        Assert.Equal(TimeSpan.FromSeconds(20), SandboxieServiceRuntime.ResponseTimeout("validate", true));
        Assert.Equal(TimeSpan.FromSeconds(10), SandboxieServiceRuntime.ResponseTimeout("validate", false));
        Assert.Equal(TimeSpan.FromSeconds(20), SandboxieServiceRuntime.ResponseTimeout("list", true));
        Assert.Equal(TimeSpan.FromSeconds(5), SandboxieServiceRuntime.ResponseTimeout("list", false));
    }
    [Theory] [InlineData(true)] [InlineData(false)]
    public void C01_BrokerValidationRejectionCannotAuthorizeLaunch(bool rejection)
    {
        using var runtime = new SandboxieServiceRuntime(request => JsonSerializer.Serialize(new SandboxBrokerReply(request.RequestId,
            rejection ? Reply.Failure("synthetic invalid settings") : Reply.Success(false)), Json.Options));
        Assert.ThrowsAny<Exception>(() => runtime.ValidateSettings(SandboxInstances.Create("Synthetic", @"C:\Synthetic\Launcher.exe", Guid.NewGuid())));
    }
    [Fact] public void P02_BusinessErrorKeepsBrokerAvailableForNextRequest()
    {
        int requests=0,closed=0;
        using var runtime=new SandboxieServiceRuntime(request=>JsonSerializer.Serialize(new SandboxBrokerReply(request.RequestId,++requests==1?Reply.Failure("fixture business rejection"):Reply.Success(Array.Empty<SandboxProcess>())),Json.Options),()=>closed++);
        Assert.ThrowsAny<InvalidOperationException>(()=>runtime.Processes("fixture"));Assert.Empty(runtime.Processes("fixture"));Assert.Equal(2,requests);Assert.Equal(0,closed);
    }
    [Fact] public void P02_StaleCorrelationIdIsRejected()
    {
        int closed=0;
        using var runtime=new SandboxieServiceRuntime(_=>JsonSerializer.Serialize(new SandboxBrokerReply(Guid.NewGuid(),Reply.Success(Array.Empty<SandboxProcess>())),Json.Options),()=>closed++);
        Assert.Throws<IOException>(()=>runtime.Processes("fixture"));Assert.Equal(1,closed);
    }
    [Fact] public async Task UninstalledSandboxieDoesNotBlockStoppingOrRemovingButStillRefusesToStart()
    {
        string root=Path.Combine(Path.GetTempPath(),"xa-sandbox-removed-"+Guid.NewGuid());Directory.CreateDirectory(root);
        try {
            File.WriteAllText(Path.Combine(root,"owner.sid"),System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value);
            var a=SandboxInstances.Create("fixture A",@"C:\FakeGames\Launcher.exe",Guid.NewGuid()) with { Enabled=true };var b=SandboxInstances.Create("fixture B",@"C:\FakeGames\Launcher.exe",Guid.NewGuid());
            new ConfigStore(root).Save(new() { SandboxInstances=[a,b], Proxies=[new(){Id=a.ProxyId,Host="127.0.0.1",Port=1080},new(){Id=b.ProxyId,Host="127.0.0.1",Port=1081}],
                Bindings=[new(){TargetKey=a.TargetKey,Kind="Sandbox",ProxyId=a.ProxyId,Enabled=true},new(){TargetKey=b.TargetKey,Kind="Sandbox",ProxyId=b.ProxyId}] });
            int asked=0;bool removed=false;
            using var controller=new Controller(root,sandboxRuntime:new SandboxieServiceRuntime(_=>{asked++;throw new IOException("fixture helper failed");},removed:()=>removed));
            var refused=await controller.Dispatch(Command.Create("stopService",new{}),default);
            Assert.False(refused.Ok,"an installed Sandboxie that does not answer may still hold programs");
            removed=true;asked=0;
            var deleted=await controller.Dispatch(Command.Create("removeSandbox",new SandboxRequest(b.Id)),default);Assert.True(deleted.Ok,deleted.Error);
            Assert.DoesNotContain(new ConfigStore(root).Load().SandboxInstances,p=>p.Id==b.Id);
            var armed=await controller.Dispatch(Command.Create("armSandbox",new SandboxRequest(a.Id)),default);Assert.False(armed.Ok);Assert.Contains("沒有 Sandboxie",armed.Error);
            await controller.TickSandboxes(default);
            var stopped=await controller.Dispatch(Command.Create("stopService",new{}),default);Assert.True(stopped.Ok,stopped.Error);
            Assert.Equal(0,asked);
        } finally { Directory.Delete(root,true); }
    }
    [Fact] public void P02_MissingBrokerBacksOffAcrossAllBoxes()
    {
        int attempts=0;var now=DateTimeOffset.UtcNow;
        using var runtime=new SandboxieServiceRuntime(_=>{attempts++;throw new IOException("fixture unavailable");},clock:()=>now);
        for(int i=0;i<10;i++)Assert.Throws<IOException>(()=>runtime.Processes("fixture"+i));Assert.Equal(1,attempts);
        now=now.AddMilliseconds(500);Assert.Throws<IOException>(()=>runtime.Processes("fixture"));Assert.Equal(2,attempts);
        now=now.AddMilliseconds(500);Assert.Throws<IOException>(()=>runtime.Processes("fixture"));Assert.Equal(2,attempts);
        now=now.AddMilliseconds(500);Assert.Throws<IOException>(()=>runtime.Processes("fixture"));Assert.Equal(3,attempts);
    }
}
