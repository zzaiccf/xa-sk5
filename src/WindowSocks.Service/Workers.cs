using System.IO.Pipes;
using System.Net.NetworkInformation;
using System.ServiceProcess;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Options;
using WindowSocks.Core;

namespace WindowSocks.Service;

public sealed class PipeWorker(Controller controller, ILogger<PipeWorker> logger, IHostApplicationLifetime lifetime, string? pipeName = null) : BackgroundService
{
    // One instance always listens; slow network checks get a smaller share, so snapshot/pause/stop are never starved.
    internal const int MaxHandlers = PipeTransport.ServiceInstances - 1;
    internal const int MaxSlowHandlers = 16;
    private readonly SemaphoreSlim slowSlots = new(MaxSlowHandlers, MaxSlowHandlers);
    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint pid);
    internal static bool IsSlow(string action) => action is "probe" or "probeTcp" or "probeTarget" or "checkIpPage";
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var pending = new HashSet<Task>();
        try {
            while (!stoppingToken.IsCancellationRequested)
            {
                NamedPipeServerStream? pipe = null;
                try {
                    pipe = PipeTransport.CreateServer(controller.OwnerSid, pipeName ?? PipeTransport.Name, PipeTransport.ServiceInstances);
                    await pipe.WaitForConnectionAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { pipe?.Dispose(); break; }
                catch (Exception ex) when (ex is not OutOfMemoryException) {
                    // A broken client or transient pipe error must never stop the service and drop every live flow.
                    pipe?.Dispose(); ServiceErrorLog.Write("pipe-worker-error.log", ex); logger.LogWarning(ex, "Pipe accept failed; continuing.");
                    try { await Task.Delay(TimeSpan.FromMilliseconds(500), stoppingToken); } catch (OperationCanceledException) { break; }
                    continue;
                }
                var connected = pipe;
                var task = Task.Run(() => Handle(connected, stoppingToken)); pending.RemoveWhere(t => t.IsCompleted); pending.Add(task);
                while (pending.Count >= MaxHandlers) { await Task.WhenAny(pending); pending.RemoveWhere(t => t.IsCompleted); }
            }
        } finally { await Task.WhenAll(pending); }
    }
    private async Task Handle(NamedPipeServerStream pipe, CancellationToken stoppingToken)
    {
        await using (pipe)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken); timeout.CancelAfter(TimeSpan.FromSeconds(115));
            bool stop = false, slot = false;
            try {
                var command = await PipeTransport.ReadAsync<Command>(pipe, timeout.Token);
                int? caller = GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid) ? checked((int)pid) : null;
                Reply response;
                if (pipeName == PipeTransport.SandboxName && command.Action is not ("registerSandbox" or "refreshSandboxes" or "reportSandboxLaunch" or "reportSandboxNetwork"))
                    response = Reply.Failure("沙盒通道不允許管理設定。");
                else if (IsSlow(command.Action) && !(slot = slowSlots.Wait(0)))
                    response = Reply.Failure(PipeTransport.BusyError);
                else response = await controller.Dispatch(command, timeout.Token, caller);
                stop = command.Action == "stopService" && response.Ok;
                await PipeTransport.WriteAsync(pipe, response, timeout.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or System.Text.Json.JsonException or InvalidDataException) { logger.LogDebug("Pipe ended: {Type}", ex.GetType().Name); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { ServiceErrorLog.Write("pipe-worker-error.log", ex); logger.LogWarning(ex, "Pipe request failed; continuing."); }
            finally { if (slot) slowSlots.Release(); if (stop) lifetime.StopApplication(); }
        }
    }
    public override void Dispose() { base.Dispose(); slowSlots.Dispose(); }
}
public sealed class MonitorWorker(Controller controller, ILogger<MonitorWorker> logger, IHostApplicationLifetime lifetime) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
            var next = timer.WaitForNextTickAsync(stoppingToken).AsTask(); var launcher = controller.LauncherStarted(stoppingToken);
            while (true) {
                // A launcher that just started is handled now; its first connection waits blocked until it has a node.
                if (await Task.WhenAny(next, launcher) == next) { if (!await next) break; next = timer.WaitForNextTickAsync(stoppingToken).AsTask(); }
                else { await launcher; launcher = controller.LauncherStarted(stoppingToken); }
                // One failed tick (probe timeout, WMI hiccup) must never stop rule enforcement for good:
                // a dead monitor leaves stale bindings and unassigned groups behind.
                if (stoppingToken.IsCancellationRequested) break;
                try { await controller.Tick(stoppingToken); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { logger.LogWarning(ex, "Monitoring tick failed; continuing."); }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception ex) {
            // Without Tick nothing re-checks nodes or recovers capture. Stop with an error exit code so SCM restarts
            // the service; existing protection stays fail-closed while it is down.
            ServiceErrorLog.Write("service-fatal.log", ex); logger.LogCritical(ex, "Monitoring stopped unexpectedly; stopping the service for restart.");
            Environment.ExitCode = 1; lifetime.StopApplication();
            throw;
        }
    }
}
public sealed class SandboxMonitorWorker(Controller controller,ILogger<SandboxMonitorWorker> logger):BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer=new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        while(await timer.WaitForNextTickAsync(stoppingToken)) {
            try{await controller.TickSandboxes(stoppingToken);}
            catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested){break;}
            catch(Exception ex) when(ex is not OutOfMemoryException){logger.LogWarning(ex,"Sandbox observation failed");}
        }
    }
}
// Watches the lines in use for the outage log, apart from the monitoring tick: waiting for a dead line must not delay rules.
public sealed class OutageWorker(Controller controller, ILogger<OutageWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try {
            while (await timer.WaitForNextTickAsync(stoppingToken)) {
                try { await controller.WatchConnections(stoppingToken); }
                catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException)) { logger.LogWarning(ex, "Outage watch failed; continuing."); }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
// Resume and network changes reach the controller through one coalescing queue.
public sealed class NetworkInterruptionSignal
{
    private readonly Channel<string> channel = Channel.CreateBounded<string>(new BoundedChannelOptions(32) { FullMode = BoundedChannelFullMode.DropOldest });
    public const string Resume = "系統從休眠／睡眠恢復";
    public void Raise(string reason) => channel.Writer.TryWrite(reason);
    public ChannelReader<string> Reader => channel.Reader;
}
public sealed class NetworkChangeWorker(Controller controller, NetworkInterruptionSignal signal, ILogger<NetworkChangeWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        NetworkAddressChangedEventHandler changed = (_, _) => signal.Raise("網路介面位址已變更");
        NetworkAvailabilityChangedEventHandler availability = (_, e) => signal.Raise(e.IsAvailable ? "網路已恢復連線" : "網路連線中斷");
        NetworkChange.NetworkAddressChanged += changed; NetworkChange.NetworkAvailabilityChanged += availability;
        try {
            while (await signal.Reader.WaitToReadAsync(stoppingToken)) {
                // Adapters report several changes while reconnecting; handle one burst at a time.
                await Task.Delay(TimeSpan.FromSeconds(1.5), stoppingToken);
                string reason = "";
                while (signal.Reader.TryRead(out var next)) if (reason.Length == 0 || next == NetworkInterruptionSignal.Resume) reason = next;
                try { await controller.NotifyNetworkInterruptionAsync(reason, stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception ex) when (ex is not OutOfMemoryException) { logger.LogWarning(ex, "Network change handling failed; continuing."); }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally { NetworkChange.NetworkAddressChanged -= changed; NetworkChange.NetworkAvailabilityChanged -= availability; }
    }
}
// SERVICE_CONTROL_POWEREVENT is only delivered to services that ask for it; a hidden window is not reliable in session 0.
internal sealed class PowerAwareServiceLifetime : WindowsServiceLifetime
{
    private readonly NetworkInterruptionSignal signal;
    public PowerAwareServiceLifetime(IHostEnvironment environment, IHostApplicationLifetime applicationLifetime, ILoggerFactory loggerFactory,
        IOptions<HostOptions> optionsAccessor, IOptions<WindowsServiceLifetimeOptions> windowsServiceOptionsAccessor, NetworkInterruptionSignal signal)
        : base(environment, applicationLifetime, loggerFactory, optionsAccessor, windowsServiceOptionsAccessor)
    { this.signal = signal; CanHandlePowerEvent = true; }
    // A worker that stopped the host after a fatal error reports a failure exit code, so the SCM failure actions apply.
    protected override void OnStop() { if (Environment.ExitCode != 0) ExitCode = Environment.ExitCode; base.OnStop(); }
    protected override bool OnPowerEvent(PowerBroadcastStatus powerStatus)
    {
        if (powerStatus is PowerBroadcastStatus.ResumeAutomatic or PowerBroadcastStatus.ResumeSuspend or PowerBroadcastStatus.ResumeCritical) signal.Raise(NetworkInterruptionSignal.Resume);
        return base.OnPowerEvent(powerStatus);
    }
}
internal static class ServiceErrorLog
{
    private static readonly object sync = new();
    public static void Write(string name, Exception ex)
    {
        try {
            lock (sync) {
                string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "WindowSocks");
                string path = Path.Combine(directory, name);
                if (!Directory.Exists(directory)) return;
                if (File.Exists(path) && new FileInfo(path).Length > 1024 * 1024) File.Move(path, path + ".previous", true);
                File.AppendAllText(path, DateTimeOffset.Now.ToString("O") + Environment.NewLine + ex + Environment.NewLine);
            }
        } catch (Exception logError) when (logError is IOException or UnauthorizedAccessException) { }
    }
}
