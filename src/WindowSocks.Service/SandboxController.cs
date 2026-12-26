using System.Security.Cryptography;
using WindowSocks.Core;

namespace WindowSocks.Service;

public sealed partial class Controller
{
    private readonly ISandboxRuntime sandboxRuntime;
    private long sandboxMembershipRevision;
    private readonly Dictionary<Guid, (string Token, DateTimeOffset Expires)> sandboxTickets = [];
    private readonly Dictionary<Guid, string> sandboxErrors = [];
    private readonly HashSet<Guid> sandboxIdentityUnavailable = [];
    private readonly Dictionary<Guid, (int Count, DateTimeOffset Since)> sandboxQueryFailures = [];
    private readonly HashSet<ProcessIdentity> verifiedSandboxMembers = [];
    private readonly Dictionary<Guid, ProcessIdentity> sandboxBootstraps = [];
    private readonly Dictionary<Guid, string> sandboxLaunchErrors = [], sandboxStages = [];
    private readonly Dictionary<Guid, ProcessIdentity> sandboxLaunchSucceeded = [];
    private readonly Dictionary<Guid, SandboxLaunchDiagnostic> sandboxLaunchDiagnostics = [];
    private readonly Dictionary<Guid, SandboxNetworkReport> sandboxNetworkChecks = [];
    private readonly SemaphoreSlim sandboxPoll = new(1,1);
    private bool sandboxStopping, sandboxRecoveryRequested;
    private readonly SemaphoreSlim sandboxStopGate = new(1,1);
    private DateTimeOffset sandboxNextDriverCheck;
    private string? sandboxDriverError;
    private bool sandboxFirewallReady=true;
    private Task sandboxInitialization=Task.CompletedTask;
    private async Task InitializeSandboxFirewallAsync(CancellationToken ct)
    {
        try {
            while(true){
                SandboxInstanceProfile[] profiles;long revision,browserRevision;BrowserInstanceProfile[] browsers;
                await Gate.WaitAsync(ct);
                try{if(stopping||sandboxStopping)return;profiles=config.SandboxInstances.ToArray();browsers=config.BrowserInstances.Where(p=>p.MirroredVersion.Length>0).ToArray();revision=sandboxMembershipRevision;browserRevision=browserImageRevision;}
                finally{Gate.Release();}
                var images=await Task.Run(()=>discoverSandboxImages(profiles),ct);
                // Browser folders are read separately: one broken browser folder must not block sandboxes.
                var browserRead=await Task.Run(()=>ReadBrowserImages(browsers),ct);
                await Gate.WaitAsync(ct);
                try{
                    if(stopping||sandboxStopping)return;
                    if(revision!=sandboxMembershipRevision||browserRevision!=browserImageRevision)continue;
                    foreach(var (id,error) in browserRead.Errors){browserErrors[id]=error;config.BrowserInstances=config.BrowserInstances.Select(p=>p.Id==id?p with{MirroredVersion=""}:p).ToList();}
                    if(browserRead.Errors.Count>0)store.Save(config);
                    ApplyFirewallImages(images,browserRead.Images);browserImageRevision++;sandboxFirewallReady=true;
                    ApplyRules();PublishSnapshot();return;
                }finally{Gate.Release();}
            }
        }catch(OperationCanceledException) when(ct.IsCancellationRequested){}
        catch(Exception ex) when(ex is not OutOfMemoryException){
            await Gate.WaitAsync(CancellationToken.None);
            try{foreach(var p in config.SandboxInstances)sandboxErrors[p.Id]="持久封鎖初始化失敗，將自動重試："+ex.Message;PublishSnapshot();}
            finally{Gate.Release();}
        }
    }
    private async Task MutateSandboxOutsideGate(Command command,CancellationToken ct)
    {
        SandboxInstanceProfile profile;SandboxInstanceProfile[] next;long revision;
        bool saving=command.Action=="saveSandbox";
        await Gate.WaitAsync(ct);
        try{
            if(stopping||sandboxStopping)throw new InvalidOperationException("服務正在停止沙盒。");
            profile=saving?Json.Read<SandboxInstanceProfile>(command.Data):SandboxProfile(Json.Read<SandboxRequest>(command.Data).Id);
            if(config.SandboxInstances.FirstOrDefault(p=>p.Id==profile.Id)?.RemovalPending==true && command.Action!="finishSandboxRemoval")throw new InvalidOperationException("此實例正在清理，請從儲存空間頁重試完成。");
            if(saving&&profile.RemovalPending)throw new InvalidOperationException("不可由保存設定建立清理狀態。");
            if(command.Action=="finishSandboxRemoval") {
                if(!profile.RemovalPending)throw new InvalidOperationException("尚未保留清理工作。");
                if(Json.Read<SandboxRemovalRequest>(command.Data).DeleteFiles && (Directory.Exists(Path.GetDirectoryName(profile.WorkingDirectory)!) || File.Exists(Path.GetDirectoryName(profile.WorkingDirectory)!)))throw new IOException("仍有副本資料，保留清理紀錄以供重試。");
            }
            SandboxInstances.Validate(profile);revision=sandboxMembershipRevision;
            next=config.SandboxInstances.Where(p=>p.Id!=profile.Id).Concat(saving?[profile]:Array.Empty<SandboxInstanceProfile>()).ToArray();
        }finally{Gate.Release();}
        bool running=await Task.Run(()=>SandboxRuntime.Processes(profile.BoxName).Length>0,ct);
        if(running)throw new InvalidOperationException("請先停止此沙盒再修改或移除設定。");
        var images=sandboxFirewall is null?[]:await Task.Run(()=>discoverSandboxImages(next),ct);
        if(await Task.Run(()=>SandboxRuntime.Processes(profile.BoxName).Length>0,ct))throw new InvalidOperationException("掃描期間沙盒已啟動，未修改設定。");
        await Gate.WaitAsync(ct);
        try{
            if(stopping||sandboxStopping||revision!=sandboxMembershipRevision)throw new InvalidOperationException("沙盒設定已變更，請重試；未套用過期的映像清單。");
            if(saving)SaveSandbox(profile,images);else RemoveSandbox(profile.Id,images);
        }finally{try{PublishSnapshot();}finally{Gate.Release();}}
    }
    public async Task TickSandboxes(CancellationToken ct)
    {
        if(!await sandboxPoll.WaitAsync(0,ct))return;
        try {
            // The periodic control worker also runs while the packet path is paused.
            // Neither driver polling nor BFE RPC is performed by the packet worker.
            if(handoffClock()>=sandboxNextDriverCheck){
                bool check;await Gate.WaitAsync(ct);
                try {check=!stopping&&!sandboxStopping&&(config.SandboxInstances.Count>0||config.BrowserInstances.Count>0);} finally{Gate.Release();}
                if(check){
                    sandboxNextDriverCheck=handoffClock().AddSeconds(5);
                    if(config.SandboxInstances.Count>0)try {await Task.Run(()=>SandboxRuntime.VerifyCompatibility(),ct);sandboxDriverError=null;}
                    catch(Exception ex) when(ex is not OutOfMemoryException && ex is not OperationCanceledException){sandboxDriverError=ex.Message;}
                    await Gate.WaitAsync(ct);
                    try{if(!sandboxFirewallReady&&sandboxInitialization.IsCompleted&&!stopping&&!sandboxStopping)sandboxInitialization=Task.Run(()=>InitializeSandboxFirewallAsync(supplementalLifetime.Token));}
                    finally{Gate.Release();}
                }
            }
            await Gate.WaitAsync(ct);
            try{if(!stopping&&!sandboxStopping&&!SandboxRuntime.IdentityAvailable){if(started&&engineLifecycle.Healthy)sandboxFirewall?.AllowIndependentOnly();else sandboxFirewall?.WithdrawPermit();}}
            finally{Gate.Release();}
            var observations=await ObserveSandboxes(ct);if(observations.Length==0)return;
            await Gate.WaitAsync(ct);
            try {if(!stopping&&!sandboxStopping){
                string before=SandboxRoutingStamp();ReconcileSandboxes(observations);
                if(before!=SandboxRoutingStamp()){ApplyRules();PublishSnapshot();}
            }}
            finally{Gate.Release();}
        } finally{sandboxPoll.Release();}
    }
    private ISandboxRuntime SandboxRuntime => sandboxRuntime;
    private bool SandboxNetworkReady(SandboxInstanceProfile profile) => profile.UseLocalNetwork
        ? profile.ProxyId == Guid.Empty : ExitReady(profile.TargetKey, profile.ProxyId);
    private bool BindingNetworkReady(InstanceBinding binding) => binding.Kind == "Sandbox"
        ? config.SandboxInstances.FirstOrDefault(p => p.TargetKey == binding.TargetKey) is { } profile && SandboxNetworkReady(profile)
        : ExitReady(binding.TargetKey, binding.ProxyId);
    private async Task<SandboxInstanceProfile> BeginSandboxRemoval(Guid id,CancellationToken ct)
    {
        SandboxInstanceProfile profile;long revision;
        await Gate.WaitAsync(ct);
        try {if(stopping||sandboxStopping)throw new InvalidOperationException("服務正在停止。");profile=SandboxProfile(id);revision=sandboxMembershipRevision;if(sandboxTickets.ContainsKey(id))throw new InvalidOperationException("請先停止正在啟動的沙盒。");}
        finally{Gate.Release();}
        if(await Task.Run(()=>SandboxRuntime.Processes(profile.BoxName).Length>0,ct))throw new InvalidOperationException("沙盒仍在執行，請先正常關閉遊戲並停止此實例，再移除。");
        await Gate.WaitAsync(ct);
        try {
            if(stopping||sandboxStopping||revision!=sandboxMembershipRevision||sandboxTickets.ContainsKey(id))throw new InvalidOperationException("實例狀態已變更，未開始清理。");
            var pending=profile with{Enabled=false,RemovalPending=true};
            var next=config with {SandboxInstances=config.SandboxInstances.Select(p=>p.Id==id?pending:p).ToList(),Bindings=config.Bindings.Select(b=>b.TargetKey==profile.TargetKey?b with{Enabled=false}:b).ToList()};
            store.Save(next);config.SandboxInstances=next.SandboxInstances;config.Bindings=next.Bindings;sandboxMembershipRevision++;
            ApplyRules();return pending;
        } finally {try{PublishSnapshot();}finally{Gate.Release();}}
    }
    private string SandboxRoutingStamp() => System.Text.Json.JsonSerializer.Serialize(new {
        Bindings=config.Bindings.Where(b=>b.Kind=="Sandbox"),Profiles=config.SandboxInstances,
        Tickets=sandboxTickets.Where(t=>t.Value.Expires>handoffClock()).Select(t=>t.Key),Errors=sandboxErrors,
        Members=verifiedSandboxMembers.OrderBy(p=>p.Pid).ThenBy(p=>p.CreatedFileTime),Unavailable=sandboxIdentityUnavailable
    },Json.Options);
    private async Task<SandboxLaunchTicket> ArmSandboxOutsideGate(Guid id,CancellationToken ct)
    {
        SandboxInstanceProfile profile;SandboxInstanceProfile[] profiles;long revision;
        await Gate.WaitAsync(ct);
        try { if(stopping||sandboxStopping)throw new InvalidOperationException("服務正在停止沙盒。");profile=SandboxProfile(id);if(profile.RemovalPending)throw new InvalidOperationException("此實例正在清理，請先完成移除。");if(!sandboxFirewallReady)throw new InvalidOperationException("正在背景建立 WFP 防護，完成後即可啟動。");profiles=config.SandboxInstances.ToArray();revision=sandboxMembershipRevision; }
        finally { Gate.Release(); }
        // Validation uses the resident broker. Allow its first cold start and
        // configuration read, without holding Gate or issuing a launch ticket early.
        await Task.Run(()=>SandboxRuntime.ValidateSettings(profile),ct).WaitAsync(TimeSpan.FromSeconds(30),ct);
        await Task.Run(()=>SandboxRuntime.VerifyCompatibility(),ct).WaitAsync(TimeSpan.FromSeconds(1),ct);
        bool running=await Task.Run(()=>SandboxRuntime.Processes(profile.BoxName).Length>0,ct);
        var images=sandboxFirewall is null?[]:await Task.Run(()=>discoverSandboxImages(profiles),ct);
        await Gate.WaitAsync(ct);
        try {
            if(stopping||sandboxStopping||revision!=sandboxMembershipRevision||SandboxProfile(id)!=profile)throw new InvalidOperationException("沙盒設定已變更，請重新啟動。");
            ReplaceSandboxFirewallImages(images);
            return CommitSandboxArm(id,running);
        } finally {try {PublishSnapshot();}finally{Gate.Release();}}
    }
    private bool ShouldGuardSandbox(SandboxInstanceProfile profile) =>
        sandboxTickets.TryGetValue(profile.Id, out var ticket) && ticket.Expires > handoffClock() ||
        config.Bindings.Where(b => b.TargetKey == profile.TargetKey).SelectMany(b => b.Processes).Any(p => LdPlayer.Identity(p.Pid) == p);
    private SandboxInstanceProfile SandboxProfile(Guid id) => config.SandboxInstances.SingleOrDefault(p => p.Id == id) ?? throw new InvalidOperationException("找不到沙盒實例。");
    private void SaveSandbox(SandboxInstanceProfile profile,string[] images)
    {
        SandboxInstances.Validate(profile);
        ProxyOwnershipLedger.From(config,vmwareRuntime).Require(profile.ProxyId,profile.TargetKey,"Sandbox");
        if (!profile.UseLocalNetwork && !config.Proxies.Any(p => p.Id == profile.ProxyId)) throw new InvalidOperationException("線路已移除，請重新選取。");
        var old = config.SandboxInstances.SingleOrDefault(p => p.Id == profile.Id);
        if (profile.ColorIndex < 0) profile = profile with { ColorIndex = old is { ColorIndex: >= 0 } ? old.ColorIndex : InstanceColors.Next(InstanceColors.For(config.SandboxInstances.Where(p => p.Id != profile.Id), config.BrowserInstances).Values) };
        if (old is null && config.SandboxInstances.Count >= 10) throw new InvalidOperationException("最多建立十個沙盒實例。");
        if (old is not null && (old.BoxName != profile.BoxName || old.LauncherPath != profile.LauncherPath || old.WorkingDirectory != profile.WorkingDirectory || old.FileRoot != profile.FileRoot))
            throw new InvalidOperationException("已保存實例不可更換沙盒身分或遊戲位置，請另建實例。");
        if (sandboxTickets.ContainsKey(profile.Id)) throw new InvalidOperationException("請先停止此沙盒再修改設定。");
        if (config.SandboxInstances.Any(p => p.Id != profile.Id && (!profile.UseLocalNetwork && p.ProxyId == profile.ProxyId || p.BoxName == profile.BoxName || p.WorkingDirectory.Equals(profile.WorkingDirectory, StringComparison.OrdinalIgnoreCase))))
            throw new InvalidOperationException("每個沙盒需要獨立的線路與遊戲副本。");
        profile = profile with { Enabled = false };
        var profiles = config.SandboxInstances.Where(p => p.Id != profile.Id).Append(profile).ToList();
        var bindings = config.Bindings.Where(b => b.TargetKey != profile.TargetKey).ToList();
        if (bindings.Count(b => b.Kind != "Browser") >= 10) throw new InvalidOperationException("遊戲與窗口已達十個，請先移除不使用的實例或規則（瀏覽器多開不計入）。");
        bindings.Add(new() { TargetKey = profile.TargetKey, Kind = "Sandbox", Name = profile.Name, Path = profile.LauncherPath, ProxyId = profile.ProxyId, Enabled = false });
        ReplaceSandboxFirewallImages(images);
        store.Save(config with { SandboxInstances = profiles, Bindings = bindings });
        sandboxMembershipRevision++;
        config.SandboxInstances = profiles; config.Bindings = bindings; targets.Remove(profile.TargetKey); ApplyRules();
        Log($"已保存沙盒「{profile.Name}」固定線路。");
    }
    private SandboxLaunchTicket ArmSandbox(Guid id)
    {
        var profile = SandboxProfile(id);
        SandboxRuntime.ValidateSettings(profile);
        SandboxRuntime.VerifyCompatibility();
        return CommitSandboxArm(id,SandboxRuntime.Processes(profile.BoxName).Length>0);
    }
    private SandboxLaunchTicket CommitSandboxArm(Guid id,bool running)
    {
        var profile = SandboxProfile(id); SandboxInstances.Validate(profile);
        if(profile.RemovalPending)throw new InvalidOperationException("此實例正在清理，不能啟動。");
        ProxyOwnershipLedger.From(config,vmwareRuntime).Require(profile.ProxyId,profile.TargetKey,"Sandbox");
        sandboxIdentityUnavailable.Remove(id);
        if (!NativeEngine.SupportsP0RoutingSafety) throw new InvalidOperationException("沙盒多開需要 0.1.31 原生核心的封包身分保護，請安裝／修復元件。");
        if (running || sandboxTickets.TryGetValue(id, out var pending) && pending.Expires > DateTimeOffset.UtcNow)
            throw new InvalidOperationException("此實例已執行或正在啟動，不會重複開啟。");
        try { _ = File.GetAttributes(profile.LauncherPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new InvalidOperationException($"服務無法讀取遊戲副本（{ex.GetType().Name} / {ex.HResult:X8}）：{ex.Message}"); }
        if (!SandboxNetworkReady(profile)) throw new InvalidOperationException(ExitTwinName(profile.TargetKey, profile.ProxyId) is { } twin
            ? $"此節點的出口 IP 和{twin}相同，未啟動遊戲；請改選出口不同的節點。" : "節點未通過檢測，未啟動遊戲。");
        if (config.Bindings.Count(b => b.TargetKey != profile.TargetKey && b.Kind != "Browser") >= 10) throw new InvalidOperationException("遊戲與窗口已達十個，請先移除不使用的實例或規則（瀏覽器多開不計入）。");
        EnsureEngine(); profile = profile with { Enabled = true };
        sandboxMembershipRevision++;
        config.SandboxInstances = config.SandboxInstances.Select(p => p.Id == id ? profile : p).ToList();
        config.Bindings.RemoveAll(b => b.TargetKey == profile.TargetKey);
        config.Bindings.Add(new() { TargetKey = profile.TargetKey, Kind = "Sandbox", Name = profile.Name, Path = profile.LauncherPath,
            ProxyId = profile.ProxyId, Enabled = true, SharedProxy = false });
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        sandboxTickets[id] = (token, DateTimeOffset.UtcNow.AddSeconds(60)); sandboxErrors.Remove(id);
        sandboxLaunchErrors.Remove(id); sandboxStages.Remove(id); sandboxBootstraps.Remove(id); sandboxNetworkChecks.Remove(id);
        sandboxLaunchSucceeded.Remove(id);
        ApplyRules(); store.Save(config); Log($"沙盒「{profile.Name}」已設定{(profile.UseLocalNetwork ? "跟隨全局代理（未指定節點）" : "固定代理線路")}，等待啟動核驗。");
        return new(profile, token);
    }
    private SandboxLaunchPermission RegisterSandbox(SandboxRegistration request, int? callerPid)
    {
        var profile = SandboxProfile(request.Id);
        if (profile.UseLocalNetwork && !request.SupportsLocalNetwork) throw new InvalidOperationException("本地網路需要 0.1.36 啟動輔助程式，請更新完整程式目錄。");
        ProxyOwnershipLedger.From(config,vmwareRuntime).Require(profile.ProxyId,profile.TargetKey,"Sandbox");
        if (callerPid != request.Process.Pid || LdPlayer.Identity(request.Process.Pid) != request.Process)
            throw new InvalidOperationException("啟動程序 PID 或建立時間不符。");
        if (!sandboxTickets.TryGetValue(request.Id, out var ticket) || ticket.Expires < DateTimeOffset.UtcNow ||
            request.Token.Length != ticket.Token.Length || !CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(request.Token), System.Text.Encoding.ASCII.GetBytes(ticket.Token)))
            throw new InvalidOperationException("啟動核驗已失效，請重新啟動。");
        var observed = SandboxRuntime.Query(request.Process.Pid);
        if (observed is null || observed.BoxName != profile.BoxName || observed.OwnerSid != OwnerSid)
            throw new InvalidOperationException("程序不在指定沙盒中，未啟動遊戲。");
        if (!profile.Enabled || !SandboxNetworkReady(profile)) throw new InvalidOperationException("線路尚未就緒，未啟動遊戲。");
        sandboxTickets.Remove(request.Id); ReconcileSandboxes(); ApplyRules();
        var binding = config.Bindings.Single(b => b.TargetKey == profile.TargetKey);
        if (!binding.Processes.Contains(request.Process)) throw new InvalidOperationException("沙盒程序尚未完成路由。");
        Log($"沙盒「{profile.Name}」身分與{(profile.UseLocalNetwork ? "本地網路規則" : "代理")}核驗完成。");
        if (!started || !engineLifecycle.Healthy || conflicts.Contains(profile.TargetKey)) throw new InvalidOperationException("網路核心尚未就緒，未啟動遊戲。");
        sandboxBootstraps[request.Id] = request.Process;
        return new(profile.LauncherPath, profile.WorkingDirectory, profile.FileRoot) { UseLocalNetwork = profile.UseLocalNetwork };
    }
    private void ReportSandboxLaunch(SandboxLaunchReport report, int? callerPid)
    {
        var profile = SandboxProfile(report.Id);
        if (!sandboxBootstraps.TryGetValue(report.Id, out var helper) || callerPid != helper.Pid || LdPlayer.Identity(helper.Pid) != helper ||
            SandboxRuntime.Query(helper.Pid) is not { } member || member.BoxName != profile.BoxName || member.OwnerSid != OwnerSid)
            throw new InvalidOperationException("沙盒啟動回報身分不符。");
        if (report.Started) {
            if (!profile.UseLocalNetwork && !sandboxNetworkChecks.ContainsKey(report.Id)) throw new InvalidOperationException("尚未通過沙盒出口驗證。");
            if (profile.UseLocalNetwork && (!profile.Enabled || !SandboxNetworkReady(profile) || !SandboxRuntime.IdentityAvailable ||
                !started || !engineLifecycle.Healthy || conflicts.Contains(profile.TargetKey) ||
                !config.Bindings.Any(b => b.TargetKey == profile.TargetKey && b.Enabled && b.Processes.Contains(helper))))
                throw new InvalidOperationException("本地網路實例的身分或規則尚未就緒，未確認啟動。");
            sandboxLaunchSucceeded[report.Id] = helper;
            sandboxStages[report.Id] = SandboxLaunchErrors.LauncherOpened;
        }
        else {
            if (sandboxLaunchSucceeded.GetValueOrDefault(report.Id) == helper) throw new InvalidOperationException("此啟動程序已回報成功，拒收其後續失敗回報；連線健康仍由服務核驗。");
            string detail = SandboxLaunchErrors.Clean(report.ErrorDetail ?? report.Detail);
            string summary = SandboxLaunchErrors.Clean(report.Detail, 300);
            foreach (var proxy in config.Proxies) foreach (string secret in new[] { proxy.Password, proxy.Username }.Where(s => !string.IsNullOrEmpty(s))) {
                detail = detail.Replace(secret, "[redacted]", StringComparison.Ordinal); summary = summary.Replace(secret, "[redacted]", StringComparison.Ordinal);
            }
            sandboxLaunchDiagnostics[report.Id] = new(report.Id, DateTimeOffset.UtcNow, detail, SandboxLaunchErrors.Clean(report.ErrorFile, 1024));
            Log("沙盒啟動錯誤詳情：" + detail);
            sandboxLaunchErrors[report.Id] = "啟動器啟動失敗：" + summary;
            PauseSandbox(report.Id);
        }
        Log($"沙盒「{profile.Name}」：{(report.Started ? sandboxStages[report.Id] : sandboxLaunchErrors[report.Id])}。");
    }
    private void ReportSandboxNetwork(SandboxNetworkReport report, int? callerPid)
    {
        var profile = SandboxProfile(report.Id);
        if (profile.UseLocalNetwork) throw new InvalidOperationException("本地網路不執行代理出口檢測，請更新啟動輔助程式。");
        if (!sandboxBootstraps.TryGetValue(report.Id, out var helper) || callerPid != helper.Pid || LdPlayer.Identity(helper.Pid) != helper ||
            SandboxRuntime.Query(helper.Pid) is not { } member || member.BoxName != profile.BoxName || member.OwnerSid != OwnerSid)
            throw new InvalidOperationException("出口驗證程序身分不符。");
        var probe = probes.GetValueOrDefault(profile.ProxyId);
        if (!profile.Enabled || !Healthy(profile.ProxyId) || ExitRepeated(profile.TargetKey, profile.ProxyId) || !SandboxInstances.ExitMatches(report, probe))
            throw new InvalidOperationException($"沙盒出口驗證未通過（TCP：{report.TcpExit ?? "未收到回覆"}，UDP：{report.UdpExit ?? "未收到回覆"}），未啟動遊戲。");
        sandboxNetworkChecks[report.Id] = report;
        Log($"沙盒「{profile.Name}」TCP／UDP 實測出口吻合；直接 DNS 檢測：{(report.DirectDns ? "通過" : "未通過")}。共享 Windows DNS 另行驗證。");
    }
    private sealed record SandboxObservation(SandboxInstanceProfile Profile, SandboxProcess[] Members, string? Error, long Revision);
    private async Task<SandboxObservation[]> ObserveSandboxes(CancellationToken ct)
    {
        SandboxInstanceProfile[] profiles; long revision;
        await Gate.WaitAsync(ct);
        try { if (stopping||sandboxStopping) return []; profiles = config.SandboxInstances.ToArray(); revision = sandboxMembershipRevision; }
        finally { Gate.Release(); }
        if (profiles.Length == 0) return [];
        return await Task.Run(() => profiles.Select(profile => {
            ct.ThrowIfCancellationRequested();
            try { return new SandboxObservation(profile, SandboxRuntime.Processes(profile.BoxName), null, revision); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { return new SandboxObservation(profile, [], ex.Message, revision); }
        }).ToArray(), ct);
    }
    private void ReconcileSandboxes(SandboxObservation[]? observations = null)
    {
        if (observations is not null && observations.Any(o => o.Revision != sandboxMembershipRevision)) return;
        if (observations is null) sandboxMembershipRevision++;
        verifiedSandboxMembers.RemoveWhere(p => LdPlayer.Identity(p.Pid) != p);
        foreach (var profile in config.SandboxInstances) {
            try {
                var observed = observations?.FirstOrDefault(o => o.Profile.Id == profile.Id && o.Profile.BoxName == profile.BoxName);
                if (observations is not null && observed is null) throw new IOException("等待新沙盒身分核驗。");
                if (observed?.Error is { } error) throw new IOException(error);
                var members = SandboxInstances.VerifiedMembers(profile, observed?.Members ?? SandboxRuntime.Processes(profile.BoxName), OwnerSid, LdPlayer.Identity);
                var binding = config.Bindings.FirstOrDefault(b => b.TargetKey == profile.TargetKey);
                foreach(var member in members.Except(binding?.Processes??[])) {
                    var age=DateTimeOffset.UtcNow-UtcBirth(member.CreatedFileTime);
                    Log($"沙盒 {profile.Name} PID {member.Pid} 納管延遲 {Math.Max(0,age.TotalMilliseconds):F0} ms。");
                }
                if(binding is not null) verifiedSandboxMembers.ExceptWith(binding.Processes);
                verifiedSandboxMembers.UnionWith(members);
                sandboxQueryFailures.Remove(profile.Id);
                if (binding is not null) { binding.Processes = members; binding.Enabled = sandboxFirewallReady && profile.Enabled && !sandboxLaunchErrors.ContainsKey(profile.Id); }
                targets[profile.TargetKey] = new(profile.TargetKey, profile.Name, "Sandbox", profile.LauncherPath, -1, members.Length > 0, members,
                    "沙盒：" + profile.BoxName + (profile.UseLocalNetwork ? " · 跟隨全局代理" : " · 固定線路"));
                sandboxErrors.Remove(profile.Id);
                sandboxIdentityUnavailable.Remove(profile.Id);
                if (!SandboxRuntime.IdentityAvailable) {
                    sandboxIdentityUnavailable.Add(profile.Id);
                    sandboxErrors[profile.Id] = sandboxDriverError ?? "身分查詢不可用 · 已封鎖，每 5 秒自動重試。";
                    if (binding is not null) binding.Enabled = false;
                }
                if (sandboxTickets.TryGetValue(profile.Id, out var pending) && pending.Expires < DateTimeOffset.UtcNow) {
                    sandboxTickets.Remove(profile.Id); sandboxLaunchErrors[profile.Id] = "啟動核驗逾時，請查看沙盒啟動紀錄。";
                    if (binding is not null) binding.Enabled = false;
                }
            } catch (Exception ex) when (ex is not OutOfMemoryException) {
                sandboxErrors[profile.Id] = ex.Message;
                var binding = config.Bindings.FirstOrDefault(b => b.TargetKey == profile.TargetKey);
                var previous=sandboxQueryFailures.GetValueOrDefault(profile.Id,(0,handoffClock()));
                var failures=(Count:previous.Item1+1,Since:previous.Item2);sandboxQueryFailures[profile.Id]=failures;
                if (binding is not null) {
                    binding.Processes=binding.Processes.Where(p=>verifiedSandboxMembers.Contains(p)&&LdPlayer.Identity(p.Pid)==p).ToArray();
                    // The lookup failed, not the game: members verified earlier keep their line however long it takes (a busy
                    // computer answers late). Nothing new gets in meanwhile; the core holds unknown members of the box itself.
                    if(binding.Processes.Length==0&&(failures.Count>=3||handoffClock()-failures.Since>=TimeSpan.FromSeconds(15))) binding.Enabled=false;
                }
            }
        }
    }
    private static DateTimeOffset UtcBirth(long fileTime)=>new(DateTime.FromFileTimeUtc(fileTime));
    private void PauseSandbox(Guid id)
    {
        sandboxMembershipRevision++;
        var profile = SandboxProfile(id);
        config.SandboxInstances = config.SandboxInstances.Select(p => p.Id == id ? p with { Enabled = false } : p).ToList();
        sandboxTickets.Remove(id);
        var binding = config.Bindings.FirstOrDefault(b => b.TargetKey == profile.TargetKey); if (binding is not null) binding.Enabled = false;
        ApplyRules(); store.Save(config);
    }
    private void StopManagedSandboxes()
    {
        var errors=TerminateSandboxBatch(config.SandboxInstances.ToArray(),KnownSandboxMembers());
        if(errors.Count>0){foreach(var binding in config.Bindings.Where(b=>b.Kind=="Sandbox"))binding.Enabled=false;ApplyRules();throw new InvalidOperationException("沙盒仍在執行，拒絕停止代理服務："+string.Join("；",errors));}
    }
    private Dictionary<string,ProcessIdentity[]> KnownSandboxMembers() => config.Bindings.Where(b=>b.Kind=="Sandbox").ToDictionary(b=>b.TargetKey,b=>b.Processes.Where(verifiedSandboxMembers.Contains).ToArray());
    private List<string> TerminateSandboxBatch(SandboxInstanceProfile[] profiles,Dictionary<string,ProcessIdentity[]> knownMembers)
    {
        var errors=new List<string>();
        foreach (var profile in profiles) {
            try { SandboxRuntime.TerminateOwned(profile, OwnerSid); }
            catch(Exception ex) when(ex is not OutOfMemoryException) {
                var known=knownMembers.GetValueOrDefault(profile.TargetKey,[]);
                // CloseAsync pins handles and verifies both birth and SID before termination.
                var closed=ManagedProcessTerminator.CloseAsync(known,OwnerSid).GetAwaiter().GetResult();
                bool confirmed=false;
                try { confirmed=SandboxRuntime.Processes(profile.BoxName).Length==0; } catch(Exception check) when(check is not OutOfMemoryException){ }
                if(!confirmed||closed.Any(r=>r.State is not ("closed" or "exited"))) errors.Add(profile.Name+"："+ex.Message);
            }
        }
        return errors;
    }
    private async Task StopSandboxesOutsideGate(CancellationToken ct,bool stopService=false)
    {
        await sandboxStopGate.WaitAsync(ct);
        try {
            SandboxInstanceProfile[] profiles;Dictionary<string,ProcessIdentity[]> known;long revision;
            await Gate.WaitAsync(ct);
            try {
                if(stopping)return;
                sandboxStopping=true;revision=++sandboxMembershipRevision;
                profiles=config.SandboxInstances.ToArray();known=KnownSandboxMembers();sandboxTickets.Clear();
                foreach(var binding in config.Bindings.Where(b=>b.Kind=="Sandbox"))binding.Enabled=false;
                ApplyRules();PublishSnapshot();
            } finally {Gate.Release();}
            // Do not cancel after termination starts: settle the operation and generation
            // before allowing another launch to reuse a box or a proxy assignment.
            var errors=await Task.Run(()=>TerminateSandboxBatch(profiles,known));
            await Gate.WaitAsync(CancellationToken.None);
            try {
                if(revision!=sandboxMembershipRevision)throw new InvalidOperationException("沙盒世代已變更，未停止核心。");
                if(errors.Count>0){config.SandboxInstances=config.SandboxInstances.Select(p=>p with{Enabled=false}).ToList();store.Save(config);throw new InvalidOperationException("沙盒仍在執行，拒絕停止代理服務："+string.Join("；",errors));}
                if(stopService){ReleaseBindingFirewall();ReleaseGlobalGuard();sandboxFirewall?.WithdrawPermit();SuspendVmwareNetwork();supplementalLifetime.Cancel();if(NativeEngine.Present)NativeEngine.Core_Stop();started=vpnEngine=vpnRouted=false;stopping=true;}
            } finally {sandboxStopping=false;try{PublishSnapshot();}finally{Gate.Release();}}
        } finally {
            if(sandboxStopping){await Gate.WaitAsync(CancellationToken.None);try{sandboxStopping=false;}finally{Gate.Release();}}
            sandboxStopGate.Release();
        }
    }
    private async Task<bool> StopServiceOutsideGate(CancellationToken ct)
    {
        await StopSandboxesOutsideGate(ct,true);return true;
    }
    private void RemoveSandbox(Guid id,string[] images)
    {
        var profile = SandboxProfile(id);
        if(sandboxTickets.ContainsKey(id))throw new InvalidOperationException("請先停止正在啟動的沙盒。");
        ReplaceSandboxFirewallImages(images);
        sandboxMembershipRevision++;
        config.SandboxInstances.RemoveAll(p => p.Id == id); config.Bindings.RemoveAll(b => b.TargetKey == profile.TargetKey);
        sandboxLaunchSucceeded.Remove(id); sandboxLaunchDiagnostics.Remove(id);
        targets.Remove(profile.TargetKey); sandboxTickets.Remove(id); sandboxErrors.Remove(id); sandboxLaunchErrors.Remove(id); sandboxStages.Remove(id); sandboxBootstraps.Remove(id); sandboxNetworkChecks.Remove(id); ApplyRules(); store.Save(config);
    }
    // Keeps the browser instances' images in the same persistent set; fields change only on success.
    private void ReplaceSandboxFirewallImages(string[] images)
    {
        // Before initialisation the browser image list is still empty; replacing the shared persistent
        // set now would drop the previous session's browser blocks.
        // Leaving the previous persistent set in place is fail-closed; initialisation rebuilds the full set.
        if(!sandboxFirewallReady&&config.BrowserInstances.Count>0){sandboxMembershipRevision++;return;}
        ApplyFirewallImages(images,browserImages);
    }
    private SandboxInstanceStatus[] SandboxStatuses() => config.SandboxInstances.Select(p => {
        var binding = config.Bindings.FirstOrDefault(b => b.TargetKey == p.TargetKey); var members = binding?.Processes ?? [];
        return new SandboxInstanceStatus(p.Id, p.RemovalPending ? "清理未完成 · 請重試移除" : !sandboxFirewallReady ? "正在建立 WFP 防護 · 沙盒暫停" : sandboxIdentityUnavailable.Contains(p.Id) ? "身分查詢不可用 · 已封鎖 · 自動重試" : members.Length > 0 && (!started || !engineLifecycle.Healthy) ? "網路核心未執行 · 請停止沙盒" : sandboxLaunchErrors.ContainsKey(p.Id) ? "啟動失敗 · 已封鎖" : sandboxErrors.ContainsKey(p.Id) ? binding?.Enabled==true ? "身分查詢重試 · 保留既有線路" : "沙盒身分查詢失敗 · 已封鎖" : sandboxTickets.ContainsKey(p.Id) ? "正在啟動" :
            members.Length == 0 ? "未啟動" : !p.Enabled ? "已暫停 · 已封鎖" : !SandboxNetworkReady(p) ? NodeUnchecked(p.ProxyId) ? CheckingNode : "線路異常 · 已封鎖" : p.UseLocalNetwork ? config.GlobalProxy.Enabled ? SandboxLauncherState.FollowGlobalRunning : SandboxLauncherState.LocalRunning : !sandboxNetworkChecks.ContainsKey(p.Id) ? "正在驗證出口" : "代理執行中" + RoutingNote(p.ProxyId),
            sandboxLaunchErrors.GetValueOrDefault(p.Id, sandboxErrors.GetValueOrDefault(p.Id, sandboxStages.GetValueOrDefault(p.Id, p.BoxName))), members) { Network = sandboxNetworkChecks.GetValueOrDefault(p.Id), LauncherStarted = sandboxBootstraps.TryGetValue(p.Id, out var helper) && sandboxLaunchSucceeded.GetValueOrDefault(p.Id) == helper };
    }).ToArray();
}
