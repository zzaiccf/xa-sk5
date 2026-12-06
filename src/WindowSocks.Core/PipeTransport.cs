using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace WindowSocks.Core;

public static class PipeTransport
{
    public const string Name = "WindowSocks.v1";
    public const string SandboxName = "WindowSocks.Sandbox.v1";
    public const int Limit = 1024 * 1024;
    // Service pipes keep enough instances that slow probe calls can never starve snapshot/pause/stop requests.
    public const int ServiceInstances = 32;
    // Returned when too many slow checks are already running; clients see ServiceBusyException and may retry shortly.
    public const string BusyError = "同時進行的檢測過多，請稍候再試；目前代理規則不受影響。";
    public static async Task WriteAsync<T>(Stream stream, T value, CancellationToken ct)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(value, Json.Options);
        if (data.Length > Limit) throw new IOException("訊息超過大小限制。");
        byte[] length = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(length, data.Length);
        await stream.WriteAsync(length, ct); await stream.WriteAsync(data, ct); await stream.FlushAsync(ct);
    }
    public static async Task<T> ReadAsync<T>(Stream stream, CancellationToken ct)
    {
        byte[] header = new byte[4]; await stream.ReadExactlyAsync(header, ct); int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is < 1 or > Limit) throw new IOException("無效訊息長度。");
        byte[] data = new byte[length]; await stream.ReadExactlyAsync(data, ct);
        return JsonSerializer.Deserialize<T>(data, Json.Options) ?? throw new IOException("無效訊息。");
    }
    public static async Task<T> CallAsync<T>(Command command, CancellationToken ct = default, string pipeName = Name)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(120));
        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        // During startup the registered service can be running before its control pipe listens.
        // Wait for a listener before sending a stop request, then send it exactly once.
        int connectTimeoutMs = command.Action == "stopService" ? 10000 : 1500;
        await pipe.ConnectAsync(connectTimeoutMs, timeout.Token);
        await WriteAsync(pipe, command, timeout.Token); var reply = await ReadAsync<Reply>(pipe, timeout.Token);
        if (!reply.Ok) throw reply.Error == BusyError ? new ServiceBusyException(reply.Error) : new InvalidOperationException(reply.Error);
        return Json.Read<T>(reply.Data);
    }
    public static NamedPipeServerStream CreateServer(string ownerSid, string name = Name, int maxInstances = 8)
    {
        var security = new PipeSecurity();
        foreach (var sid in new[] { ownerSid, "S-1-5-18", "S-1-5-32-544" }.Distinct()) security.AddAccessRule(new(new SecurityIdentifier(sid), PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance, AccessControlType.Allow));
        security.AddAccessRule(new(new SecurityIdentifier("S-1-5-2"), PipeAccessRights.FullControl, AccessControlType.Deny)); // network logons
        return NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, maxInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 65536, 65536, security);
    }
}
// The service rejected a slow request only because its capacity was in use; nothing failed and the request can be retried.
public sealed class ServiceBusyException(string message) : InvalidOperationException(message);
