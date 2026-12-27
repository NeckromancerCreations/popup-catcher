// Real-time kernel process trace: every process start/stop, with command line, however short-lived.
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

class ProcEvent
{
    public int Opcode; // 1 start, 2 stop, 3 already running when the trace began
    public DateTime Time;
    public int Pid, Ppid, ExitCode;
    public string Image, CommandLine;
}

class EtwProcessTrace : IDisposable
{
    const string SessionName = "PopupCatcherTrace";
    const int PropsSize = 120 + 1024;
    static readonly Guid ProcessGuid = new Guid("3d6fa8d0-fe05-11d0-9dda-00c04fd7ba7c");

    delegate void RecordCallback(IntPtr record);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    static extern int StartTraceW(out ulong handle, string name, IntPtr props);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    static extern int ControlTraceW(ulong handle, string name, IntPtr props, int code);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern ulong OpenTraceW(IntPtr logfile);
    [DllImport("advapi32.dll")]
    static extern int ProcessTrace(ulong[] handles, int count, IntPtr start, IntPtr end);
    [DllImport("advapi32.dll")]
    static extern int CloseTrace(ulong handle);

    readonly Action<ProcEvent> sink;
    readonly RecordCallback callback; // held so the GC does not collect it
    ulong traceHandle;
    volatile bool stopping;
    public Action<string> Failed;

    public EtwProcessTrace(Action<ProcEvent> sink)
    {
        this.sink = sink;
        callback = OnRecord;
    }

    static IntPtr NewProps()
    {
        IntPtr p = Marshal.AllocHGlobal(PropsSize);
        Marshal.Copy(new byte[PropsSize], 0, p, PropsSize);
        Marshal.WriteInt32(p, 0, PropsSize);
        Marshal.WriteInt32(p, 116, 120); // LoggerNameOffset
        return p;
    }

    static void StopSession()
    {
        IntPtr p = NewProps();
        ControlTraceW(0, SessionName, p, 1);
        Marshal.FreeHGlobal(p);
    }

    public void Start()
    {
        StopSession(); // left over if a previous run crashed
        IntPtr p = NewProps();
        Marshal.Copy(Guid.NewGuid().ToByteArray(), 0, p + 24, 16);
        Marshal.WriteInt32(p, 40, 1);                  // QPC clock
        Marshal.WriteInt32(p, 44, 0x20000);            // WNODE_FLAG_TRACED_GUID
        Marshal.WriteInt32(p, 48, 64);                 // buffer KB
        Marshal.WriteInt32(p, 52, 16);
        Marshal.WriteInt32(p, 56, 64);
        Marshal.WriteInt32(p, 64, 0x100 | 0x02000000); // real time | system logger
        Marshal.WriteInt32(p, 68, 1);                  // flush every second
        Marshal.WriteInt32(p, 72, 1);                  // EVENT_TRACE_FLAG_PROCESS
        ulong session;
        int rc = StartTraceW(out session, SessionName, p);
        Marshal.FreeHGlobal(p);
        if (rc != 0) throw new Win32Exception(rc);

        IntPtr log = Marshal.AllocHGlobal(448);
        Marshal.Copy(new byte[448], 0, log, 448);
        IntPtr name = Marshal.StringToHGlobalUni(SessionName);
        Marshal.WriteIntPtr(log, 8, name);
        Marshal.WriteInt32(log, 28, 0x100 | 0x10000000); // real time | EVENT_RECORD
        Marshal.WriteIntPtr(log, 424, Marshal.GetFunctionPointerForDelegate(callback));
        traceHandle = OpenTraceW(log);
        int err = Marshal.GetLastWin32Error();
        Marshal.FreeHGlobal(log);
        Marshal.FreeHGlobal(name);
        if (traceHandle == ulong.MaxValue) { StopSession(); throw new Win32Exception(err); }

        Thread t = new Thread(delegate()
        {
            int r = ProcessTrace(new ulong[] { traceHandle }, 1, IntPtr.Zero, IntPtr.Zero);
            if (!stopping && Failed != null) Failed("Process tracing stopped (code " + r + ").");
        });
        t.IsBackground = true;
        t.Start();
    }

    void OnRecord(IntPtr rec)
    {
        try
        {
            byte[] g = new byte[16];
            Marshal.Copy(rec + 24, g, 0, 16);
            if (new Guid(g) != ProcessGuid) return;
            int opcode = Marshal.ReadByte(rec, 45);
            if (opcode < 1 || opcode > 3) return;
            int version = Marshal.ReadByte(rec, 42);
            int len = (ushort)Marshal.ReadInt16(rec, 86);
            byte[] d = new byte[len];
            Marshal.Copy(Marshal.ReadIntPtr(rec, 96), d, 0, len);

            ProcEvent e = new ProcEvent();
            e.Opcode = opcode;
            e.Time = DateTime.FromFileTimeUtc(Marshal.ReadInt64(rec, 16));
            e.Pid = BitConverter.ToInt32(d, 8);
            e.Ppid = BitConverter.ToInt32(d, 12);
            e.ExitCode = BitConverter.ToInt32(d, 20);
            int o = version >= 4 ? 36 : 32;
            // User SID: a zero ULONG when absent, else a 16-byte TOKEN_USER followed by the SID.
            if (BitConverter.ToInt32(d, o) == 0) o += 4;
            else o += 16 + 8 + 4 * d[o + 17];
            int z = Array.IndexOf(d, (byte)0, o);
            e.Image = Encoding.Default.GetString(d, o, z - o);
            o = z + 1;
            int s = o;
            while (o + 1 < len && (d[o] != 0 || d[o + 1] != 0)) o += 2;
            e.CommandLine = Encoding.Unicode.GetString(d, s, o - s).Trim();
            sink(e);
        }
        catch (Exception ex)
        {
            // Never let an exception cross back into native code.
            if (Failed != null) Failed("Could not read a process event: " + ex.Message);
        }
    }

    public void Dispose()
    {
        stopping = true;
        StopSession();
        if (traceHandle != 0 && traceHandle != ulong.MaxValue) CloseTrace(traceHandle);
    }
}
