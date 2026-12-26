using System.Collections.Concurrent;
using System.Diagnostics;
using System.Management;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using WindowSocks.Core;

namespace WindowSocks.Service;

public sealed partial class Controller : IDisposable
{
    public readonly SemaphoreSlim Gate = new(1, 1);
    private readonly Func<ProxyProfile, CancellationToken, Task<bool>> openIpPage;
    public string OwnerSid { get; }
    private readonly string directory;
    private readonly ConfigStore store;
    private readonly SavedConfig config;
    private readonly Dictionary<string, TargetInstance> targets = [];
    private readonly Dictionary<Guid, ProbeResult> probes = [];
    // TCP previews are for display; routing continues to use fully validated health.
    private readonly Dictionary<Guid, ProbeResult> probeViews = [];
    private readonly Dictionary<Guid, uint> nativeIds = [];
    // Routing health: only spaced scheduler failures block; window checks can only clear failures.
    private readonly ProxyHealthTracker health = new();
    private readonly Func<DateTimeOffset> healthClock;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> resolveHost;
    private readonly HashSet<Guid> scheduledProbes = [];
    private readonly HashSet<Task> scheduledTasks = [];
    private DateTimeOffset? lastTickEnded;
    // A Tick gap this long means the timer did not run (sleep/hibernate) or the clock jumped.
    private static readonly TimeSpan SchedulingGap = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan GlobalResolveInterval = TimeSpan.FromMinutes(5);
    private DateTimeOffset nextGlobalResolve = DateTimeOffset.MinValue;
    private Task globalResolve = Task.CompletedTask;
    private bool globalResolveFailureLogged, globalCandidateFailureLogged;
    private readonly bool monotonicHealthClock;
    private readonly Queue<string> logs = new();
    private readonly HashSet<string> conflicts = [];
    private readonly HashSet<string> automaticUnassigned = [];
    private bool started;
    private long routingPolicyRevision;
    private Reply cachedSnapshot = Reply.Failure("服務正在初始化。");
    private readonly IEngineLifecycle engineLifecycle;
    private readonly ISandboxFirewall? sandboxFirewall;
    private readonly Func<IEnumerable<SandboxInstanceProfile>,string[]> discoverSandboxImages;
    private DateTimeOffset? engineFailureSince;
    private DateTimeOffset? engineIdleSince;
    internal static readonly TimeSpan EngineIdleGrace = TimeSpan.FromSeconds(10);
    internal const string EngineIdleText = "閒置：沒有任何規則或實例需要代理，未攔截任何流量。";
    private bool stopping;
    private string engineError = "尚未啟動";
    private string autoStatus = "尚未啟用自動分配";
    private readonly GameGroupObserver gameObserver;
    private readonly ProcessHandoffGrace processHandoffGrace = new();
    private readonly ProcessLineage lineage;
    private readonly ProcessStartTrace? startTrace;
    private readonly System.Threading.Channels.Channel<bool> launcherStarted = System.Threading.Channels.Channel.CreateBounded<bool>(new System.Threading.Channels.BoundedChannelOptions(1) { FullMode = System.Threading.Channels.BoundedChannelFullMode.DropWrite });
    // Completes when a program of the automatic rule starts, so it is assigned at once instead of on the next check.
    public Task LauncherStarted(CancellationToken ct) => launcherStarted.Reader.ReadAsync(ct).AsTask();
    // Games of the automatic rule without a free place, followed like assigned ones: the launcher may exit and leave the game.
    private readonly Dictionary<string, InstanceBinding> overflow = new(StringComparer.Ordinal);
    private readonly Dictionary<ProcessIdentity, bool> webHelpers = [];
    private readonly Dictionary<string, DateTimeOffset> gamesEnded = new(StringComparer.Ordinal), windowless = new(StringComparer.Ordinal);
    private readonly Func<DateTimeOffset> handoffClock;
    private readonly SingleFlightQuery<VmwareDiscovered[]> vmwareInventory;
    private string gameWarning = "";
    private ulong lastEventSequence;
    private bool childrenDirty;
    private readonly ProxySessionTracker sessions = new();
    private readonly GlobalProxySessionTracker globalSession = new();
    private readonly RemoteDesktopListener remoteDesktop = new();
    private readonly SemaphoreSlim probeGate = new(ProbeTiming.MaxConcurrentProbes, ProbeTiming.MaxConcurrentProbes);
    private readonly Dictionary<Guid, Task<ProbeResult>> activeProbes = [];
    private readonly Func<ProxyProfile, bool, CancellationToken, Task<ProbeResult>> measureProxy;
    private readonly Dictionary<Guid, Task<ProbeResult>> tcpProbes = [];
    private readonly Dictionary<(Guid Id, bool Tcp), long> activeChecks = [];
    private readonly HashSet<Task> supplementalTasks = [];
    private readonly Dictionary<Guid, long> epochs = [];
    private readonly Dictionary<Guid, long> supplementalChecks = [];
    private long epoch;
    private readonly CancellationTokenSource supplementalLifetime = new();
    private readonly SemaphoreSlim supplementalGate = new(ProbeTiming.MaxSupplementalProbes, ProbeTiming.MaxSupplementalProbes);
    private readonly Func<ProxyProfile, bool, CancellationToken, Task<ProbeResult>> measureTcp;
    private readonly Func<ProxyProfile, ProbeResult, bool, CancellationToken, Task<ProbeResult>> supplementProxy;

    public Controller() : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "WindowSocks"),sandboxFirewall:new NativeSandboxFirewall(),recordProcessStarts:true) { }
    public Controller(string configurationDirectory, Func<ProxyProfile, bool, CancellationToken, Task<ProbeResult>>? measureProxy = null,
        Func<ProxyProfile, bool, CancellationToken, Task<ProbeResult>>? measureTcp = null,
        Func<ProxyProfile, ProbeResult, bool, CancellationToken, Task<ProbeResult>>? supplementProxy = null,
        Func<DateTimeOffset>? handoffClock = null, Func<VmwareDiscovered[]>? discoverVmware = null, ISandboxRuntime? sandboxRuntime = null, IEngineLifecycle? engineLifecycle = null, ISandboxFirewall? sandboxFirewall = null,
        Func<IEnumerable<SandboxInstanceProfile>,string[]>? discoverSandboxImages = null,
        Func<DateTimeOffset>? healthClock = null, Func<string, CancellationToken, Task<IPAddress[]>>? resolveHost = null,
        ProcessLineage? processLineage = null, bool recordProcessStarts = false,
        Func<ProxyProfile, CancellationToken, Task<string?>>? checkLine = null, Func<CancellationToken, Task<bool>>? checkInternet = null, Func<bool>? hasGateway = null,
        Func<ProxyProfile, CancellationToken, Task<bool>>? openIpPage = null)
    {
        this.openIpPage = openIpPage ?? ((line, token) => ProxyProbe.PageOpensAsync(line, StartPages.IpPage, TimeSpan.FromSeconds(6), token));
        this.checkLine = checkLine ?? LineCheck.RunAsync; this.checkInternet = checkInternet ?? LineCheck.InternetAsync; this.hasGateway = hasGateway ?? LineCheck.HasGateway;
        lineage = processLineage ?? new();
        lineage.Started = name => {
            if (config is { AutoProxy: { Enabled: true, Kind: "Process" } rule } && name.Equals(Path.GetFileName(rule.Pattern), StringComparison.OrdinalIgnoreCase)) launcherStarted.Writer.TryWrite(true);
        };
        if (recordProcessStarts) startTrace = new(lineage);
        this.handoffClock = handoffClock ?? (() => DateTimeOffset.UtcNow);
        // Health intervals use a monotonic clock that still advances during sleep (GetTickCount64), so NTP or RTC
        // jumps can never push timestamps into the future and leave failures uncounted.
        if (healthClock is null) {
            var wallStart = DateTimeOffset.UtcNow; long tickStart = Environment.TickCount64;
            healthClock = () => wallStart + TimeSpan.FromMilliseconds(Environment.TickCount64 - tickStart);
            monotonicHealthClock = true;
        }
        this.healthClock = healthClock;
        this.resolveHost = resolveHost ?? ResolveGlobalHost;
        this.engineLifecycle = engineLifecycle ?? new NativeEngineLifecycle();
        this.sandboxFirewall = sandboxFirewall;
        this.discoverSandboxImages = discoverSandboxImages ?? NativeSandboxFirewall.DiscoverImages;
        this.sandboxRuntime = sandboxRuntime ?? new SandboxieServiceRuntime();
        vmwareInventory = new(discoverVmware ?? ListVmware);
        this.measureProxy = measureProxy ?? MeasureProxy;
        this.measureTcp = measureTcp ?? ((profile, remote, ct) => ProxyProbe.RunTcpAsync(profile, new(RemoteStunDns: remote), ct));
        this.supplementProxy = supplementProxy ?? ((profile, result, remote, ct) => ProxyProbe.SupplementAsync(profile, result, new(RemoteStunDns: remote), ct));
        directory = configurationDirectory;
        var sidFile = Path.Combine(directory, "owner.sid");
        if (!File.Exists(sidFile)) throw new InvalidOperationException("尚未安裝服務，缺少 owner.sid。");
        OwnerSid = File.ReadAllText(sidFile).Trim(); _ = new SecurityIdentifier(OwnerSid);
        ownerLocalAppData = ResolveOwnerLocalAppData;
        store = new(directory); config = store.Load(); vmwareRuntime = config.VmwareSessions;
        AssignInstanceColors(); startedAt = this.handoffClock();
        blockedWhileDown = config.GlobalProxy.Enabled && sandboxFirewall?.GlobalGuardPresent() == true;
        sandboxFirewallReady=sandboxFirewall is null || config.SandboxInstances.Count==0 && config.BrowserInstances.Count==0;
        if(!sandboxFirewallReady)foreach(var binding in config.Bindings.Where(b=>b.Kind=="Sandbox"))binding.Enabled=false;
        if (NativeEngine.Present && NativeEngine.Core_SetOwner(OwnerSid) == 0) throw new InvalidDataException("安裝使用者識別無效。");
        // Restart is deliberately blocked until targets and upstreams are revalidated.
        config.AutoProxy = ProcessHandoffPolicy.Automatic(config.AutoProxy);
        foreach (var binding in config.Bindings.Where(b => b.AutoManaged && b.Kind == "Process")) binding.IncludeChildren = true;
        foreach (var binding in config.Bindings) binding.Idle = binding.OnlyWebHelpers = false;
        ConfigureProxies();
        ReconcileGlobalExpiry();
        InitializeBrowserRoot();
        ApplyRules();
        gameObserver = new(config.AutoProxy, config.GameGroups, IsOwned);
        if (EngineNeeded && EngineFilesPresent) {
            try { EnsureEngine(); } catch (Exception ex) { engineError = ex.Message; }
        } else if (!EngineNeeded) engineError = EngineIdleText;
        LoadOutages();
        Log("背景服務啟動；等待程序身分及代理檢測。");
        if (startTrace is { Running: false }) Log(startTrace.Error + "登入器重新啟動自己時，可能無法自動合併成同一組。");
        PublishSnapshot();
        if(!sandboxFirewallReady)sandboxInitialization=Task.Run(()=>InitializeSandboxFirewallAsync(supplementalLifetime.Token));
    }
    private void Log(string text) {
        string line = $"{DateTimeOffset.Now:O}  {text}"; logs.Enqueue(line); while (logs.Count > 100) logs.Dequeue();
        try {
            string path = Path.Combine(directory, "service-session.log");
            if (File.Exists(path) && new FileInfo(path).Length > 2 * 1024 * 1024) File.Move(path, path + ".previous", true);
            File.AppendAllText(path, line + Environment.NewLine);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
    private void ConfigureProxies()
    {
        foreach (var p in config.Proxies)
        {
            if (!nativeIds.TryGetValue(p.Id, out uint id)) nativeIds[p.Id] = id = (uint)nativeIds.Count + 1;
            string host = config.GlobalProxy.Enabled && p.Id == config.GlobalProxy.ProxyId ? config.GlobalProxy.ResolvedHost : p.Host;
            if (NativeEngine.Present && NativeEngine.Core_SetProxy(id, host, checked((ushort)p.Port), p.Username, p.Password) == 0) throw new InvalidDataException("代理設定被核心拒絕。");
        }
    }
    public async Task<Reply> Dispatch(Command cmd, CancellationToken ct, int? callerPid = null)
    {
        if (cmd.Action == "snapshot") return Volatile.Read(ref cachedSnapshot);
        if(cmd.Action=="deleteRule"&&Json.Read<DeleteRuleRequest>(cmd.Data).Key is var ruleKey&&ruleKey.StartsWith("sandbox:",StringComparison.Ordinal)&&Guid.TryParseExact(ruleKey[8..],"N",out var boxId))
            cmd=Command.Create("removeSandbox",new SandboxRequest(boxId));
        if(cmd.Action=="deleteRule"&&Json.Read<DeleteRuleRequest>(cmd.Data).Key is var browserKey&&browserKey.StartsWith(BrowserInstances.KeyPrefix,StringComparison.Ordinal)&&Guid.TryParseExact(browserKey[BrowserInstances.KeyPrefix.Length..],"N",out var browserId))
            cmd=Command.Create("removeBrowser",new BrowserRequest(browserId));
        if (cmd.Action is "saveBrowser" or "browserMirrorReady" or "removeBrowser") {
            if (Volatile.Read(ref stopping)) return Reply.Failure("代理服務正在結束。");
            try {
                switch (cmd.Action) {
                    case "browserMirrorReady": return Reply.Success(await BrowserMirrorReadyOutsideGate(Json.Read<BrowserMirrorReport>(cmd.Data), ct));
                    case "removeBrowser": await RemoveBrowserOutsideGate(Json.Read<BrowserRequest>(cmd.Data).Id, ct); return Reply.Success(true);
                }
                await Gate.WaitAsync(ct);
                try { if (stopping) return Reply.Failure("代理服務正在結束。"); return Reply.Success(SaveBrowser(Json.Read<BrowserSaveRequest>(cmd.Data))); }
                finally { try { PublishSnapshot(); } finally { Gate.Release(); } }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { return Reply.Failure(ex is OperationCanceledException ? "操作逾時或已取消。" : ex.Message); }
        }
        if(cmd.Action == "beginSandboxRemoval") {
            try {return Reply.Success(await BeginSandboxRemoval(Json.Read<SandboxRequest>(cmd.Data).Id,ct));}
            catch(Exception ex) when(ex is not OutOfMemoryException){return Reply.Failure(ex.Message);}
        }
        if(cmd.Action is "saveSandbox" or "removeSandbox" or "finishSandboxRemoval"){
            try {await MutateSandboxOutsideGate(cmd,ct);return Reply.Success(true);}
            catch(Exception ex) when(ex is not OutOfMemoryException){return Reply.Failure(ex.Message);}
        }
        if (cmd.Action is "armSandbox" or "stopService") {
            try { return cmd.Action == "armSandbox" ? Reply.Success(await ArmSandboxOutsideGate(Json.Read<SandboxRequest>(cmd.Data).Id, ct)) : Reply.Success(await StopServiceOutsideGate(ct)); }
            catch(Exception ex) when(ex is not OutOfMemoryException) { return Reply.Failure(ex.Message); }
        }
        if (Volatile.Read(ref stopping)) return cmd.Action == "stopService" ? Reply.Success(true) : Reply.Failure("代理服務正在結束。");
        if (cmd.Action == "discoverVmware") {
            try { return Reply.Success(await vmwareInventory.ReadAsync(TimeSpan.FromSeconds(8), ct)); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { return Reply.Failure("虛擬機清單暫時無法讀取：" + ex.Message); }
        }
        // Network checks must not hold the configuration lock: imports and snapshots
        // remain available even when an upstream takes the full timeout to respond.
        if (cmd.Action is "probe" or "probeTcp") {
            try { return Reply.Success(await ProbeInBackground(Json.Read<ProxyRequest>(cmd.Data).ProxyId, ct, tcpFirst: cmd.Action == "probeTcp")); }
            catch (Exception ex) when (ex is not OutOfMemoryException) {
                return Reply.Failure(ex is OperationCanceledException ? "操作逾時或已取消。" : ex.Message);
            }
        }
        if (cmd.Action is "probeTarget" or "checkIpPage") {
            try {
                var target = cmd.Action == "probeTarget" ? Json.Read<TargetProbeRequest>(cmd.Data) : null; ProxyProfile line;
                await Gate.WaitAsync(ct);
                try { line = FindProxy(target?.ProxyId ?? Json.Read<ProxyRequest>(cmd.Data).ProxyId) with { }; } finally { ReleaseGate(); }
                return target is not null ? Reply.Success(await TargetConnectivityProbe.RunAsync(line, target, ct)) : Reply.Success(await openIpPage(line, ct));
            } catch (Exception ex) when (ex is not OutOfMemoryException) { return Reply.Failure(ex is OperationCanceledException ? "操作逾時或已取消。" : ex.Message); }
        }
        await Gate.WaitAsync(ct);
        try
        {
            if (stopping) return cmd.Action == "stopService" ? Reply.Success(true) : Reply.Failure("代理服務正在結束。");
            if (sandboxStopping) return Reply.Failure("正在停止沙盒，請等待停止結果。");
            switch (cmd.Action)
            {
                case "prepareUpdateRunner": return Reply.Success(ProtectedUpdateRunner.Prepare(Json.Read<UpdateJob>(cmd.Data),OwnerSid));
                case "registerSandbox": return Reply.Success(RegisterSandbox(Json.Read<SandboxRegistration>(cmd.Data), callerPid));
                case "reportSandboxLaunch": ReportSandboxLaunch(Json.Read<SandboxLaunchReport>(cmd.Data), callerPid); return Reply.Success(true);
                case "reportSandboxNetwork": ReportSandboxNetwork(Json.Read<SandboxNetworkReport>(cmd.Data), callerPid); return Reply.Success(true);
                case "refreshSandboxes": return Reply.Success(SandboxStatuses());
                case "refreshBrowsers": { var statuses = RefreshBrowsersNow(); PublishSnapshot(); return Reply.Success(statuses); }
                case "inspectSandboxFirewall": return Reply.Success((sandboxFirewall??throw new InvalidOperationException("此服務未啟用 WFP 管理。請更新已安裝元件。")).Inspect());
                case "clearSandboxFirewall":
                    if(config.SandboxInstances.Count>0||sandboxTickets.Count>0||config.BrowserInstances.Count>0)throw new InvalidOperationException("請先停止並移除所有沙盒與瀏覽器實例，再清除連網封鎖。");
                    (sandboxFirewall??throw new InvalidOperationException("此服務未啟用 WFP 管理。")).Clear();return Reply.Success(true);
                case "pauseSandbox": PauseSandbox(Json.Read<SandboxRequest>(cmd.Data).Id); return Reply.Success(true);
                case "deleteRule": DeleteRule(Json.Read<DeleteRuleRequest>(cmd.Data)); return Reply.Success(true);
                case "vmwareAdapters": return Reply.Success(VmwareNetwork.Adapters());
                case "setupVmware": return Reply.Success(await SetupVmware(Json.Read<VmwareSettings>(cmd.Data), ct));
                case "pauseVmware": PauseVmware(); return Reply.Success(true);
                case "prepareVmware": return Reply.Success(await PrepareVmware(Json.Read<VmwareSettings>(cmd.Data), ct));
                case "setVmware": SetVmware(Json.Read<VmwareSettings>(cmd.Data)); return Reply.Success(true);
                case "restoreVmware": RestoreVmware(); return Reply.Success(true);
                case "clearProxyPool": return Reply.Success(ClearProxyPool());
                case "prepareCloseProxyProcesses": return Reply.Success(PrepareCloseProxyProcesses());
                case "closeProxyProcesses": return Reply.Success(await CloseProxyProcesses(Json.Read<CloseProxyProcessesRequest>(cmd.Data)));
                case "diagnose": return Reply.Success(GetDiagnosticBundle());
                case "import":
                    var imported = ProxyImport.Parse(Json.Read<ImportRequest>(cmd.Data).Text);
                    ProxyImport.ApplyTo(config.Proxies, imported);
                    ReconcileGlobalExpiry();
                    ConfigureProxies(); store.Save(config); Log($"已處理 {imported.Count} 筆代理匯入。"); return Reply.Success(imported.Count);
                case "restoreMissingProxyDates":
                    var dates = Json.Read<Dictionary<Guid,DateOnly>>(cmd.Data);
                    var restored = ProxyExpirationMetadata.Apply(config.Proxies, dates).ToList();
                    store.Save(config with { Proxies = restored });
                    config.Proxies = restored;
                    ReconcileGlobalExpiry(); return Reply.Success(true);
                case "export": return Reply.Success(ProxyImport.Export(config.Proxies));
                case "editProxy": return Reply.Success(await EditProxy(Json.Read<EditProxyRequest>(cmd.Data), ct));
                case "backup": return Reply.Success(Convert.ToBase64String(store.Backup(config)));
                case "deleteProxy":
                    var delId = Json.Read<ProxyRequest>(cmd.Data).ProxyId;
                    if (config.Bindings.Any(x => x.ProxyId == delId)) throw new InvalidOperationException("請先解除使用此代理的綁定。");
                    if (config.AutoProxy.EmulatorAssignments.Any(x => x.ProxyId == delId)) throw new InvalidOperationException("請先在固定窗口配置中移除此代理。");
                    if (!config.Vmware.RuleDeleted && config.Vmware.Machines.Any(m => m.ProxyId == delId) || vmwareRuntime.Any(m => m.ProxyId == delId)) throw new InvalidOperationException("請先移除 VMware 使用此節點的分配。");
                    if (config.GlobalProxy.Enabled && config.GlobalProxy.ProxyId == delId) throw new InvalidOperationException("請先停用使用此節點的全局代理。");
                    if (config.SandboxInstances.Any(p => p.ProxyId == delId)) throw new InvalidOperationException("請先移除使用此線路的沙盒規則。");
                    if (config.BrowserInstances.Any(p => p.ProxyId == delId)) throw new InvalidOperationException("請先在「瀏覽器多開」變更或移除使用此節點的實例。");
                    config.Proxies.RemoveAll(x => x.Id == delId); config.AutoProxy = ProxyCapacity.Remove(config.AutoProxy, [delId]); probes.Remove(delId); probeViews.Remove(delId); health.Forget(delId); store.Save(config); return Reply.Success(true);
                case "syncTargets":
                    var discovered = Json.Read<TargetInstance[]>(cmd.Data);
                    if (discovered.Length > 500) throw new InvalidDataException("實例數超出限制。");
                    bool targetsChanged = false;
                    foreach (var target in discovered)
                    {
                        ValidateTarget(target);
                        var captured = CaptureEmulatorIdentity(target);
                        targetsChanged |= !targets.TryGetValue(target.Key, out var previous) ||
                            !previous.Processes.SequenceEqual(captured.Processes) || (previous with { Processes = captured.Processes }) != captured;
                        targets[target.Key] = captured;
                    }
                    if (targetsChanged) ApplyRules(); return Reply.Success(true);
                case "bind":
                    var binding = Json.Read<BindRequest>(cmd.Data); Bind(binding.TargetKey, binding.ProxyId); return Reply.Success(true);
                case "bindBatch":
                    BindBatch(Json.Read<BatchBindRequest>(cmd.Data)); return Reply.Success(true);
                case "reportWindowless": ReportWindowless(Json.Read<string[]>(cmd.Data)); return Reply.Success(true);
                case "setAutoProxy":
                    SetAutoProxy(Json.Read<AutoProxyRule>(cmd.Data)); return Reply.Success(true);
                case "setGlobalProxy":
                    await SetGlobalProxy(Json.Read<GlobalProxySettings>(cmd.Data), ct); return Reply.Success(true);
                case "bindProcess":
                    var request = Json.Read<ProcessRequest>(cmd.Data); var process = ProcessCatalog.List().FirstOrDefault(t => t.Processes.Any(p => p.Pid == request.Pid)) ?? throw new InvalidOperationException("找不到程序。");
                    ValidateTarget(process); targets[process.Key] = process; BindBatch(new([new(process, request.ProxyId, false, request.IncludeChildren)]));
                    return Reply.Success(true);
                case "enable":
                    var enabled = GetBinding(cmd);
                    if (enabled.Kind == "Sandbox") throw new InvalidOperationException("請由「沙盒多開」啟動或停止實例。");
                    if (enabled.Kind == "Browser") throw new InvalidOperationException("請由「瀏覽器多開」啟動或關閉實例。");
                    EnsureEngine();
                    // Already playing through this node: check the node without touching the connection.
                    bool playingNow = enabled.Enabled && !conflicts.Contains(enabled.TargetKey) && BindingNetworkReady(enabled) && enabled.Processes.Concat(enabled.Descendants).Any(p => LdPlayer.Identity(p.Pid) == p);
                    // Quarantine before probing/launching; a failed test leaves this target blocked.
                    if (!playingNow) { enabled.Enabled = false; ApplyRules(); }
                    var checkedProxy = await Probe(FindProxy(enabled.ProxyId), ct);
                    if (playingNow) {
                        if (!checkedProxy.Ready) throw new InvalidOperationException("這次檢測未通過 TCP／UDP 實測；既有連線保留，並會在背景重新檢測。");
                        return Reply.Success(true);
                    }
                    if (!checkedProxy.Ready) { store.Save(config); throw new InvalidOperationException("代理 TCP／UDP 尚未通過實測，實例保持封鎖。"); }
                    if (ExitRepeated(enabled.TargetKey, enabled.ProxyId)) { store.Save(config); throw new InvalidOperationException("與另一個綁定實例共用出口 IP，請改用不同代理。"); }
                    if (conflicts.Contains(enabled.TargetKey)) throw new InvalidOperationException("多個實例共用無法區分的程序，不支援獨立分流；目前保持封鎖。");
                    enabled.Enabled = true; enabled.AutoPaused = false; store.Save(config); ApplyRules(); return Reply.Success(true);
                case "pause": var paused = GetBinding(cmd); if (paused.Kind == "Browser") throw new InvalidOperationException("請由「瀏覽器多開」關閉實例。"); if (paused.Kind == "Sandbox") { PauseSandbox(config.SandboxInstances.Single(p => p.TargetKey == paused.TargetKey).Id); return Reply.Success(true); } paused.Enabled = false; paused.AutoPaused = true; ApplyRules(); store.Save(config); Log("已暫停並保留實例封鎖。"); return Reply.Success(true);
                case "unbind":
                    var unbind = GetBinding(cmd);
                    if (unbind.Kind == "Sandbox") throw new InvalidOperationException("請先在「沙盒多開」停止實例，再移除。");
                    if (unbind.Kind == "Browser") throw new InvalidOperationException("請由「瀏覽器多開」移除瀏覽器實例。");
                    unbind.Enabled = false; ApplyRules();
                    if (unbind.AutoManaged) { if (!config.AutoExcludedTargets.Contains(unbind.TargetKey)) config.AutoExcludedTargets.Add(unbind.TargetKey); automaticUnassigned.Add(unbind.TargetKey); }
                    config.Bindings.Remove(unbind); ApplyRules(); store.Save(config); Log("已解除綁定，恢復原有網路；本目標不會被目前自動規則再次加入。"); return Reply.Success(true);
                case "setLdPath":
                    string path = Json.Read<string>(cmd.Data); ValidateConsole(path); config.LdConsole = Path.GetFullPath(path); store.Save(config); return Reply.Success(true);
                case "getLdPath": return Reply.Success(config.LdConsole);
                default: return Reply.Failure("不支援的服務命令。");
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            string message = ex is DllNotFoundException ? "缺少原生核心或依賴檔案。" : ex is FormatException ? "輸入格式錯誤，請檢查代理欄位。" : ex is OperationCanceledException ? "操作逾時或已取消。" : ex.Message;
            // Exceptions from upstream/network do not include the submitted credential text.
            Log(message); return Reply.Failure(message);
        }
        finally { ReleaseGate(); }
    }
    private ProxyProfile FindProxy(Guid id) => config.Proxies.FirstOrDefault(p => p.Id == id) ?? throw new InvalidOperationException("找不到代理。");
    private InstanceBinding GetBinding(Command cmd) => config.Bindings.FirstOrDefault(b => b.TargetKey == Json.Read<TargetRequest>(cmd.Data).TargetKey) ?? throw new InvalidOperationException("此目標尚未綁定代理。");
    private void Bind(string key, Guid proxy)
    {
        if (!targets.TryGetValue(key, out var target)) throw new InvalidOperationException("請先重新整理實例。");
        BindBatch(new([new(target, proxy, false)]));
    }
    private void BindBatch(BatchBindRequest request)
    {
        if (request.Items.Any(i => i.Target.Kind == "Sandbox" || config.SandboxInstances.Any(p => p.TargetKey == i.Target.Key || p.ProxyId == i.ProxyId)))
            throw new InvalidOperationException("沙盒實例的節點請在「沙盒多開」調整，不能分配給其他窗口。");
        if (request.Items.Any(i => i.Target.Kind == "Browser" || IsBrowserTarget(i.Target.Key) || config.BrowserInstances.Any(p => p.ProxyId == i.ProxyId)))
            throw new InvalidOperationException("瀏覽器實例的節點請在「瀏覽器多開」調整，不能分配給其他窗口。");
        RefreshBindingChildren();
        request = new(request.Items.Select(i => i with { Target = CaptureEmulatorIdentity(ResolveHandoffTarget(i)) }).ToArray());
        var next = AssignmentPlanner.Prepare(config.Bindings, config.Proxies, request);
        ProxyOwnershipLedger.From(config with{Bindings=next},vmwareRuntime).ValidateBindings(next);
        foreach (var item in request.Items) {
            ValidateTarget(item.Target);
            if (item.Target.Kind == "LDPlayer" && !LdPlayer.IsNat(item.Target.Path, item.Target.Index)) throw new InvalidOperationException("此實例不是可辨識的單網卡 NAT 模式。");
        }
        EnsureEngine();
        var old = config.Bindings; var previousTargets = new Dictionary<string, TargetInstance>(targets);
        try {
            foreach (var item in request.Items) targets[item.Target.Key] = item.Target;
            config.Bindings = next; ApplyRules(); store.Save(config);
        } catch {
            config.Bindings = old; targets.Clear(); foreach (var pair in previousTargets) targets.Add(pair.Key, pair.Value);
            ApplyRules(); throw;
        }
        Log($"已分配 {request.Items.Length} 個目標／遊戲組；目前封鎖，啟用前需通過檢測。");
    }
    private TargetInstance ResolveHandoffTarget(AssignmentItem item)
    {
        var previous = config.Bindings.FirstOrDefault(b => b.TargetKey == item.Target.Key);
        if (item.Target.Kind != "Process" || !item.IncludeChildren || previous is not { Kind: "Process", IncludeChildren: true } ||
            !item.Target.Path.Equals(previous.Path, StringComparison.OrdinalIgnoreCase)) return item.Target;
        var members = previous.Processes.Concat(previous.Descendants).ToHashSet();
        if (item.Target.Processes.Length == 0 || !item.Target.Processes.All(members.Contains)) return item.Target;
        return item.Target with { Processes = previous.Processes, Running = members.Any(p => LdPlayer.Identity(p.Pid) == p && IsOwned(p.Pid)) };
    }
    // vpn: the engine the settings being applied will need; otherwise the one the current settings need.
    private void EnsureEngine(bool? vpn = null)
    {
        if (stopping) throw new InvalidOperationException("代理服務正在結束。");
        bool adapter = vpn ?? VpnWanted;
        if (started && vpnEngine != adapter) LeaveEngine();
        if (started && engineLifecycle.Healthy) {engineFailureSince=null;return;}
        if (!engineLifecycle.Present) throw new InvalidOperationException("缺少 WindowSocksNative.dll，尚未啟用代理。");
        if (adapter) {
            try { StartVpnEngine(); return; }
            catch (InvalidOperationException) when (vpn is null) { if (!GiveUpVpn()) throw; }
        }
        if (!engineLifecycle.DriverPresent) throw new InvalidOperationException("缺少官方 WinDivert.dll／WinDivert64.sys，無法攔截流量。代理尚未啟用。");
        if (!engineLifecycle.Compatible) throw new InvalidOperationException("請一併更新至 0.1.31 原生核心，舊核心不支援目前的封鎖規則。");
        globalSession.Synchronize(null, DateTimeOffset.UtcNow);
        if (started) {
            sandboxFirewall?.WithdrawPermit();
            if (engineLifecycle.ReplaceCapture(Path.Combine(AppContext.BaseDirectory, "WinDivert.dll"))) {
                sandboxFirewall?.AllowWhileHealthy();
                engineFailureSince = null; engineError = "擷取已恢復；固定路由與連線保留。"; return;
            }
            engineFailureSince ??= handoffClock();
            if (config.SandboxInstances.Any(ShouldGuardSandbox) && handoffClock() - engineFailureSince >= TimeSpan.FromSeconds(10)) {
                sandboxRecoveryRequested = true;
                config.SandboxInstances=config.SandboxInstances.Select(p=>p with{Enabled=false}).ToList();store.Save(config);
            }
            throw new InvalidOperationException($"擷取恢復失敗（{engineLifecycle.Error}）；保留原擷取 handle，沒有切換為直連。");
        }
        sandboxFirewall?.WithdrawPermit();
        if (!engineLifecycle.Start(Path.Combine(AppContext.BaseDirectory, "WinDivert.dll"))) { engineError = $"驅動啟動失敗，Windows 錯誤 {engineLifecycle.Error}。" + (engineLifecycle.Error == 433 ? "另一個使用 WinDivert 的程式還開著，驅動正在等它結束；關閉它後會自動恢復。" : ""); throw new InvalidOperationException(engineError); }
        started = true;engineFailureSince=null; engineError = "核心執行中（實機相容性須驗收）";
        sandboxFirewall?.AllowWhileHealthy();
        SyncGlobalGuard(); // takes over a block left by a crashed run at once
    }
    // Anything configured keeps the capture: enabled rules proxy, paused rules block, and instance and
    // game guards hold new processes until they are bound. With nothing configured, no packet is intercepted.
    private bool EngineNeeded =>
        config.GlobalProxy.Enabled || config.AutoProxy.Enabled || config.Bindings.Count > 0 ||
        config.SandboxInstances.Count > 0 || config.BrowserInstances.Count > 0 ||
        config.Vmware.Enabled || config.Vmware.Machines.Length > 0 && VmwarePrepared;
    // Under Gate. Closes an unneeded capture after a grace period, once no proxied connection remains,
    // then unloads the driver this program installed. EnsureEngine opens it again when a rule needs it.
    internal void StopIdleEngine(DateTimeOffset now)
    {
        if (!started) { engineIdleSince = null; return; }
        engineIdleSince ??= now;
        if (now - engineIdleSince < EngineIdleGrace) return;
        uint live = engineLifecycle.LiveFlows;
        if (live > 0) { engineError = $"沒有規則需要代理；等待 {live} 條既有代理連線結束後停止攔截。"; return; }
        sandboxFirewall?.WithdrawPermit();
        engineLifecycle.Stop();
        if (engineLifecycle.Healthy) { engineError = $"停止閒置攔截失敗（{engineLifecycle.Error}），核心保持執行。"; return; }
        started = false; engineIdleSince = null; engineFailureSince = null; engineError = EngineIdleText;
        Log("沒有任何規則或實例需要代理，已停止攔截。");
        ReleaseDriver(now);
    }
    private bool driverKept;
    private DateTimeOffset nextDriverCheck;
    // Under Gate, with the capture closed. A driver that another program still uses is taken away once that program has ended.
    private void ReleaseDriver(DateTimeOffset now)
    {
        nextDriverCheck = now.AddSeconds(30); bool before = driverKept; driverKept = false;
        try {
            if (engineLifecycle.ReleaseDriver() is not { } line) return;
            driverKept = line.EndsWith(WinDivertDriver.StillUsed, StringComparison.Ordinal);
            if (!before || !driverKept) Log(line);
        } catch (Exception ex) when (ex is not OutOfMemoryException) { Log("卸載 WinDivert 驅動未完成：" + ex.Message); }
    }
    private void ReleaseKeptDriver(DateTimeOffset now) { if (driverKept && now >= nextDriverCheck && (!started || vpnEngine)) ReleaseDriver(now); }
    private DateOnly LocalToday => DateOnly.FromDateTime(handoffClock().LocalDateTime);
    private void ReconcileGlobalExpiry()
    {
        var global = config.GlobalProxy;
        if (!global.Enabled && global.ExpiryFallbackOn is null) return;
        var date = config.Proxies.FirstOrDefault(p => p.Id == global.ProxyId)?.ExpiresOn;
        if (!global.Enabled) {
            if (global.ExpiryFallbackOn != date) {
                config.GlobalProxy = global with { ExpiryFallbackOn = null };
                childrenDirty = true;
            }
            return;
        }
        if (date is not { } expiry || expiry > LocalToday) return;
        config.GlobalProxy = global with { Enabled = false, ExpiryFallbackOn = expiry };
        try { ApplyRules(); }
        catch { config.GlobalProxy = global; throw; }
        Log(GlobalStatus());
        try { store.Save(config); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            childrenDirty = true;
            Log("已切換本地網路，將重試儲存到期狀態：" + ex.Message);
        }
    }
    private void RequireUnexpiredGlobal(ProxyProfile profile)
    {
        if (profile.ExpiresOn is { } expiry && expiry <= LocalToday)
            throw new InvalidOperationException($"此全局線路已於 {expiry:yyyy-MM-dd} 到期。請選擇有效線路或更新到期日。");
    }
    private async Task SetGlobalProxy(GlobalProxySettings settings, CancellationToken ct)
    {
        if (!settings.Enabled) {
            config.GlobalProxy = config.GlobalProxy with { Enabled = false, ExpiryFallbackOn = null };
            ApplyRules(); store.Save(config); Log("已停用全局代理；指定程序綁定繼續依原規則執行。"); return;
        }
        settings = settings with { RemoteControlExecutables = RemoteControlBypass.NormalizeCustom(settings.RemoteControlExecutables) };
        var profile = FindProxy(settings.ProxyId);
        RequireUnexpiredGlobal(profile);
        ProxyOwnershipLedger.From(config,vmwareRuntime).Require(settings.ProxyId,"global","Global");
        RejectGlobalExitConflict(settings.ProxyId);
        // Availability is a read-only preflight. A missing driver must not start
        // network probes, and must not open capture before the exit is validated.
        bool adapter = VpnChosen(settings);
        if (adapter && !engineLifecycle.VpnPresent) throw new InvalidOperationException("缺少 wintun.dll，或核心版本不支援 VPN 模式。請重新安裝 xa sk5。");
        if(!engineLifecycle.Present||!adapter&&!engineLifecycle.DriverPresent||!engineLifecycle.Compatible)
            throw new InvalidOperationException("缺少相容的 WinDivert 代理元件，請先安裝／修復元件。");
        if ((settings.BypassRemoteControl || settings.RdHostDirect) && !NativeEngine.SupportsRemoteControlBypass) throw new InvalidOperationException("遠端控制直連需要相容的背景服務與原生核心，請先更新元件。");
        // Resolve before interception, then retain this numeric address across service restarts.
        string resolved;
        if (RemoteControlBypass.PinnedAddressForPolicyChange(config.GlobalProxy, settings) is { } pinned) resolved = pinned;
        else {
            var addresses = await Dns.GetHostAddressesAsync(profile.Host, AddressFamily.InterNetwork, ct).WaitAsync(TimeSpan.FromSeconds(8), ct);
            resolved = addresses.FirstOrDefault()?.ToString() ?? throw new InvalidOperationException("此代理沒有可用的 IPv4 位址。");
        }
        // Validate the prospective exit before changing the host-wide policy.
        epochs[profile.Id] = ++epoch;
        var measured = await measureProxy(profile with { Host = resolved }, true, ct);
        RecordProbe(profile, measured);
        RejectGlobalExitConflict(profile.Id);
        RequireUnexpiredGlobal(profile);
        string unavailable = vpnUnavailable; if (adapter) { vpnUnavailable = ""; vpnFailures = 0; }
        try { EnsureEngine(adapter); }
        catch when (config.GlobalProxy.Enabled) { vpnUnavailable = unavailable; try { EnsureEngine(); } catch (Exception ex) when (ex is not OutOfMemoryException) { engineError = ex.Message; } throw; } // keep what worked before
        var previous = config.GlobalProxy;
        config.GlobalProxy = settings with { ResolvedHost = resolved, ExpiryFallbackOn = null };
        try { ConfigureProxies(); ApplyRules(); store.Save(config); }
        catch { config.GlobalProxy = previous; ConfigureProxies(); ApplyRules(); throw; }
        Log(GlobalStatus());
    }
    private void RejectGlobalExitConflict(Guid id)
    {
        // As it would be with this node as the global one, whoever uses the node today.
        if (ProxyOwnershipLedger.From(config with { GlobalProxy = new() { Enabled = true, ProxyId = id } }, vmwareRuntime).DuplicateExit(id, probes, "global"))
            throw new InvalidOperationException("全局節點與既有綁定的出口重複，未變更全局設定；請選擇其他節點。");
    }
    private void SetAutoProxy(AutoProxyRule rule)
    {
        rule = ProcessHandoffPolicy.Automatic(rule) with { Configured = true };
        AutoProxyPlanner.Validate(rule);
        if (rule.ProxyCapacities.Keys.Any(id => config.Proxies.All(p => p.Id != id)))
            throw new InvalidOperationException("線路清單已變更，請重新開啟規則設定後再儲存數量。");
        if (rule.Kind == "Emulator") { SetFixedEmulators(rule); return; }
        if (rule.Kind == "EmulatorSequence") { SetSequentialEmulators(rule); return; }
        if (!rule.Enabled) {
            foreach (var binding in config.Bindings.Where(b => b.AutoManaged)) binding.Enabled = false;
            config.AutoProxy = config.AutoProxy with { Enabled = false }; ApplyRules(); store.Save(config);
            gameObserver.SetRule(config.AutoProxy);
            autoStatus = "自動分配已暫停；原有自動綁定保持封鎖"; Log(autoStatus); return;
        }
        rule = rule with { Pattern = rule.Pattern.Trim(), ClientPath = rule.ClientPath.Trim() };
        AutoProxyPlanner.Validate(rule);
        if (rule.Kind == "LDPlayer") ValidateConsole(rule.ConsolePath);
        if (rule.Enabled) EnsureEngine();
        bool changedScope = rule.Kind != config.AutoProxy.Kind || rule.Match != config.AutoProxy.Match ||
            rule.IncludeChildren != config.AutoProxy.IncludeChildren ||
            !rule.Pattern.Equals(config.AutoProxy.Pattern, StringComparison.OrdinalIgnoreCase) ||
            !rule.ClientPath.Equals(config.AutoProxy.ClientPath, StringComparison.OrdinalIgnoreCase) ||
            !rule.ConsolePath.Equals(config.AutoProxy.ConsolePath, StringComparison.OrdinalIgnoreCase);
        // Lowering a quota does not move or disconnect existing windows.
        foreach (var binding in config.Bindings.Where(b => b.AutoManaged)) {
            if (changedScope) { binding.AutoManaged = false; binding.Enabled = false; binding.AutoPaused = true; }
            else binding.Enabled = rule.Enabled && !binding.AutoPaused;
        }
        if (changedScope) { config.AutoExcludedTargets.Clear(); config.AutoExcludedDescendants.Clear(); overflow.Clear(); }
        automaticUnassigned.Clear();
        config.AutoProxy = rule; ApplyRules(); store.Save(config);
        gameObserver.SetRule(rule);
        autoStatus = rule.Enabled ? "正在探索符合規則的目標…" : "自動分配已暫停；原有自動綁定保持封鎖";
        Log(autoStatus);
    }

    private void DiscoverAutomaticTargets()
    {
        var rule = config.AutoProxy;
        if (!rule.Enabled) return;
        if (rule.Kind == "Emulator") {
            foreach (var item in rule.EmulatorAssignments) if (!targets.ContainsKey(item.TargetKey)) {
                var binding = config.Bindings.FirstOrDefault(b => b.TargetKey == item.TargetKey);
                targets[item.TargetKey] = new(item.TargetKey, item.Name, item.Kind, item.ConsolePath, item.Index, false, []) {
                    EmulatorProcessPath = binding?.EmulatorProcessPath ?? "", EmulatorCommandHash = binding?.EmulatorCommandHash ?? ""
                };
            }
            return;
        }
        if (rule.Kind == "LDPlayer" || rule.Kind == "EmulatorSequence" && rule.EmulatorKind == "LDPlayer") {
            // Discover installed instances without executing a user-owned console as LocalSystem.
            var folder = Path.Combine(Path.GetDirectoryName(rule.ConsolePath)!, "vms");
            if (Directory.Exists(folder)) foreach (var vm in Directory.EnumerateDirectories(folder, "leidian*")) {
                if (!int.TryParse(Path.GetFileName(vm).AsSpan(7), out int index) || index < 0 || index == 99999) continue;
                var key = LdPlayer.Key(rule.ConsolePath, index);
                if (!targets.ContainsKey(key)) targets[key] = new(key, $"雷電 {index}", "LDPlayer", rule.ConsolePath, index, false, []);
            }
        }
        else if (rule.Kind == "Process") {
            var matched = ProcessCatalog.List(Path.GetFileName(rule.Pattern)).Where(t => AutoProxyPlanner.Matches(t, rule) && t.Processes.All(p => IsOwned(p.Pid))).ToArray();
            matched = SelectAutomaticRoots(matched);
            foreach (var target in matched) { ValidateTarget(target); targets[target.Key] = target; }
        }
    }

    private void DiscoverGameGroups()
    {
        var (scan, error) = gameObserver.Read();
        if (error.Length > 0) throw new InvalidOperationException(error);
        gameWarning = scan.Unmatched.Length == 0 ? "" : $" · {scan.Unmatched.Length} 個程序來源未確認，保持封鎖；請從登入器重新啟動";
        var keys = scan.Groups.Select(g => g.Key).ToHashSet();
        var expired = config.Bindings.Where(b => b.Kind == "GameGroup" && !keys.Contains(b.TargetKey)).ToArray();
        foreach (var binding in expired) config.Bindings.Remove(binding);
        foreach (string key in targets.Where(x => x.Value.Kind == "GameGroup").Select(x => x.Key).ToArray()) targets.Remove(key);
        foreach (var group in scan.Groups) {
            var target = group.Target(); targets[target.Key] = target;
            foreach (var binding in config.Bindings.Where(b => b.TargetKey == target.Key)) binding.Processes = target.Processes;
        }
        foreach (var p in scan.Unmatched) targets[$"orphan:{p.Identity.Pid}:{p.Identity.CreatedFileTime}"] = new($"orphan:{p.Identity.Pid}:{p.Identity.CreatedFileTime}",
            $"{Path.GetFileName(p.Path)} · 來源未確認", "GameOrphan", p.Path, -1, true, [p.Identity], "無法證明登入器來源，保持封鎖；請重新從登入器啟動");
        foreach (string key in targets.Where(x => x.Value.Kind == "GameOrphan" && !scan.Unmatched.Any(p => x.Value.Processes.Contains(p.Identity))).Select(x => x.Key).ToArray()) targets.Remove(key);
        bool changed = expired.Length > 0 || JsonSerializer.Serialize(config.GameGroups, Json.Options) != JsonSerializer.Serialize(scan.Groups, Json.Options);
        config.GameGroups = scan.Groups.ToList();
        if (config.AutoExcludedTargets.RemoveAll(key => key.StartsWith("game:") && !keys.Contains(key)) > 0) changed = true;
        if (changed) store.Save(config);
    }

    private TargetInstance[] SelectAutomaticRoots(TargetInstance[] candidates)
    {
        // Remember observed descendants for their entire lifetime, even after the root exits or the service restarts.
        int removed = config.AutoExcludedDescendants.RemoveAll(p => LdPlayer.Identity(p.Pid) != p);
        // A program whose starter is not known yet stays quarantined by the startup guard for this pass.
        var now = handoffClock();
        candidates = candidates.Where(t => config.Bindings.Any(b => b.TargetKey == t.Key) || !t.Processes.Any(p => lineage.Pending(p, now))).ToArray();
        var matched = candidates.SelectMany(t => t.Processes).ToHashSet();
        var roots = AutoProxyPlanner.Roots(candidates, ProcessCatalog.Parents(), LdPlayer.Identity).Where(t => !t.Processes.Any(p => lineage.StartedBy(p, matched))).ToArray();
        var rootKeys = roots.Select(t => t.Key).ToHashSet(StringComparer.Ordinal);
        var known = config.AutoExcludedDescendants.ToHashSet();
        foreach (var child in config.Bindings.Concat(overflow.Values).Where(b => b.Kind == "Process" && b.IncludeChildren).SelectMany(b => b.Descendants)) known.Add(child);
        foreach (var child in candidates.Where(t => !rootKeys.Contains(t.Key)).SelectMany(t => t.Processes)) known.Add(child);
        bool changed = removed > 0 || known.Count != config.AutoExcludedDescendants.Count;
        config.AutoExcludedDescendants = known.ToList();
        if (changed) store.Save(config);
        automaticUnassigned.Clear();
        foreach (var candidate in candidates.Where(t => config.Bindings.All(b => b.TargetKey != t.Key) && !t.Processes.Any(known.Contains))) automaticUnassigned.Add(candidate.Key);
        return roots.Where(t => !t.Processes.Any(known.Contains)).ToArray();
    }

    private void ReconcileAutomaticBindings()
    {
        var rule = config.AutoProxy;
        if (rule is not { Enabled: true, Kind: "Process" }) overflow.Clear();
        if (!rule.Enabled) return;
        if (rule.Kind == "Emulator") {
            autoStatus = $"固定窗口 {rule.EmulatorAssignments.Length} 個 · 使用 {rule.EmulatorAssignments.Select(a => a.ProxyId).Distinct().Count()} 個節點 · 不隨啟動順序變更";
            return;
        }
        if (rule.Kind == "EmulatorSequence") {
            if (config.Bindings.RemoveAll(b => b.AutoManaged && EmulatorCatalog.IsEmulator(b.Kind) && !SequentialEmulatorPlanner.IsLive(b, LdPlayer.Identity)) > 0)
                store.Save(config);
        }
        bool changed = config.Bindings.RemoveAll(b => b.AutoManaged && b.Kind == "Process" && ProcessBindingEnded(b)) > 0;
        foreach (var key in targets.Where(x => x.Value.Kind == "Process" && !x.Value.Processes.Any(p => LdPlayer.Identity(p.Pid) == p) &&
            !config.Bindings.Any(b => b.TargetKey == x.Key && b.IncludeChildren && !ProcessBindingEnded(b))).Select(x => x.Key).ToArray()) targets.Remove(key);
        if (config.AutoExcludedTargets.RemoveAll(key => key.StartsWith("pid:") && !targets.ContainsKey(key)) > 0) changed = true;
        var candidates = targets.Values.Where(t => AutoProxyPlanner.Matches(t, rule)).ToArray();
        if (rule.Kind == "Process") candidates = SelectAutomaticRoots(candidates);
        else if (rule.Kind == "EmulatorSequence") candidates = SequentialEmulatorPlanner.Candidates(candidates, rule)
            .Where(t => t.Processes.All(p => LdPlayer.Identity(p.Pid) == p && IsOwned(p.Pid)) && (t.Kind != "LDPlayer" || LdPlayer.IsNat(t.Path, t.Index))).ToArray();
        else if (rule.Kind == "LDPlayer") candidates = candidates.Where(t => LdPlayer.IsNat(t.Path, t.Index)).ToArray();
        if (rule.Kind == "Process") {
            foreach (string key in overflow.Keys.Where(k => config.Bindings.Any(b => b.TargetKey == k) || config.AutoExcludedTargets.Contains(k) || ProcessBindingEnded(overflow[k])).ToArray()) overflow.Remove(key);
            // The launcher is gone but its game still waits for a place.
            candidates = [.. candidates, .. overflow.Values.Where(o => candidates.All(t => t.Key != o.TargetKey)).Select(o => new TargetInstance(o.TargetKey, o.Name, o.Kind, o.Path, -1, true, o.Processes))];
        }
        else if (rule.Kind is not ("EmulatorSequence" or "LDPlayer")) candidates = candidates.Where(t => t.Processes.Length > 0 && config.GameGroups.Any(g => g.Key == t.Key && g.ClientPath.Equals(rule.ClientPath, StringComparison.OrdinalIgnoreCase))).ToArray();
        var additions = AutoProxyPlanner.Additions(candidates, config.Bindings, config.Proxies, rule.PerProxy, config.AutoExcludedTargets, launchOrder: rule.Kind == "EmulatorSequence", capacities: rule.ProxyCapacities,
            reservations: ProxyOwnershipLedger.From(config,vmwareRuntime).Entries.Where(e=>!config.Bindings.Any(b=>b.TargetKey==e.TargetKey)).Select(e=>e with{SharedProxy=false}))
            .Select(item => item with { IncludeChildren = item.Target.Kind == "Process" && rule.IncludeChildren }).ToArray();
        if (additions.Length > 0) {
            var continuing = additions.Where(i => overflow.ContainsKey(i.Target.Key) && i.Target.Processes.All(p => LdPlayer.Identity(p.Pid) != p)).ToArray();
            if (continuing.Length > 0) {
                EnsureEngine();
                foreach (var item in continuing) {
                    config.Bindings.Add(overflow[item.Target.Key] with { ProxyId = item.ProxyId, SharedProxy = item.SharedProxy, Enabled = false }); targets[item.Target.Key] = item.Target;
                }
                ApplyRules(); Log($"有空位了，已接上 {continuing.Length} 個等待名額的遊戲。");
            }
            if (continuing.Length < additions.Length) BindBatch(new(additions.Except(continuing).ToArray()));
            foreach (var item in additions) {
                var binding = config.Bindings.Single(b => b.TargetKey == item.Target.Key);
                if (config.Bindings.FirstOrDefault(b => b != binding && b.AutoManaged && b.Kind == "Process" && !b.Idle && b.Descendants.Length == 0 && b.Path.Equals(binding.Path, StringComparison.OrdinalIgnoreCase)) is { } twin) {
                    int parent = ProcessCatalog.Parents().GetValueOrDefault(item.Target.Processes[0].Pid);
                    string starter = Path.GetFileName(ProcessCatalog.ImagePath(parent));
                    Log($"{Path.GetFileName(binding.Path)} 有兩個各自獨立的程序：PID {twin.Processes.FirstOrDefault().Pid} 與 PID {item.Target.Processes[0].Pid}（由 {(starter.Length > 0 ? starter : "已結束的程序")} · PID {parent} 啟動），分別分配。");
                }
                binding.AutoManaged = true; binding.IncludeChildren = rule.IncludeChildren; binding.Enabled = true; // ApplyRules blocks until fresh TCP and UDP checks pass.
            }
            changed = true;
        }
        if (rule.Kind == "Process") foreach (var t in candidates.Where(t => config.Bindings.All(b => b.TargetKey != t.Key) && !config.AutoExcludedTargets.Contains(t.Key) && !overflow.ContainsKey(t.Key))) {
            overflow[t.Key] = new() { TargetKey = t.Key, Name = t.Name, Kind = t.Kind, Path = t.Path, Processes = t.Processes, AutoManaged = true, IncludeChildren = true };
            Log($"{Path.GetFileName(t.Path)}（PID {t.Processes[0].Pid}）{OverflowStatus(t).State}。");
        }
        if (changed) store.Save(config);
        int waiting = candidates.Count(t => config.Bindings.All(b => b.TargetKey != t.Key) && !config.AutoExcludedTargets.Contains(t.Key));
        autoStatus = config.Proxies.Count == 0 ? "等待代理匯入；目前未代理" :
            (rule.Kind == "EmulatorSequence" ? "依啟動順序 · " : "") + (rule.ProxyCapacities.Count > 0 ? "依各線路數量自動分配" : $"每條線路 {rule.PerProxy} 個目標") + $" · 自動管理 {config.Bindings.Count(b => b.AutoManaged)} 個 · 容量不足／規則衝突未分配 {waiting} 個" + gameWarning;
    }
    private async Task<ProbeResult> Probe(ProxyProfile p, CancellationToken ct)
    {
        epochs[p.Id] = ++epoch;
        var endpoint = config.GlobalProxy.Enabled && p.Id == config.GlobalProxy.ProxyId ? p with { Host = config.GlobalProxy.ResolvedHost } : p;
        var result = await measureProxy(endpoint, config.GlobalProxy.Enabled, ct);
        RecordProbe(p, result); return result;
    }
    private static async Task<ProbeResult> MeasureProxy(ProxyProfile endpoint, bool remoteStunDns, CancellationToken ct)
    {
        var result = await ProxyProbe.RunAsync(endpoint, new(RemoteStunDns: remoteStunDns), ct);
        return await IpLocationLookup.EnrichAsync(endpoint, result, ct);
    }
    private async Task<ProbeResult> ProbeInBackground(Guid id, CancellationToken ct, bool onlyIfDue = false, bool tcpFirst = false, ProbeSource source = ProbeSource.OnDemand)
    {
        Task<ProbeResult> work; bool created = false;
        await Gate.WaitAsync(ct);
        try {
            var profile = FindProxy(id) with { };
            if (onlyIfDue && !health.IsDue(id, healthClock()) && probes.TryGetValue(id, out var fresh)) return fresh;
            var active = tcpFirst ? tcpProbes : activeProbes;
            if (!active.TryGetValue(id, out work!)) {
                created = true;
                long check = ++epoch; epochs[id] = check;
                activeChecks[(id, tcpFirst)] = check;
                work = MeasureInBackground(profile, config.GlobalProxy, check, tcpFirst, source, ct);
                active.Add(id, work);
            }
        } finally { ReleaseGate(); }
        // A duplicate request shares the running measurement. Cancelling a joiner
        // cannot cancel the original caller's measurement.
        return created ? await work : await work.WaitAsync(ct);
    }
    private async Task<ProbeResult> MeasureInBackground(ProxyProfile profile, GlobalProxySettings policy, long check, bool tcpFirst, ProbeSource source, CancellationToken ct)
    {
        bool entered = false, removed = false;
        try {
            await probeGate.WaitAsync(ct); entered = true;
            var endpoint = policy.Enabled && profile.Id == policy.ProxyId ? profile with { Host = policy.ResolvedHost } : profile;
            var result = await (tcpFirst ? measureTcp : measureProxy)(endpoint, policy.Enabled, ct);
            await Gate.WaitAsync(CancellationToken.None);
            try {
                ct.ThrowIfCancellationRequested();
                // A deleted/replaced node or changed global route invalidates this check.
                var current = config.Proxies.FirstOrDefault(p => p.Id == profile.Id);
                if (current is null || !CurrentCheck(profile, policy, check))
                    throw new InvalidOperationException("節點或全局代理設定已變更，請重新檢測。");
                if (result.UdpPending) {
                    probeViews[profile.Id] = result;
                    supplementalChecks[profile.Id] = check;
                    supplementalTasks.RemoveWhere(task => task.IsCompleted);
                    supplementalTasks.Add(Task.Run(() => SupplementInBackground(profile, endpoint, policy, check, result, source)));
                } else { RecordProbe(current, result, source); ApplyProbeRules(profile.Id); }
                return result;
            } finally {
                RemoveActiveCheck(profile.Id, tcpFirst, check); removed = true;
                ReleaseGate();
            }
        } finally {
            if (entered) probeGate.Release();
            // This method starts while Gate is held by ProbeInBackground, so even
            // synchronous completion cannot remove the entry before it is added.
            if (!removed) {
                await Gate.WaitAsync(CancellationToken.None);
                try { RemoveActiveCheck(profile.Id, tcpFirst, check); } finally { ReleaseGate(); }
            }
        }
    }
    private void RemoveActiveCheck(Guid id, bool tcp, long check)
    {
        if (activeChecks.GetValueOrDefault((id, tcp)) != check) return;
        (tcp ? tcpProbes : activeProbes).Remove(id); activeChecks.Remove((id, tcp));
    }
    private async Task<bool> EditProxy(EditProxyRequest request, CancellationToken ct)
    {
        var next = ProxyEditing.Prepare(config.Proxies, request);
        int index = config.Proxies.FindIndex(p => p.Id == request.ProxyId);
        var previous = config.Proxies[index]; bool changed = !ProxyImport.SameProxy(previous, next);
        var global = config.GlobalProxy;
        if (changed && global.Enabled && global.ProxyId == next.Id) {
            var addresses = await Dns.GetHostAddressesAsync(next.Host, ct);
            string resolved = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)?.ToString() ?? throw new InvalidOperationException("新節點沒有可用的 IPv4 位址。");
            global = global with { ResolvedHost = resolved };
        }
        var oldGlobal = config.GlobalProxy; config.Proxies[index] = next; config.GlobalProxy = global;
        try { store.Save(config); } catch { config.Proxies[index] = previous; config.GlobalProxy = oldGlobal; throw; }
        ReconcileGlobalExpiry();
        if (changed) {
            epochs[next.Id] = ++epoch; activeProbes.Remove(next.Id); tcpProbes.Remove(next.Id);
            activeChecks.Remove((next.Id, false)); activeChecks.Remove((next.Id, true));
            supplementalChecks.Remove(next.Id); probes.Remove(next.Id); probeViews.Remove(next.Id);
            health.Forget(next.Id);
            // Close old connections under quarantine before changing credentials or upstream.
            ApplyRules(); ConfigureProxies(); ApplyRules();
        }
        Log(changed ? "節點已修改；既有分配保留，等待重新檢測。" : "節點資料已修改。");
        return changed;
    }
    private bool CurrentCheck(ProxyProfile profile, GlobalProxySettings policy, long check) =>
        epochs.GetValueOrDefault(profile.Id) == check && policy == config.GlobalProxy &&
        config.Proxies.Any(p => p.Id == profile.Id && ProxyImport.SameProxy(p, profile));
    private async Task SupplementInBackground(ProxyProfile profile, ProxyProfile endpoint, GlobalProxySettings policy, long check, ProbeResult tcp, ProbeSource source)
    {
        bool entered = false; var ct = supplementalLifetime.Token;
        try {
            // Separate capacity keeps slow UDP/location work out of the TCP queue.
            await supplementalGate.WaitAsync(ct); entered = true;
            await Gate.WaitAsync(ct);
            try { if (!CurrentCheck(profile, policy, check)) return; } finally { ReleaseGate(); }
            var result = await supplementProxy(endpoint, tcp, policy.Enabled, ct);
            await Gate.WaitAsync(ct);
            try {
                if (!CurrentCheck(profile, policy, check) || DateTimeOffset.UtcNow - tcp.At >= ProbeTiming.HealthValidity) return;
                RecordProbe(profile, result, source); ApplyProbeRules(profile.Id);
            } finally { ReleaseGate(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException) {
            await Gate.WaitAsync(CancellationToken.None);
            try {
                if (CurrentCheck(profile, policy, check)) {
                    probeViews[profile.Id] = tcp with { UdpPending = false, At = DateTimeOffset.UtcNow, Message = "UDP／所在地補測未完成，可手動重試。" };
                    health.ScheduleSoon(profile.Id, healthClock());
                }
            } finally { ReleaseGate(); }
        }
        finally {
            if (entered) supplementalGate.Release();
            await Gate.WaitAsync(CancellationToken.None);
            try {
                if (supplementalChecks.GetValueOrDefault(profile.Id) == check) supplementalChecks.Remove(profile.Id);
                if (!ct.IsCancellationRequested && probeViews.TryGetValue(profile.Id, out var pending) && pending.CheckId == tcp.CheckId && pending.UdpPending) {
                    probeViews[profile.Id] = pending with { UdpPending = false, At = DateTimeOffset.UtcNow, Message = "補測已取消或設定變更，請重新檢測。" };
                    health.ScheduleSoon(profile.Id, healthClock());
                }
            } finally { ReleaseGate(); }
        }
    }
    private void RecordProbe(ProxyProfile p, ProbeResult result, ProbeSource source = ProbeSource.OnDemand)
    {
        probes[p.Id] = result;
        probeViews.Remove(p.Id);
        bool counted = health.Record(p.Id, result, source, healthClock());
        string note = ProxyHealth.Classify(result) switch {
            ProbeOutcome.UdpOnly => "；UDP 異常，TCP 繼續轉送",
            ProbeOutcome.Soft => "；節點可連線，僅出口檢測服務未回應，不影響轉送",
            ProbeOutcome.Hard when counted => $"；背景檢測失敗 {health.CountedFailures(p.Id)}／{ProxyHealth.BlockingFailures} 次",
            ProbeOutcome.Hard when source == ProbeSource.OnDemand => "；手動檢測不影響既有連線，將由背景重新檢測",
            ProbeOutcome.Hard => "；與上次失敗間隔過短或網路恢復中，未計入",
            _ => ""
        };
        Log($"代理「{p.Name}」檢測：TCP {result.TcpLabel}，UDP {result.UdpLabel}{note}。");
    }
    private void ApplyProbeRules(Guid id)
    {
        // An unused pool node cannot change live process/global routing. Rebuilding
        // all emulator rules here would hold up unrelated TCP result delivery.
        if (config.Bindings.Any(b => b.ProxyId == id) || config.GlobalProxy.Enabled && config.GlobalProxy.ProxyId == id || config.Vmware.Machines.Length > 0) ApplyRules();
    }
    private bool DuplicateExit(Guid id)
    {
        // A later binding must not revoke the already active host-wide route.
        if (config.GlobalProxy.Enabled && id == config.GlobalProxy.ProxyId) return false;
        return ProxyOwnershipLedger.From(config,vmwareRuntime).DuplicateExit(id,probes);
    }
    // The same for one user of the node: a browser and a game may leave from the same address.
    private bool ExitRepeated(string key, Guid id) => !(config.GlobalProxy.Enabled && id == config.GlobalProxy.ProxyId) &&
        ProxyOwnershipLedger.From(config, vmwareRuntime).DuplicateExit(id, probes, key);
    private string? ExitTwinName(string key, Guid id) => Healthy(id) && ExitRepeated(key, id) && ProxyOwnershipLedger.From(config, vmwareRuntime).ExitTwin(id, probes, key) is { } twin ? ProxyOwnershipLedger.Holder(twin) : null;
    // The node each running target already plays through. When a later check finds the same exit on another node,
    // the target that plays keeps its line and the newcomer waits.
    private readonly Dictionary<string, Guid> playing = new(StringComparer.OrdinalIgnoreCase);
    private bool ExitTaken(string key, Guid proxyId) => !(playing.TryGetValue(key, out var held) && held == proxyId) && ExitRepeated(key, proxyId);
    private bool ExitReady(string key, Guid proxyId) => Healthy(proxyId) && !ExitTaken(key, proxyId);
    private readonly Dictionary<string, bool> bindingHealth = [];
    // A node opens only after it has passed its checks. Once it carries a game, failed checks never close it again: the
    // traffic still goes to the node only, so nothing falls back to a direct connection, and it continues with the line.
    // Right after the service started nothing is known yet: the node is being checked, which is no failure.
    private const string CheckingNode = "正在檢測節點 · 已封鎖";
    private bool NodeUnchecked(Guid proxyId) => health.Status(proxyId, healthClock()).Unchecked;
    private bool Healthy(Guid proxyId) => health.CanRoute(proxyId, healthClock());
    private bool LineDown(Guid proxyId) => outages.LineDown(proxyId) || health.LineDown(proxyId);
    private string RoutingNote(Guid proxyId) => outages.ComputerDown ? " · 電腦網路中斷，自動重試中" : LineDown(proxyId) ? " · 線路中斷，自動重試中" : health.RecoveryUntil(healthClock()) is not null && probes.TryGetValue(proxyId, out var latest) && !ProxyHealth.ProxyAnswered(latest)
        ? " · 網路恢復中" : health.UdpDegraded(proxyId) ? " · UDP 異常" : "";
    private void ReportHealth(string targetKey, bool ready, Guid proxyId)
    {
        bool known = bindingHealth.TryGetValue(targetKey, out var previous);
        bindingHealth[targetKey] = ready;
        if (known ? previous == ready : ready) return;
        Log(ready ? "代理檢測恢復通過；目標恢復轉送。"
            : !probes.ContainsKey(proxyId) ? "正在檢測節點；通過前目標先維持封鎖。"
            : $"代理檢測未通過（{(probes.TryGetValue(proxyId, out var p) ? p.Message : "尚無結果")}）；目標暫停轉送並維持封鎖，未改走直連。");
    }
    private void ApplyRules()
    {
        routingPolicyRevision++;
        if (stopping) return;
        SyncEngineMode();
        if (!NativeEngine.Present) { sessions.Synchronize([], DateTimeOffset.UtcNow); globalSession.Synchronize(null, DateTimeOffset.UtcNow); return; }
        // Build then atomically replace the quarantine set; releasing a binding must release its guard too.
        var guardPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool processStartupGuard = config.AutoProxy.Enabled && config.AutoProxy.Kind == "Process";
        foreach (var sandbox in config.SandboxInstances) {
            guardPaths.Add("@dir:" + Path.TrimEndingDirectorySeparator(sandbox.WorkingDirectory) + "\\");
            guardPaths.Add("@dir:" + Path.TrimEndingDirectorySeparator(sandbox.FileRoot) + "\\");
            // The original game, opened outside its sandbox, must not play from the computer's own address. With the
            // global proxy on it leaves through the global node like every other program.
            if (!config.GlobalProxy.Enabled) guardPaths.Add("@dir:" + Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(sandbox.SourceLauncherPath)!) + "\\");
            if (ShouldGuardSandbox(sandbox)) guardPaths.Add("@box:" + sandbox.BoxName);
        }
        // A browser instance's folder stays blocked until its processes are bound to the instance's node.
        // Everything started from the Browsers folder (instances, build leftovers, removed folders) stays blocked until bound.
        if (BrowserRootOrNull is { } browserRoot && (config.BrowserInstances.Count > 0 || Directory.Exists(browserRoot))) {
            guardPaths.Add("@dir:" + Path.TrimEndingDirectorySeparator(browserRoot) + "\\");
            if (browserFinalRoot is { } finalRoot) guardPaths.Add("@dir:" + Path.TrimEndingDirectorySeparator(finalRoot) + "\\");
        }
        if (processStartupGuard) guardPaths.Add(config.AutoProxy.Pattern);
        if (config.AutoProxy.Enabled && config.AutoProxy.Kind == "GameGroup") { guardPaths.Add(config.AutoProxy.Pattern); guardPaths.Add(config.AutoProxy.ClientPath); }
        foreach (var group in config.GameGroups.Where(g => config.Bindings.Any(b => b.TargetKey == g.Key))) { guardPaths.Add(group.LauncherPath); guardPaths.Add(group.ClientPath); }
        var guardedEmulators = config.Bindings.Where(b => b.Kind == "LDPlayer").Select(b => b.Path)
            .Concat(config.AutoProxy.Enabled && config.AutoProxy.Kind == "EmulatorSequence" && config.AutoProxy.EmulatorKind == "LDPlayer" ? [config.AutoProxy.ConsolePath] : []).Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var console in guardedEmulators)
        {
            string root = Path.GetDirectoryName(console)!;
            foreach (var filename in new[] { "Ld9BoxHeadless.exe", "LdVBoxHeadless.exe" })
                foreach (string folder in new[] { root, Path.Combine(root, "LDVBox"), Path.Combine(root, "ld9box"), Path.Combine(root, "LDPlayer9"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ldplayer9box") })
                    if (File.Exists(Path.Combine(folder, filename))) guardPaths.Add(Path.Combine(folder, filename));
        }
        foreach (var b in config.Bindings.Where(b => b.Kind == "MuMu" && b.EmulatorProcessPath.Length > 0)) guardPaths.Add(b.EmulatorProcessPath);
        if (config.AutoProxy.Enabled && config.AutoProxy.Kind == "EmulatorSequence")
            foreach (var target in targets.Values.Where(t => t.Kind == "MuMu" && SequentialEmulatorPlanner.Matches(t, config.AutoProxy) && t.EmulatorProcessPath.Length > 0)) guardPaths.Add(target.EmulatorProcessPath);
        conflicts.Clear();
        var rows = new List<NativeEngine.Rule>(); var ownership = new Dictionary<ProcessIdentity, List<InstanceBinding>>();
        RefreshBindingChildren();
        foreach (var b in config.Bindings)
        {
            if (targets.TryGetValue(b.TargetKey, out var target)) {
                // Keep a stopped sequence assignment's original identity until reconciliation releases its slot.
                if (!(config.AutoProxy.Kind == "EmulatorSequence" && b.AutoManaged && !SequentialEmulatorPlanner.IsLive(b, LdPlayer.Identity))) b.Processes = target.Processes;
                if (target.Kind == "MuMu" && target.EmulatorCommandHash.Length > 0 &&
                    (b.EmulatorProcessPath != target.EmulatorProcessPath || b.EmulatorCommandHash != target.EmulatorCommandHash)) {
                    b.EmulatorProcessPath = target.EmulatorProcessPath; b.EmulatorCommandHash = target.EmulatorCommandHash; childrenDirty = true;
                }
            }
            // Retain the original identity's follow rule during handoff. A dead PID cannot route a reused PID's traffic.
            var processes = b.Processes.Concat(b.IncludeChildren ? b.Descendants : []).Distinct()
                .Where(p => LdPlayer.Identity(p.Pid) == p || b.Kind == "Process" && b.IncludeChildren && b.Processes.Contains(p)).ToArray();
            foreach (var p in processes.Where(p => IsOwned(p.Pid) && LdPlayer.Identity(p.Pid) == p ||
                b.Kind == "Process" && b.IncludeChildren && b.Processes.Contains(p) && LdPlayer.Identity(p.Pid) != p)) {
                if (!ownership.TryGetValue(p, out var list)) ownership[p] = list = []; list.Add(b);
            }
        }
        foreach (var (process, bindings) in ownership)
        {
            var b = bindings[0]; bool shared = bindings.Select(x => x.TargetKey).Distinct().Count() > 1;
            if (shared) foreach (var binding in bindings) conflicts.Add(binding.TargetKey);
            bool ready = b.Enabled && !shared && BindingNetworkReady(b);
            if (ready && b.ProxyId != Guid.Empty) playing[b.TargetKey] = b.ProxyId; else playing.Remove(b.TargetKey);
            // A binding that is not enabled yet says nothing about the node.
            if (b.ProxyId != Guid.Empty && b.Enabled) ReportHealth(b.TargetKey, ready, b.ProxyId);
            var sandbox = b.Kind == "Sandbox" ? config.SandboxInstances.FirstOrDefault(p => p.TargetKey == b.TargetKey) : null;
            rows.Add(sandbox is not null ? SandboxNetworkRules.Build(sandbox, process, nativeIds.GetValueOrDefault(b.ProxyId), b.Enabled, shared, BindingNetworkReady(b)) :
                new() { Pid = (uint)process.Pid, Created = (ulong)process.CreatedFileTime, Proxy = nativeIds[b.ProxyId], Blocked = ready ? 0u : 1u, Reserved = b.Kind == "Sandbox" ? 13u : b.IncludeChildren ? 1u : 0u });
        }
        foreach (var key in playing.Keys.Where(k => !k.StartsWith("vmware:", StringComparison.OrdinalIgnoreCase) && !ownership.Values.Any(list => list[0].TargetKey.Equals(k, StringComparison.OrdinalIgnoreCase))).ToArray()) playing.Remove(key);
        // Known unbound instances bypass the startup guard. Unknown new instances stay quarantined until identified.
        foreach (var target in targets.Values.Where(t => EmulatorCatalog.IsEmulator(t.Kind) && config.Bindings.All(b => b.TargetKey != t.Key)))
            foreach (var p in ProcessCatalog.WithChildren(target.Processes).Where(p => IsOwned(p.Pid)))
                if (!rows.Any(r => r.Pid == p.Pid)) rows.Add(new() { Pid = (uint)p.Pid, Created = (ulong)p.CreatedFileTime,
                    Blocked = config.AutoProxy.Enabled && config.AutoProxy.Kind == "EmulatorSequence" && SequentialEmulatorPlanner.Matches(target, config.AutoProxy) && !config.AutoExcludedTargets.Contains(target.Key) ? 1u : 3u });
        if (processStartupGuard) {
            // No free place: hold the launcher and whatever it starts, instead of letting the game connect from the real address.
            // The launcher's own entry stays after it exits, so a game it just started is held from its first packet.
            if (HoldsOverflow) foreach (var o in overflow.Values.Where(o => !config.AutoExcludedTargets.Contains(o.TargetKey) && config.Bindings.All(b => b.TargetKey != o.TargetKey)))
                foreach (var p in o.Processes.Concat(o.Descendants.Where(p => LdPlayer.Identity(p.Pid) == p && IsOwned(p.Pid))).Distinct())
                    if (!rows.Any(r => r.Pid == p.Pid)) rows.Add(new() { Pid = (uint)p.Pid, Created = (ulong)p.CreatedFileTime, Blocked = 1, Reserved = 1 });
            // Explicitly unbound roots (and overflow the user allowed) skip the startup guard, then follow the global fallback.
            var bypass = targets.Values.Where(t => t.Kind == "Process" && automaticUnassigned.Contains(t.Key) && (!HoldsOverflow || config.AutoExcludedTargets.Contains(t.Key)) && AutoProxyPlanner.Matches(t, config.AutoProxy) && config.Bindings.All(b => b.TargetKey != t.Key)).SelectMany(t => t.Processes)
                .Concat(config.AutoExcludedDescendants).Distinct();
            foreach (var p in bypass.Where(p => LdPlayer.Identity(p.Pid) == p && IsOwned(p.Pid)))
                if (!rows.Any(r => r.Pid == p.Pid)) rows.Add(new() { Pid = (uint)p.Pid, Created = (ulong)p.CreatedFileTime, Blocked = 3 });
        }
        // Explicitly unbound groups follow the global fallback. Unknown clients stay blocked.
        foreach (var group in config.GameGroups.Where(g => config.AutoExcludedTargets.Contains(g.Key) && config.Bindings.All(b => b.TargetKey != g.Key)))
            foreach (var p in group.Target().Processes.Where(p => LdPlayer.Identity(p.Pid) == p && IsOwned(p.Pid)))
                if (!rows.Any(r => r.Pid == p.Pid)) rows.Add(new() { Pid = (uint)p.Pid, Created = (ulong)p.CreatedFileTime, Blocked = 3 });
        var global = config.GlobalProxy;
        uint globalId = global.Enabled ? nativeIds[global.ProxyId] : 0;
        uint globalState = GlobalPolicyState();
        int applied;
        string guards = string.Join('\0', guardPaths) + "\0\0";
        if (NativeEngine.SupportsRemoteControlBypass) {
            var rdp = global.Enabled && global.BypassRemoteControl ? remoteDesktop.Read() : default;
            applied = NativeEngine.Core_ReplacePolicyEx2(rows.ToArray(), (uint)rows.Count, guards, globalId, globalState, global.BypassLan ? 1u : 0u,
                global.BypassRemoteControl || global.RdHostDirect ? 1u : 0u, RemoteControlBypass.PolicyImages(global), rdp.Pid, rdp.Created, rdp.Port);
        } else applied = NativeEngine.Core_ReplacePolicyEx(rows.ToArray(), (uint)rows.Count, guards, globalId, globalState, global.BypassLan ? 1u : 0u);
        if (applied == 0) throw new InvalidOperationException("程序規則有衝突，核心拒絕更新。");
        NativeEngine.SetDirectDnsDomains(global.Enabled && global.BypassRemoteControl ? RemoteControlBypass.DnsDomains : []);
        // Executables of everything bound outside sandboxes and browser instances (live members,
        // the bound program itself and game-group launcher/client), for the service-down block.
        SyncBindingFirewall(ownership.SelectMany(o => o.Value.Where(b => b.Kind is not ("Sandbox" or "Browser")).Select(b => (b.TargetKey, (string?)ProcessCatalog.ImagePath(o.Key.Pid))))
            .Concat(config.Bindings.Where(b => b.Kind == "Process").Select(b => (b.TargetKey, (string?)b.Path)))
            .Concat(config.Bindings.Where(b => b.Kind == "MuMu").Select(b => (b.TargetKey, (string?)b.EmulatorProcessPath)))
            .Concat(config.GameGroups.Where(g => config.Bindings.Any(b => b.TargetKey == g.Key)).SelectMany(g => new[] { (g.Key, (string?)g.LauncherPath), (g.Key, (string?)g.ClientPath) })));
        if(started&&engineLifecycle.Healthy)sandboxFirewall?.AllowWhileHealthy();
        SyncGlobalGuard(); SyncVpnRoute();
        ApplyVmwareRules(); UpdateSessions();
    }
    private void RefreshBindingChildren()
    {
        var groups = config.Bindings.Concat(overflow.Values.Where(o => config.Bindings.All(b => b.TargetKey != o.TargetKey))).Where(b => b.IncludeChildren && b.Kind == "Process").ToArray();
        foreach (var b in groups) {
            var known = b.Processes.Concat(b.Descendants).ToHashSet();
            // The native engine may see the first child packet even when the parent exits between monitor ticks.
            if (NativeEngine.Present) foreach (var p in known.ToArray()) {
                var children = new NativeEngine.Rule[1024];
                uint count = NativeEngine.Core_GetDescendants((uint)p.Pid, (ulong)p.CreatedFileTime, children, (uint)children.Length);
                foreach (var child in children.Take(checked((int)count))) known.Add(new((int)child.Pid, (long)child.Created));
            }
            // Also what it started through a program that has already exited, or under another parent's name.
            var elsewhere = config.Bindings.Concat(groups).Where(o => o != b).SelectMany(o => o.Processes.Concat(o.Descendants)).ToHashSet();
            foreach (var p in lineage.StartedFrom(known)) if (!elsewhere.Contains(p) && !verifiedSandboxMembers.Contains(p)) known.Add(p);
            var live = ProcessCatalog.WithChildren(known).Where(p => IsOwned(p.Pid) && !b.Processes.Contains(p)).OrderBy(p => p.Pid).ToArray();
            if (live.Length > 512) throw new InvalidOperationException("單一程序樹超過 512 個成員，請改用全局代理。");
            foreach (var p in live) if (!webHelpers.ContainsKey(p) && ProcessCatalog.ImagePath(p.Pid) is { Length: > 0 } image) webHelpers[p] = IdleLaunchers.WebHelper(image);
            bool playing = live.Any(p => !webHelpers.GetValueOrDefault(p));
            if (playing) gamesEnded.Remove(b.TargetKey);
            else if (IdleLaunchers.WasGame(b.Descendants.Where(p => !webHelpers.GetValueOrDefault(p)), handoffClock())) gamesEnded[b.TargetKey] = handoffClock();
            b.OnlyWebHelpers = live.Length > 0 && !playing;
            if (!b.Descendants.SequenceEqual(live)) { b.Descendants = live; childrenDirty = true; }
        }
        if (webHelpers.Count > 0) { var members = groups.SelectMany(b => b.Descendants).ToHashSet(); foreach (var p in webHelpers.Keys.Where(p => !members.Contains(p)).ToArray()) webHelpers.Remove(p); }
    }
    public async Task Tick(CancellationToken ct)
    {
        // Measured between ticks, not across Gate waits: only a timer that did not run (sleep) or a clock jump counts.
        var tickStart = healthClock();
        bool gap = lastTickEnded is { } ended && (tickStart - ended).Duration() > SchedulingGap;
        try { await TickCore(gap, ct); }
        finally { lastTickEnded = healthClock(); }
    }
    private async Task TickCore(bool gap, CancellationToken ct)
    {
        Guid[] due = [];
        await Gate.WaitAsync(ct);
        try { if (!stopping) ReconcileGlobalExpiry(); }
        finally { Gate.Release(); }
        await TickSandboxes(ct);
        await Gate.WaitAsync(ct);
        try
        {
            if (stopping || sandboxStopping) return;
            var now = healthClock();
            if (gap) BeginRecoveryLocked("背景排程中斷後恢復（可能為休眠／睡眠）", now);
            // Capture recovery runs first and never waits behind discovery or network checks.
            if (!EngineNeeded) StopIdleEngine(now);
            else if (EngineFilesPresent && (!started || NativeEngine.Core_IsRunning() == 0)) { engineIdleSince = null; try { EnsureEngine(); } catch (Exception ex) { engineError = ex.Message; } }
            else engineIdleSince = null;
            ReleaseKeptDriver(now);
            try {
                SaveNetworkEvents();
                await CompleteVmwareSetup(ct);
                DiscoverGameGroups();
                RefreshBindingChildren();
                PruneExitedProcesses();
                RefreshIdleLaunchers();
                DiscoverAutomaticTargets();
                DiscoverRestarts();
                DiscoverMuMuRestarts(); DiscoverVmware();
                ReconcileAutomaticBindings();
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { autoStatus = "自動分配／監測失敗：" + ex.Message; Log("監測失敗：" + ex.Message); }
            // Browser binding is independent of the other discovery steps: a failure there must not leave instances unbound.
            try { DiscoverBrowsers(); }
            catch (Exception ex) when (ex is not OperationCanceledException) { Log("瀏覽器實例偵測失敗：" + ex.Message); }
            var used = UsedProxies(); health.TrackUse(used, now);
            // Rules are re-applied even after a failed discovery step, so routing and health changes always reach the engine.
            try { ApplyRules(); }
            catch (Exception ex) when (ex is not OperationCanceledException) { Log("監測失敗：" + ex.Message); }
            // Every due node starts now and in parallel (probeGate bounds concurrency); results apply as each completes.
            due = TakeDueProbes(used, now);
            MaybeStartGlobalResolve(now);
            try { if (childrenDirty) { store.Save(config); childrenDirty = false; } }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log("監測失敗：" + ex.Message); }
        }
        // IDs reserved in scheduledProbes must always start, or they would never be scheduled again.
        finally { try { ReleaseGate(); } finally { StartScheduledProbes(due); } }
        if (sandboxRecoveryRequested) {
            sandboxRecoveryRequested = false;
            try { await StopSandboxesOutsideGate(ct); } catch(Exception ex) when(ex is not OutOfMemoryException) { engineError=ex.Message; }
        }
    }
    private Guid[] UsedProxies() => config.Bindings.Where(b => b.Enabled).Select(b => b.ProxyId)
        .Concat(config.GlobalProxy.Enabled ? [config.GlobalProxy.ProxyId] : [])
        .Concat(config.Vmware.Enabled ? vmwareRuntime.Select(r => r.ProxyId).Where(id => id != Guid.Empty) : [])
        .Where(id => config.Proxies.Any(p => p.Id == id)).Distinct().ToArray();
    private Guid[] TakeDueProbes(IEnumerable<Guid> used, DateTimeOffset now)
    {
        var due = used.Where(id => !scheduledProbes.Contains(id) && !activeProbes.ContainsKey(id) && !tcpProbes.ContainsKey(id) &&
            !supplementalChecks.ContainsKey(id) && health.IsDue(id, now)).ToArray();
        foreach (var id in due) scheduledProbes.Add(id);
        return due;
    }
    private void StartScheduledProbes(IEnumerable<Guid> due)
    {
        foreach (var id in due) {
            var task = Task.Run(() => RunScheduledProbe(id));
            lock (scheduledTasks) { scheduledTasks.RemoveWhere(t => t.IsCompleted); scheduledTasks.Add(task); }
        }
    }
    private async Task RunScheduledProbe(Guid id)
    {
        var ct = supplementalLifetime.Token;
        try { await ProbeInBackground(id, ct, onlyIfDue: true, source: ProbeSource.Scheduled); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException) {
            try {
                await Gate.WaitAsync(ct);
                try {
                    if (config.Proxies.Any(p => p.Id == id)) health.NoteIncomplete(id, healthClock());
                    if (!stopping) Log("背景檢測未完成：" + ex.Message);
                } finally { ReleaseGate(); }
            } catch (OperationCanceledException) { }
        }
        finally {
            await Gate.WaitAsync(CancellationToken.None);
            try { scheduledProbes.Remove(id); } finally { ReleaseGate(); }
        }
    }
    // Resume from sleep or a network change: keep verified routes for a short grace and re-check every used node now.
    public async Task NotifyNetworkInterruptionAsync(string reason, CancellationToken ct = default)
    {
        Guid[] due = [];
        await Gate.WaitAsync(ct);
        try {
            if (stopping) return;
            var now = healthClock();
            BeginRecoveryLocked(reason.Length == 0 ? "網路狀態已變更" : reason, now);
            due = TakeDueProbes(UsedProxies(), now);
            MaybeStartGlobalResolve(now);
        } finally { try { ReleaseGate(); } finally { StartScheduledProbes(due); } }
    }
    private void BeginRecoveryLocked(string reason, DateTimeOffset now)
    {
        var used = UsedProxies(); health.TrackUse(used, now);
        bool opened = health.BeginRecovery(used, now);
        nextGlobalResolve = now;
        if (opened && used.Length > 0)
            Log($"{reason}；沿用上次通過的檢測結果，並立即重新檢測 {used.Length} 個使用中的節點，未改走直連。");
    }
    // The global node address is pinned for capture; re-resolve it so a provider IP change does not break global mode.
    private void MaybeStartGlobalResolve(DateTimeOffset now)
    {
        var global = config.GlobalProxy;
        if (!global.Enabled || now < nextGlobalResolve || !globalResolve.IsCompleted) return;
        nextGlobalResolve = now + GlobalResolveInterval;
        var profile = config.Proxies.FirstOrDefault(p => p.Id == global.ProxyId);
        if (profile is null || IPAddress.TryParse(profile.Host, out _)) return;
        var node = profile with { }; string pinned = global.ResolvedHost;
        globalResolve = Task.Run(() => RefreshGlobalAddressAsync(node, pinned, supplementalLifetime.Token));
    }
    private async Task RefreshGlobalAddressAsync(ProxyProfile node, string pinned, CancellationToken ct)
    {
        IPAddress[] answers;
        try { answers = (await resolveHost(node.Host, ct)).Where(DirectDnsResolver.IsUsableNodeAddress).Distinct().ToArray(); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { answers = []; }
        if (answers.Length == 0 || answers.Any(a => a.ToString() == pinned)) {
            try { await Gate.WaitAsync(ct); } catch (OperationCanceledException) { return; }
            try {
                if (answers.Length > 0) globalResolveFailureLogged = false;
                else if (!globalResolveFailureLogged && !stopping) { Log("暫時無法重新解析全局節點位址；沿用上次可用的位址。"); globalResolveFailureLogged = true; }
            } finally { ReleaseGate(); }
            return;
        }
        // The pinned address dropped out of the answer set. A rotating DNS answer must not move a route that still works.
        if (IPAddress.TryParse(pinned, out _) && await VerifyGlobalEndpoint(node with { Host = pinned }, ct) is { } current && ProxyHealth.Classify(current) is ProbeOutcome.Ready or ProbeOutcome.UdpOnly) return;
        // Switch only to an address that passes the full TCP/UDP check, as enabling global mode requires.
        foreach (var candidate in answers.Take(3)) {
            if (await VerifyGlobalEndpoint(node with { Host = candidate.ToString() }, ct) is not { Ready: true } verified) continue;
            try { await Gate.WaitAsync(ct); } catch (OperationCanceledException) { return; }
            try {
                var global = config.GlobalProxy; var profile = config.Proxies.FirstOrDefault(p => p.Id == node.Id);
                // Anything changed meanwhile (node edited, global disabled or re-pinned) leaves the current route alone.
                if (stopping || !global.Enabled || global.ProxyId != node.Id || profile is null || !ProxyImport.SameProxy(profile, node) || global.ResolvedHost != pinned) return;
                string resolved = candidate.ToString();
                config.GlobalProxy = global with { ResolvedHost = resolved };
                try { ConfigureProxies(); RecordProbe(profile, verified with { ProxyId = profile.Id }, ProbeSource.Scheduled); ApplyRules(); store.Save(config); }
                catch (Exception ex) when (ex is not OutOfMemoryException) {
                    config.GlobalProxy = global;
                    try { ConfigureProxies(); ApplyRules(); } catch (Exception restore) when (restore is not OutOfMemoryException) { engineError = restore.Message; }
                    Log("全局節點位址更新未完成，沿用原位址：" + ex.Message); return;
                }
                globalResolveFailureLogged = globalCandidateFailureLogged = false;
                Log($"全局節點位址已變更為 {resolved}，新位址已通過 TCP／UDP 檢測；全局規則保留，未改走直連。");
                return;
            } finally { ReleaseGate(); }
        }
        try { await Gate.WaitAsync(ct); } catch (OperationCanceledException) { return; }
        try {
            if (!globalCandidateFailureLogged && !stopping) { Log("全局節點的新解析位址未通過檢測；沿用原位址並持續背景檢測。"); globalCandidateFailureLogged = true; }
        } finally { ReleaseGate(); }
    }
    // Checks a candidate endpoint without touching routing; a failure here is never recorded as node health.
    private async Task<ProbeResult?> VerifyGlobalEndpoint(ProxyProfile endpoint, CancellationToken ct)
    {
        try { await probeGate.WaitAsync(ct); } catch (OperationCanceledException) { return null; }
        try { return await measureProxy(endpoint, true, ct); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
        finally { probeGate.Release(); }
    }
    private static async Task<IPAddress[]> ResolveGlobalHost(string host, CancellationToken ct)
    {
        try {
            var system = await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, ct).WaitAsync(TimeSpan.FromSeconds(4), ct);
            if (system.Length > 0) return system;
        }
        catch (Exception ex) when (ex is SocketException or TimeoutException or IOException or ArgumentException) { }
        // Global mode may itself be blocking system DNS after the node moved; ask the configured resolvers directly.
        return await DirectDnsResolver.ResolveAsync(host, DirectDnsResolver.SystemServers(), TimeSpan.FromSeconds(3), ct);
    }
    private void PruneExitedProcesses()
    {
        // A PID+birth binding cannot apply to a future process; retaining exited roots permanently consumes IP capacity.
        var expired = config.Bindings.Where(b => b.Kind == "Process" && ProcessBindingEnded(b)).ToArray();
        foreach (var binding in expired) { config.Bindings.Remove(binding); targets.Remove(binding.TargetKey); }
        foreach (var key in targets.Where(t => t.Value.Kind == "Process" && !t.Value.Processes.Any(p => LdPlayer.Identity(p.Pid) == p) &&
            !config.Bindings.Any(b => b.TargetKey == t.Key && b.IncludeChildren && !ProcessBindingEnded(b))).Select(t => t.Key).ToArray()) targets.Remove(key);
        processHandoffGrace.Retain(config.Bindings.Select(b => b.TargetKey).Concat(overflow.Keys));
        if (expired.Length > 0) { store.Save(config); Log($"已釋放 {expired.Length} 個已結束程序的分配名額。"); }
    }
    // The desktop reports launchers without a window; the service cannot see the user's desktop.
    private void ReportWindowless(string[] keys)
    {
        var now = handoffClock(); windowless.Clear();
        foreach (string key in keys.Take(64)) if (config.Bindings.Any(b => b.TargetKey == key && IdleLaunchers.Candidate(b))) windowless[key] = now;
        RefreshIdleLaunchers();
    }
    private void RefreshIdleLaunchers()
    {
        var now = handoffClock();
        foreach (string key in gamesEnded.Keys.Where(k => config.Bindings.All(b => b.TargetKey != k)).ToArray()) gamesEnded.Remove(key);
        foreach (var b in config.Bindings) {
            // Without a recent report the launcher counts as a window again: a place is never given away on old information.
            bool idle = IdleLaunchers.IsIdle(b, windowless.TryGetValue(b.TargetKey, out var seen) && now - seen < TimeSpan.FromSeconds(30),
                gamesEnded.TryGetValue(b.TargetKey, out var ended) ? ended : null, now);
            if (idle && !b.Idle) Log($"{Path.GetFileName(b.Path)}（PID {b.Processes.FirstOrDefault().Pid}）的遊戲已關閉，登入器仍在背景；釋出名額，連線維持代理。");
            b.Idle = idle;
        }
    }
    // Games of the rule that found no free place, with their live members; an explicit unbind is the user's own choice and not one of them.
    private TargetInstance[] WithoutPlace() => config.AutoProxy is not { Enabled: true, Kind: "Process" } ? [] :
        overflow.Values.Where(o => !config.AutoExcludedTargets.Contains(o.TargetKey) && config.Bindings.All(b => b.TargetKey != o.TargetKey))
            .Select(o => new TargetInstance(o.TargetKey, o.Name, o.Kind, o.Path, -1, true, o.Processes.Concat(o.Descendants).Where(p => LdPlayer.Identity(p.Pid) == p).ToArray())).ToArray();
    private bool HoldsOverflow => !config.AutoProxy.OverflowToLocal && !config.GlobalProxy.Enabled;
    private RuntimeStatus OverflowStatus(TargetInstance target)
    {
        string reason = config.Proxies.Count == 0 ? "沒有節點" : "名額已滿";
        return HoldsOverflow ? new(target.Key, reason + " · 已封鎖", $"{reason}，為避免用真實 IP 連線，這個遊戲暫停連網。到「自動代理規則」增加可分配數量、匯入節點，或關閉不用的窗口後會自動接上。", 0, 0) :
            new(target.Key, reason + (config.GlobalProxy.Enabled ? " · 依全局代理" : " · 使用本機網路"), config.GlobalProxy.Enabled ? "依全局代理規則連線。" : "依規則設定使用本機網路，遊戲看到的是這台電腦的真實 IP。", 0, 0);
    }
    private bool ProcessBindingEnded(InstanceBinding binding)
    {
        bool live = binding.Processes.Concat(binding.IncludeChildren ? binding.Descendants : []).Any(p => LdPlayer.Identity(p.Pid) == p);
        bool waiting = processHandoffGrace.Waiting(binding.TargetKey, live, handoffClock());
        return !live && (!binding.IncludeChildren || !waiting);
    }
    private void DiscoverRestarts()
    {
        var ldBindings = config.Bindings.Where(b => b.Kind == "LDPlayer").Concat(targets.Values.Where(t => t.Kind == "LDPlayer" && config.AutoProxy.Enabled &&
            (config.AutoProxy.Kind == "LDPlayer" || config.AutoProxy.Kind == "EmulatorSequence" && SequentialEmulatorPlanner.Matches(t, config.AutoProxy))).Select(t => new InstanceBinding { TargetKey = t.Key, Name = t.Name, Kind = t.Kind, Path = t.Path, Index = t.Index, Processes = t.Processes })).DistinctBy(b => b.TargetKey).ToArray(); if (ldBindings.Length == 0) return;
        // Do not execute a user's ldconsole.exe as LocalSystem. Read-only WMI and .vbox UUIDs support discovery while the UI is absent.
        using var searcher = EmulatorProcessesPresent(["Ld9BoxHeadless.exe", "LdVBoxHeadless.exe"])
            ? new ManagementObjectSearcher("SELECT ProcessId,ExecutablePath,CommandLine FROM Win32_Process WHERE Name='Ld9BoxHeadless.exe' OR Name='LdVBoxHeadless.exe'") : null;
        using var collection = searcher?.Get();
        foreach (var b in ldBindings)
        {
            string vmFolder = Path.Combine(Path.GetDirectoryName(b.Path)!, "vms", $"leidian{b.Index}");
            var xmlFile = Directory.Exists(vmFolder) ? Directory.EnumerateFiles(vmFolder, "*.vbox").FirstOrDefault() : null;
            string uuid = xmlFile is null ? "" : System.Xml.Linq.XDocument.Load(xmlFile).Descendants().FirstOrDefault(x => x.Name.LocalName == "Machine")?.Attribute("uuid")?.Value.Trim('{', '}') ?? "";
            var found = new List<ProcessIdentity>();
            if (collection is not null) foreach (ManagementObject process in collection)
            {
                string path = (string?)process["ExecutablePath"] ?? "", command = (string?)process["CommandLine"] ?? "";
                string boxRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ldplayer9box") + Path.DirectorySeparatorChar;
                if (!path.StartsWith(Path.GetDirectoryName(b.Path)! + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && !path.StartsWith(boxRoot, StringComparison.OrdinalIgnoreCase)) continue;
                bool match = System.Text.RegularExpressions.Regex.IsMatch(command, $@"(?i)(?<![a-z0-9])leidian{b.Index}(?![a-z0-9])") || uuid.Length > 0 && command.Contains(uuid, StringComparison.OrdinalIgnoreCase);
                int pid = checked((int)(uint)process["ProcessId"]);
                if (match && IsOwned(pid) && LdPlayer.Identity(pid) is { } identity) found.Add(identity);
            }
            if (found.Count == 1) targets[b.TargetKey] = new(b.TargetKey, b.Name, b.Kind, b.Path, b.Index, true, found.ToArray());
            else if (!b.Processes.Any(p => LdPlayer.Identity(p.Pid) == p)) targets[b.TargetKey] = new(b.TargetKey, b.Name, b.Kind, b.Path, b.Index, false, [], found.Count > 1 ? "無法唯一辨識實例" : "未執行或等待辨識");
        }
    }
    private static bool EmulatorProcessesPresent(IEnumerable<string> names)
    {
        bool present = false;
        foreach (string name in names) foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(name)))
            using (process) { present = true; }
        return present;
    }
    // Reply.Success serializes to a detached JsonElement: readers never share the
    // mutable configuration collections and never wait for a slow writer.
    private void ReleaseGate() { try { PublishSnapshot(); } finally { Gate.Release(); } }
    private void PublishSnapshot() => Volatile.Write(ref cachedSnapshot,Reply.Success(GetSnapshot()));
    private Snapshot GetSnapshot()
    {
        bool running = NativeEngine.Present && NativeEngine.Core_IsRunning() != 0;
        UpdateSessions();
        var statuses = config.Bindings.Select(b => {
            var pids = b.Processes.Concat(b.IncludeChildren ? b.Descendants : []).Distinct().Where(p => LdPlayer.Identity(p.Pid) == p).ToArray();
            // A game's first connection is counted for the launcher that started it, also after that launcher has exited.
            var members = b.Kind == "GameGroup" ? config.GameGroups.FirstOrDefault(g => g.Key == b.TargetKey)?.Members.Select(m => m.Identity).ToArray() ?? pids :
                b.Kind == "Process" && b.IncludeChildren ? pids.Union(b.Processes).ToArray() : pids;
            var live = new Dictionary<ProcessIdentity, (long Sent, long Received)>(); uint tcp = 0, udp = 0;
            foreach (var p in members) if (NativeEngine.Present && !live.ContainsKey(p)) { NativeEngine.Core_GetProcessStats((uint)p.Pid, (ulong)p.CreatedFileTime, out var t, out uint pt, out uint pu); live[p] = ((long)t.Sent, (long)t.Received); tcp += pt; udp += pu; }
            var (sent, received) = BindingTraffic(b.TargetKey, live);
            string state = !running ? "核心未啟用" : conflicts.Contains(b.TargetKey) ? "共用程序，不支援分流" : !b.Enabled ? "已封鎖" : pids.Length == 0 ? b.Kind == "Process" && b.IncludeChildren ? "接續遊戲中 · 保留 IP" : "等待實例" : b.Kind == "Sandbox" && config.SandboxInstances.Any(p => p.TargetKey == b.TargetKey && p.UseLocalNetwork && p.ProxyId == Guid.Empty) ? config.GlobalProxy.Enabled ? SandboxLauncherState.FollowGlobalRunning : SandboxLauncherState.LocalRunning : ExitTaken(b.TargetKey, b.ProxyId) ? "出口重複，已封鎖" : NodeUnchecked(b.ProxyId) ? CheckingNode : !Healthy(b.ProxyId) ? "代理異常，已封鎖" : "代理執行中" + RoutingNote(b.ProxyId);
            return new RuntimeStatus(b.TargetKey, state, running ? "TCP／UDP 規則已下達；實際 IP 仍須從目標內驗證。連入時長為本次代理啟用時長；連線數為核心已建立的 TCP／UDP 關聯。" : engineError, sent, received) { TcpConnections = tcp, UdpAssociations = udp, ConnectedAt = sessions.ConnectedAt(b.TargetKey), UdpDegraded = state.StartsWith("代理執行中", StringComparison.Ordinal) && health.UdpDegraded(b.ProxyId) };
        }).Concat(WithoutPlace().Select(OverflowStatus)).ToArray();
        ForgetTraffic();
        var visibleTargets = WithoutPlace().Concat(targets.Values).Concat(config.Bindings.Select(b => new TargetInstance(b.TargetKey, b.Name, b.Kind, b.Path, b.Index,
            b.Processes.Concat(b.IncludeChildren ? b.Descendants : []).Any(p => LdPlayer.Identity(p.Pid) == p), b.Processes))).DistinctBy(t => t.Key).ToArray();
        var visibleProbes = probes.Values.Where(p => !probeViews.ContainsKey(p.ProxyId)).Concat(probeViews.Values).ToArray();
        return new(config.Proxies.Select(p => p.Redacted()).ToArray(), config.Bindings.ToArray(), visibleTargets, visibleProbes, statuses,
            new(true, NativeEngine.DriverPresent, NativeEngine.Present, running, AppReleasePackage.CurrentVersion + " 預覽版", NativeEngine.DriverPresent ? engineError : "缺少 WinDivert 驅動，未啟用攔截。", logs.ToArray()))
            { GlobalGuarded = GlobalGuarded, SupportsVpnMode = engineLifecycle.VpnPresent, VpnActive = running && vpnEngine && vpnRouted, VpnBlocker = config.GlobalProxy is { Enabled: true, VpnMode: true } ? VpnBlocker() : "", SupportsBrowserInstances = NativeEngine.SupportsSandboxGuards, BrowserInstances = config.BrowserInstances.ToArray(), BrowserStatuses = BrowserStatuses(), SupportsGlobalExpiryFallback = true, SupportsSandboxRemoval = true, SupportsSandboxLocalNetwork = NativeEngine.SupportsP0RoutingSafety, SupportsSandboxInstances = NativeEngine.SupportsSandboxGuards, SupportsSandboxSafety = NativeEngine.SupportsP0RoutingSafety, SupportsSandboxExperience = true, SandboxInstances = config.SandboxInstances.ToArray(), SandboxStatuses = SandboxStatuses(), SupportsBulkActions = true, SupportsProxyCapacities = true, SupportsIdleLaunchers = true, SupportsProcessHandoffs = NativeEngine.SupportsProcessHandoffs, SupportsVmware = NativeEngine.SupportsVmwareGateway, SupportsVmwareQuickSetup = true, SupportsVmwareLocalNetwork = NativeEngine.SupportsVmwareLocalNetwork, SupportsRuleManagement = true, Vmware = VmwareSnapshot(), SupportsProxyEditing = true, SupportsProxyExpiration = true, SupportsFixedEmulators = true, SupportsSequentialEmulators = true, SupportsRemoteControlBypass = NativeEngine.SupportsRemoteControlBypass, SupportsLowFrequencyProbes = true, SupportsTcpFirstProbes = true, AutoProxy = config.AutoProxy, AutoProxyStatus = autoStatus, GlobalProxy = config.GlobalProxy, GlobalProxyStatus = GlobalStatus(), GlobalProxyConnectedAt = globalSession.ConnectedAt, GlobalProxyRouting = config.GlobalProxy.Enabled && running && Healthy(config.GlobalProxy.ProxyId), FlowEvents = ReadNetworkEvents().TakeLast(64).ToArray(), SupportsOutageLog = true, Outages = outageLog.ToArray(), ComputerOffline = outages.ComputerDown, Unreachable = unreachable.Current(handoffClock(), WorkingNode),
              ProxyHealthStatuses = HealthStatuses(), NetworkRecoveryUntil = health.RecoveryUntil(healthClock()) + HealthToWall() };
    }
    // Health timestamps live on the monotonic clock; the window shows wall-clock times.
    private TimeSpan HealthToWall() => monotonicHealthClock ? DateTimeOffset.UtcNow - healthClock() : TimeSpan.Zero;
    private ProxyHealthStatus[] HealthStatuses()
    {
        var now = healthClock(); var offset = HealthToWall();
        return config.Proxies.Select(p => {
            var h = health.Status(p.Id, now);
            return h with { LineDown = LineDown(p.Id), LastVerified = h.LastVerified + offset, LastAnswered = h.LastAnswered + offset, NextCheck = h.NextCheck + offset };
        }).ToArray();
    }
    private uint GlobalPolicyState() => !config.GlobalProxy.Enabled ? 0u : Healthy(config.GlobalProxy.ProxyId) ? 1u : 2u;
    private string GlobalStatus()
    {
        var g = config.GlobalProxy;
        if (!g.Enabled) return g.ExpiryFallbackOn is { } day ? $"全局線路已於 {day:yyyy-MM-dd} 到期，已切換本地網路。" : "全局代理未啟用";
        string name = config.Proxies.FirstOrDefault(p => p.Id == g.ProxyId)?.Name ?? "未知節點";
        string state = !started || NativeEngine.Core_IsRunning() == 0 ? "核心未啟用" : Healthy(g.ProxyId) ? "代理執行中" + RoutingNote(g.ProxyId) : NodeUnchecked(g.ProxyId) ? "正在檢測節點，外網保持封鎖" : "代理未通過檢測，外網保持封鎖";
        string remote = !g.BypassRemoteControl ? "" : NativeEngine.SupportsRemoteControlBypass ? "遠端控制直連 · 其餘" : "遠端直連待更新核心 · ";
        return $"全局：{name} · {state} · {(vpnEngine ? "VPN 模式 · " : "")}IPv4 TCP／UDP · {(g.BypassLan ? "區網直連" : "區網也走代理")} · {remote}外網 IPv6 封鎖";
    }
    private NetworkFlowEvent[] ReadNetworkEvents() => NativeEngine.FlowEvents().Select(ToNetworkEvent).ToArray();
    private NetworkFlowEvent ToNetworkEvent(NativeEngine.FlowEvent e) => new(e.Sequence, e.Flow,
        DateTimeOffset.FromFileTime(checked((long)e.At)), new(checked((int)e.Pid), checked((long)e.Created)),
        config.Proxies.FirstOrDefault(p => nativeIds.GetValueOrDefault(p.Id) == e.Proxy)?.Endpoint ?? "未指定", e.Protocol == 6 ? "TCP" : "UDP",
        new System.Net.IPAddress(BitConverter.GetBytes(e.Source)).ToString(), checked((int)e.SourcePort),
        new System.Net.IPAddress(BitConverter.GetBytes(e.Destination)).ToString(), checked((int)e.DestinationPort), e.Stage,
        NetworkFlowEvent.StageLabel(e.Stage), e.Error, e.Sent, e.Received);
    private void SaveNetworkEvents()
    {
        var raw = NativeEngine.FlowEvents().Where(e => e.Sequence > lastEventSequence).ToArray();
        if (raw.Length == 0) return;
        NotePassiveHealth(raw);
        var rows = raw.Select(ToNetworkEvent).ToArray();
        NoteDisconnects(raw.Zip(rows));
        try {
            string file = Path.Combine(directory, "network-events.jsonl");
            if (File.Exists(file) && new FileInfo(file).Length > 2 * 1024 * 1024) File.Move(file, Path.Combine(directory, "network-events.previous.jsonl"), true);
            File.AppendAllLines(file, rows.Select(e => JsonSerializer.Serialize(e, Json.Options)));
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log("無法保存連線事件，核心規則照常執行；記憶體中仍保留最近事件。"); }
        lastEventSequence = rows[^1].Sequence;
    }
    // Passive health: repeated failures dialing a node schedule an immediate background re-check (never a direct fallback).
    private void NotePassiveHealth(IEnumerable<NativeEngine.FlowEvent> events)
    {
        var now = healthClock();
        foreach (var e in events.Where(e => ProxyHealth.IsProxyDialFailure(e.Stage) && e.Proxy != 0)) {
            var id = nativeIds.FirstOrDefault(pair => pair.Value == e.Proxy).Key;
            if (id == Guid.Empty || e.At > long.MaxValue) continue;
            if (health.NoteDialFailure(id, DateTimeOffset.FromFileTime((long)e.At), now) && config.Proxies.FirstOrDefault(p => p.Id == id) is { } profile)
                Log($"節點「{profile.Name}」連續出現連線失敗事件；已安排立即背景檢測，未改走直連。");
        }
    }
    private DiagnosticBundle GetDiagnosticBundle()
    {
        var snapshot = GetSnapshot();
        var reports = config.Bindings.Select(b => {
            var group = config.GameGroups.FirstOrDefault(g => g.Key == b.TargetKey);
            var members = group?.Members ?? b.Processes.Concat(b.IncludeChildren ? b.Descendants : []).Distinct()
                .Select(p => new GameGroupMember(p, b.Processes.Contains(p) ? b.Path : LdPlayer.Identity(p.Pid) == p ? ProcessCatalog.ImagePath(p.Pid) : "")).ToArray();
            var processes = members.Select(m => {
                bool alive = LdPlayer.Identity(m.Identity.Pid) == m.Identity;
                bool? responding = null; string title = ""; long window = 0;
                if (alive) try { using var p = Process.GetProcessById(m.Identity.Pid); responding = p.Responding; title = p.MainWindowTitle; window = p.MainWindowHandle.ToInt64(); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or ArgumentException) { }
                var traffic = new NativeEngine.Traffic(); uint tcp = 0, udp = 0;
                if (NativeEngine.Present) NativeEngine.Core_GetProcessStats((uint)m.Identity.Pid, (ulong)m.Identity.CreatedFileTime, out traffic, out tcp, out udp);
                return new DiagnosticProcess(m.Identity, m.Path, alive, responding, title, window, (long)traffic.Sent, (long)traffic.Received, (long)traffic.Dropped, tcp, udp);
            }).ToArray();
            return new DiagnosticTarget(b.TargetKey, b.Name, FindProxy(b.ProxyId).Endpoint, snapshot.Statuses.FirstOrDefault(s => s.TargetKey == b.TargetKey), probes.GetValueOrDefault(b.ProxyId), processes);
        }).ToArray();
        SaveNetworkEvents();
        string dllVersion = "未找到", hash = "", signature = "未找到";
        string driverFile = Path.Combine(AppContext.BaseDirectory, "WinDivert64.sys"), driverDll = Path.Combine(AppContext.BaseDirectory, "WinDivert.dll");
        if (File.Exists(driverDll)) dllVersion = FileVersionInfo.GetVersionInfo(driverDll).FileVersion ?? "未標示";
        if (File.Exists(driverFile)) {
            try { hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(driverFile))); DriverTrust.VerifySignature(driverFile); signature = "驗證通過"; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception) { signature = "無法確認，請使用元件診斷複查"; }
        }
        return new(DateTimeOffset.UtcNow, snapshot.Diagnostics.Version, snapshot.Diagnostics.EngineRunning, reports, ReadNetworkEvents(), logs.ToArray(),
            "只記錄程序、窗口與連線中繼資料，不含代理帳密、封包內容或遊戲帳密。上游 EOF／重設不能單獨證明是代理商或遊戲伺服器關閉；既有版本沒有事件的歷史無法補回。TCP 數不含已半關閉的連線。")
        { Outages = outageLog.ToArray(), SandboxLaunchErrors = sandboxLaunchDiagnostics.Values.ToArray(), RelayPerformance = NativeEngine.ReadRelayPerformance(), Compatibility = new("WinDivert 程序分流", NativeEngine.DriverPresent, snapshot.Diagnostics.EngineRunning, dllVersion, hash, signature,
            "本模式載入封包攔截驅動，不注入遊戲或修改遊戲檔案。Socket 關閉無法證明反作弊偵測；本模式不具備不可偵測保證。無主機驅動方向為遊戲原生代理或外部網關，需另行驗證多開分流。") };
    }
    private static void ValidateConsole(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || !new[] { "ldconsole.exe", "dnconsole.exe" }.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase) || !File.Exists(path)) throw new InvalidOperationException("請選擇本機雷電 ldconsole.exe。");
    }
    private void ValidateTarget(TargetInstance target)
    {
        var continuation = target.Kind == "Process" ? config.Bindings.FirstOrDefault(b => b.TargetKey == target.Key && b.IncludeChildren &&
            b.Processes.SequenceEqual(target.Processes) && b.Path.Equals(target.Path, StringComparison.OrdinalIgnoreCase) &&
            b.Descendants.Any(p => LdPlayer.Identity(p.Pid) == p && IsOwned(p.Pid))) : null;
        if (target.Kind == "LDPlayer") { ValidateConsole(target.Path); if (target.Index < 0 || target.Key != LdPlayer.Key(target.Path, target.Index)) throw new InvalidDataException("實例識別不符。"); }
        else if (target.Kind == "MuMu") {
            EmulatorCatalog.ValidateConsole("MuMu", target.Path);
            if (target.Index < 0 || target.Key != EmulatorCatalog.Key("MuMu", target.Path, target.Index) || target.Processes.Length > 1) throw new InvalidDataException("MuMu 實例識別不符。");
            string root = EmulatorCatalog.InstallRoot(target.Path) + Path.DirectorySeparatorChar;
            foreach (var process in target.Processes) if (!ProcessCatalog.ImagePath(process.Pid).StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("MuMu 虛擬機程序不在指定安裝位置，無法確認窗口。");
        }
        else if (target.Kind == "GameGroup") {
            var group = config.GameGroups.SingleOrDefault(g => g.Key == target.Key);
            if (group is null || !target.Path.Equals(group.LauncherPath, StringComparison.OrdinalIgnoreCase) || !target.Processes.ToHashSet().SetEquals(group.Target().Processes)) throw new InvalidDataException("遊戲組尚未由服務辨識，請重新整理。");
            foreach (var p in target.Processes) if (!ProcessCatalog.ImagePath(p.Pid).Equals(group.Members.Single(m => m.Identity == p).Path, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("遊戲組成員路徑已改變。");
        }
        else if (target.Kind != "Process") throw new InvalidDataException("不支援的目標種類。");
        foreach (var p in target.Processes) {
            if (continuation is not null && LdPlayer.Identity(p.Pid) != p) continue;
            if (LdPlayer.Identity(p.Pid) != p || !IsOwned(p.Pid)) throw new InvalidOperationException("程序已結束、身分改變，或不屬於安裝使用者。");
        }
    }
    [DllImport("kernel32.dll")] private static extern nint OpenProcess(uint access, bool inherit, int pid);
    [DllImport("advapi32.dll")] private static extern bool OpenProcessToken(nint process, uint access, out nint token);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
    private bool IsOwned(int pid)
    {
        if (LdPlayer.Identity(pid) is { } boxed && verifiedSandboxMembers.Contains(boxed)) return true;
        nint process = OpenProcess(0x1000, false, pid); if (process == 0) return false;
        try { if (!OpenProcessToken(process, 8, out var token)) return false; try { using var identity = new WindowsIdentity(token); return identity.User?.Value == OwnerSid; } finally { CloseHandle(token); } }
        finally { CloseHandle(process); }
    }
    public void Dispose() {
        supplementalLifetime.Cancel();sandboxInitialization.GetAwaiter().GetResult();Task.WhenAll(supplementalTasks).GetAwaiter().GetResult();
        Task[] scheduled; lock (scheduledTasks) scheduled = scheduledTasks.ToArray();
        try { Task.WhenAll([.. scheduled, globalResolve]).GetAwaiter().GetResult(); } catch (Exception ex) when (ex is not OutOfMemoryException) { Log("背景檢測收尾未完成：" + ex.Message); }
        if (lastWatch is not null) { SaveNetworkEvents(); foreach (var record in disconnects.Take(handoffClock(), all: true)) AddOutage(record); WriteHeartbeat(true); }
        bool sandboxesStopped=true;
        try { StopManagedSandboxes(); } catch (Exception ex) { sandboxesStopped=false;Log("停止沙盒未完成；保留核心封鎖：" + ex.Message); }
        gameObserver.Dispose(); sandboxRuntime?.Dispose(); startTrace?.Dispose();
        ReleaseBindingFirewall(); ReleaseGlobalGuard();
        sandboxFirewall?.Dispose();
        try { SuspendVmwareNetwork(); } catch (Exception ex) { Log("暫停 VMware 轉送未完成：" + ex.Message); }
        if (NativeEngine.Present && started && sandboxesStopped) {
            NativeEngine.Core_Stop(); vpnEngine = vpnRouted = false;
            // The driver stays loaded after its last handle closes; release it with the service.
            if (NativeEngine.Core_IsRunning() == 0)
                try { if (engineLifecycle.ReleaseDriver() is { } released) Log(released); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { Log("卸載 WinDivert 驅動未完成：" + ex.Message); }
        }
        supplementalLifetime.Dispose(); supplementalGate.Dispose(); probeGate.Dispose(); Gate.Dispose();
    }
}
