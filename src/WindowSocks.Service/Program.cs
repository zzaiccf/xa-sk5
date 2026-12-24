using Microsoft.Extensions.Hosting.WindowsServices;
using WindowSocks.Service;

AppDomain.CurrentDomain.UnhandledException += (_, e) => { if (e.ExceptionObject is Exception ex) ServiceErrorLog.Write("service-fatal.log", ex); };
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(options => options.ServiceName = "WindowSocks");
// A failed worker is logged (event log and ProgramData) but must not stop the host and drop every live flow.
builder.Services.Configure<HostOptions>(options => options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore);
builder.Services.AddSingleton<NetworkInterruptionSignal>();
if (WindowsServiceHelpers.IsWindowsService()) builder.Services.AddSingleton<IHostLifetime, PowerAwareServiceLifetime>();
builder.Services.AddSingleton<Controller>();
builder.Services.AddHostedService<PipeWorker>();
builder.Services.AddSingleton<IHostedService>(services => new PipeWorker(services.GetRequiredService<Controller>(), services.GetRequiredService<ILogger<PipeWorker>>(), services.GetRequiredService<IHostApplicationLifetime>(), WindowSocks.Core.PipeTransport.SandboxName));
builder.Services.AddHostedService<MonitorWorker>();
builder.Services.AddHostedService<SandboxMonitorWorker>();
builder.Services.AddHostedService<NetworkChangeWorker>();
builder.Services.AddHostedService<OutageWorker>();
await builder.Build().RunAsync();
