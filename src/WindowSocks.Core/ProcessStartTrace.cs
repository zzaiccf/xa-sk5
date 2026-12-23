using System.Runtime.InteropServices;

namespace WindowSocks.Core;

/// <summary>Feeds <see cref="ProcessLineage"/> from Windows' own process-start events (administrator rights required).</summary>
/// <remarks>The event is written by the process that starts the new one, so it names the real starter even when
/// the new process claims another parent. Only starts are read; no process is opened for writing or modified.</remarks>
public sealed unsafe class ProcessStartTrace : IDisposable
{
    private const string Session = "xa-sk5-process-start";
    private const int PropertiesSize = 120, NameBytes = 256, LogfileSize = 448;
    private static readonly Guid Provider = new("22fb2cd6-0e7b-422b-a0c7-2fad1fd0e716");
    private readonly ProcessLineage lineage;
    private readonly EventCallback callback;   // Held here: Windows calls it for the lifetime of the session.
    private readonly Thread? reader;
    private readonly nint logfile;
    private ulong session, trace;
    public string Error { get; } = "";
    public bool Running => session != 0;

    public ProcessStartTrace(ProcessLineage lineage)
    {
        this.lineage = lineage; callback = OnEvent;
        StopSession();   // A service that was killed leaves its session behind.
        nint properties = Properties();
        try {
            uint error = StartTraceW(out session, Session, properties);
            if (error != 0) { session = 0; Error = $"無法讀取程序啟動紀錄（Windows 錯誤 {error}）。"; return; }
            var provider = Provider;
            error = EnableTraceEx2(session, ref provider, 1, 4, 0x10, 0, 0, 0);
            if (error == 0) {
                logfile = Marshal.AllocHGlobal(LogfileSize); new Span<byte>((void*)logfile, LogfileSize).Clear();
                Marshal.WriteIntPtr(logfile, 8, Marshal.StringToHGlobalUni(Session));
                Marshal.WriteInt32(logfile, 28, 0x10000100);   // real time, EVENT_RECORD callback
                Marshal.WriteIntPtr(logfile, 424, Marshal.GetFunctionPointerForDelegate(callback));
                trace = OpenTraceW(logfile);
                if (trace == ulong.MaxValue) error = (uint)Marshal.GetLastWin32Error();
            }
            if (error != 0) { StopSession(); session = 0; Error = $"無法接收程序啟動紀錄（Windows 錯誤 {error}）。"; return; }
            lineage.RecordingSince = DateTime.UtcNow.ToFileTimeUtc();
            reader = new Thread(() => { ulong handle = trace; ProcessTrace(&handle, 1, 0, 0); lineage.RecordingSince = null; }) { IsBackground = true, Name = "process-start-trace" };
            reader.Start();
        } finally { Marshal.FreeHGlobal(properties); }
    }
    private void OnEvent(nint record)
    {
        // An exception must not cross back into Windows.
        try {
            if (Marshal.ReadInt16(record, 40) != 1) return;   // ProcessStart
            byte version = Marshal.ReadByte(record, 42); int starter = Marshal.ReadInt32(record, 12), length = (ushort)Marshal.ReadInt16(record, 86);
            nint data = Marshal.ReadIntPtr(record, 96); int created = version >= 3 ? 12 : 4, parent = created + 8;
            if (data == 0 || length < parent + 4) return;
            // Version 3 adds sequence numbers, elevation and a variable-length SID before the image name.
            int name = version switch { 0 => 20, < 3 => 24, _ => length >= 56 ? 56 + 4 * Marshal.ReadByte(data, 49) : length }, end = name;
            while (end + 1 < length && Marshal.ReadInt16(data, end) != 0) end += 2;
            string image = end > name && end <= length ? Marshal.PtrToStringUni(data + name, (end - name) / 2) : "";
            lineage.Record(new(Marshal.ReadInt32(data), Marshal.ReadInt64(data, created)), image, starter, Marshal.ReadInt32(data, parent));
        } catch (Exception ex) when (ex is not OutOfMemoryException) { }
    }
    /// <summary>Ends the session by name, including one left by a killed service.</summary>
    public static void StopSession()
    {
        nint properties = Properties();
        try { ControlTraceW(0, Session, properties, 1); } finally { Marshal.FreeHGlobal(properties); }
    }
    private static nint Properties()
    {
        nint p = Marshal.AllocHGlobal(PropertiesSize + NameBytes); new Span<byte>((void*)p, PropertiesSize + NameBytes).Clear();
        Marshal.WriteInt32(p, 0, PropertiesSize + NameBytes); Marshal.WriteInt32(p, 40, 1); Marshal.WriteInt32(p, 44, 0x20000);
        Marshal.WriteInt32(p, 48, 64);              // buffer KB
        Marshal.WriteInt32(p, 64, 0x100 | 0x10);    // real time, flush timer in milliseconds
        Marshal.WriteInt32(p, 68, 200); Marshal.WriteInt32(p, 116, PropertiesSize);
        return p;
    }
    public void Dispose()
    {
        if (session == 0) return;
        lineage.RecordingSince = null; StopSession(); session = 0;
        if (trace != ulong.MaxValue) CloseTrace(trace);
        if (reader is not null && !reader.Join(TimeSpan.FromSeconds(3))) return;   // Still in use by Windows; leave its memory alone.
        if (logfile != 0) { Marshal.FreeHGlobal(Marshal.ReadIntPtr(logfile, 8)); Marshal.FreeHGlobal(logfile); }
    }
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void EventCallback(nint record);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern uint StartTraceW(out ulong handle, string name, nint properties);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern uint ControlTraceW(ulong handle, string name, nint properties, uint control);
    [DllImport("advapi32.dll")] private static extern uint EnableTraceEx2(ulong handle, ref Guid provider, uint control, byte level, ulong any, ulong all, uint timeout, nint parameters);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ulong OpenTraceW(nint logfile);
    [DllImport("advapi32.dll")] private static extern uint ProcessTrace(ulong* handles, uint count, nint start, nint end);
    [DllImport("advapi32.dll")] private static extern uint CloseTrace(ulong handle);
}
