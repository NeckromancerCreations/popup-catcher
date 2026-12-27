// Turns raw process events + window sightings into "a console popped up and this is what it did".
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

public class Child
{
    public string Program { get; set; }
    public string CommandLine { get; set; }
    public int Depth { get; set; }
}

public class Popup
{
    public DateTime Start { get; set; }      // UTC
    public DateTime? End { get; set; }
    public string Program { get; set; }
    public string CommandLine { get; set; }
    public int Pid { get; set; }
    public int? ExitCode { get; set; }
    public bool Visible { get; set; }
    public bool HandedOff { get; set; }      // Windows Terminal was started to host it
    public bool Guessed { get; set; }        // window matched by timing, not by process id
    public string WindowTitle { get; set; }
    public List<string> LaunchedBy { get; set; } // nearest parent first
    public List<Child> Ran { get; set; }
    internal int ConhostPid;
    internal bool Notified, Saved, FromHistory;

    public Popup() { LaunchedBy = new List<string>(); Ran = new List<Child>(); }

    public double? Seconds { get { return End.HasValue ? (double?)(End.Value - Start).TotalSeconds : null; } }

    public string StillOpen { get { return FromHistory ? "unknown" : "still open"; } } // recording stopped before it closed

    public string Launcher { get { return LaunchedBy.Count > 0 ? LaunchedBy[0].Split('\n')[0] : "unknown (already closed)"; } }

    public string Decoded { get { return Decode(CommandLine); } }

    // PowerShell -EncodedCommand is base64 UTF-16; show it in the clear.
    public static string Decode(string cmd)
    {
        Match m = Regex.Match(cmd ?? "", @"\s[-/]e(?:c|n\w*)?\s+""?([A-Za-z0-9+/=]{8,})", RegexOptions.IgnoreCase);
        if (!m.Success || cmd.IndexOf("powershell", StringComparison.OrdinalIgnoreCase) < 0 && cmd.IndexOf("pwsh", StringComparison.OrdinalIgnoreCase) < 0) return null;
        try { return Encoding.Unicode.GetString(Convert.FromBase64String(m.Groups[1].Value)); }
        catch (FormatException) { return null; }
    }

    public string Describe()
    {
        StringBuilder b = new StringBuilder();
        b.AppendLine(Program + (Visible ? " popped up a window" : " ran in the background (no window seen)"));
        b.AppendLine("When:       " + Start.ToLocalTime().ToString("ddd MMM d yyyy, h:mm:ss.fff tt"));
        b.AppendLine("Lasted:     " + (Seconds.HasValue ? Seconds.Value.ToString("0.00") + " seconds" : StillOpen));
        if (ExitCode.HasValue) b.AppendLine("Exit code:  " + ExitCode + (ExitCode == 0 ? " (normal)" : ""));
        if (!string.IsNullOrEmpty(WindowTitle)) b.AppendLine("Title:      " + WindowTitle);
        if (Guessed) b.AppendLine("Note:       opened in Windows Terminal; matched to this program by timing, so it is a best guess.");
        b.AppendLine().AppendLine("COMMAND").AppendLine("  " + CommandLine);
        if (Decoded != null) b.AppendLine().AppendLine("DECODED POWERSHELL (it was encoded)").AppendLine("  " + Decoded);
        b.AppendLine().AppendLine("PROGRAMS IT RAN");
        if (Ran.Count == 0) b.AppendLine("  none (built-in commands inside the shell don't show up here)");
        foreach (Child c in Ran) b.AppendLine(new string(' ', 2 + 2 * c.Depth) + c.Program + "   " + c.CommandLine);
        b.AppendLine().AppendLine("WHO LAUNCHED IT (nearest first)");
        if (LaunchedBy.Count == 0) b.AppendLine("  unknown (the launcher had already closed)");
        for (int i = 0; i < LaunchedBy.Count; i++) b.AppendLine("  " + (i + 1) + ". " + LaunchedBy[i].Replace("\n", "\r\n     "));
        return b.ToString();
    }
}

class Proc
{
    public int Pid;
    public DateTime Start;
    public string Image, CommandLine;
    public Proc Parent;
    public Popup Group;   // the console whose activity this process belongs to
    public int Depth;
    public int? ExitCode;
    public DateTime? Ended;
}

class Sighting { public DateTime Time; public int Pid; public bool Terminal; public string Title; }

class Tracker
{
    readonly Dictionary<int, Proc> procs = new Dictionary<int, Proc>();
    readonly Dictionary<int, Popup> byConhost = new Dictionary<int, Popup>();
    readonly List<Popup> recent = new List<Popup>();
    readonly List<Sighting> sightings = new List<Sighting>();
    public readonly ConcurrentQueue<ProcEvent> Events = new ConcurrentQueue<ProcEvent>();
    public Action<Popup> Changed = delegate { };

    // Processes that were running before us, so launchers get names.
    public void Snapshot()
    {
        Dictionary<int, int> parents = new Dictionary<int, int>();
        using (ManagementObjectSearcher q = new ManagementObjectSearcher("SELECT ProcessId,ParentProcessId,Name,CommandLine,CreationDate FROM Win32_Process"))
        foreach (ManagementObject o in q.Get())
        {
            Proc p = new Proc();
            p.Pid = (int)(uint)o["ProcessId"];
            p.Image = (string)o["Name"];
            p.CommandLine = (string)o["CommandLine"] ?? "";
            if (o["CreationDate"] != null) p.Start = ManagementDateTimeConverter.ToDateTime((string)o["CreationDate"]).ToUniversalTime();
            procs[p.Pid] = p;
            parents[p.Pid] = (int)(uint)o["ParentProcessId"];
        }
        foreach (KeyValuePair<int, int> kv in parents)
        {
            Proc parent;
            // A parent younger than its child means the id was reused.
            if (kv.Value != kv.Key && procs.TryGetValue(kv.Value, out parent) && parent.Start <= procs[kv.Key].Start)
                procs[kv.Key].Parent = parent;
        }
    }

    public void Pump()
    {
        ProcEvent e;
        while (Events.TryDequeue(out e))
        {
            if (e.Opcode == 2) OnStop(e);
            else if (e.Opcode == 1) OnStart(e);
        }
        MatchWindows();
        DateTime old = DateTime.UtcNow.AddSeconds(-30);
        recent.RemoveAll(delegate(Popup p) { return p.End.HasValue && p.End < old; });
        List<int> dead = new List<int>();
        foreach (Proc p in procs.Values) if (p.Ended.HasValue && p.Ended < old) dead.Add(p.Pid);
        foreach (int pid in dead) procs.Remove(pid);
    }

    void OnStart(ProcEvent e)
    {
        Proc known;
        // The start-up snapshot can already hold this one.
        if (procs.TryGetValue(e.Pid, out known) && !known.Ended.HasValue && Math.Abs((known.Start - e.Time).TotalSeconds) < 1) return;
        Proc p = new Proc();
        p.Pid = e.Pid; p.Start = e.Time; p.Image = e.Image; p.CommandLine = e.CommandLine;
        procs.TryGetValue(e.Ppid, out p.Parent);
        procs[e.Pid] = p;

        // Windows starts a conhost.exe under any program that gets a new console.
        if (e.Image.Equals("conhost.exe", StringComparison.OrdinalIgnoreCase) && p.Parent != null)
        {
            // Auto-started conhosts have a \??\ path; otherwise someone ran "conhost.exe <command>" directly.
            Proc owner = p.CommandLine.StartsWith(@"\??\") ? p.Parent : p;
            Popup pop = new Popup();
            pop.Start = owner.Ended.HasValue || (e.Time - owner.Start).TotalSeconds < 2 ? owner.Start : e.Time;
            pop.Program = owner.Image;
            pop.CommandLine = owner.CommandLine;
            pop.Pid = owner.Pid;
            pop.ExitCode = owner.ExitCode;
            pop.ConhostPid = p.Pid;
            int n = 0;
            for (Proc a = owner.Parent; a != null && n < 8; a = a.Parent, n++) pop.LaunchedBy.Add(Name(a));
            owner.Group = pop;
            owner.Depth = 0;
            byConhost[p.Pid] = pop;
            recent.Add(pop);
            Changed(pop);
        }
        else if (e.Image.Equals("OpenConsole.exe", StringComparison.OrdinalIgnoreCase) && e.CommandLine.IndexOf("-Embedding", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            for (int i = recent.Count - 1; i >= 0; i--)
                if (!recent[i].HandedOff && (e.Time - recent[i].Start).TotalSeconds < 1.5) { recent[i].HandedOff = true; break; }
        }
        else if (p.Parent != null && p.Parent.Group != null)
        {
            p.Group = p.Parent.Group;
            p.Depth = p.Parent.Depth + 1;
            if (p.Group.Ran.Count < 300)
            {
                Child c = new Child();
                c.Program = p.Image; c.CommandLine = p.CommandLine; c.Depth = p.Depth - 1;
                p.Group.Ran.Add(c);
                Changed(p.Group);
            }
        }
    }

    void OnStop(ProcEvent e)
    {
        Proc p;
        if (!procs.TryGetValue(e.Pid, out p)) return;
        p.Ended = e.Time;
        p.ExitCode = e.ExitCode;
        if (p.Group != null && p.Group.Pid == p.Pid) { p.Group.ExitCode = e.ExitCode; Changed(p.Group); }
        Popup pop;
        if (byConhost.TryGetValue(e.Pid, out pop))
        {
            byConhost.Remove(e.Pid);
            pop.End = e.Time;
            Changed(pop);
        }
    }

    static string Name(Proc p)
    {
        string label = p.Image;
        if (p.Image.Equals("svchost.exe", StringComparison.OrdinalIgnoreCase))
        {
            Match m = Regex.Match(p.CommandLine, @"-s\s+(\S+)");
            if (m.Success) label = m.Groups[1].Value == "Schedule" ? "Task Scheduler (a scheduled task)" : "Windows service: " + m.Groups[1].Value;
        }
        else if (p.Image.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase)) label = "explorer.exe (desktop, Start menu or a startup item)";
        return string.IsNullOrEmpty(p.CommandLine) ? label : label + "\n" + p.CommandLine;
    }

    public void See(Sighting s) { sightings.Add(s); }

    void MatchWindows()
    {
        DateTime now = DateTime.UtcNow;
        for (int i = sightings.Count - 1; i >= 0; i--)
        {
            Sighting s = sightings[i];
            double age = (now - s.Time).TotalSeconds;
            Popup hit = null;
            foreach (Popup p in recent)
                if (!s.Terminal && (p.Pid == s.Pid || p.ConhostPid == s.Pid || Owns(p, s.Pid)) && p.Start <= s.Time.AddSeconds(1)) hit = p;
            // Windows Terminal owns its own window, so go by title, then timing, once the trace has caught up.
            if (s.Terminal && age > 2.5)
            {
                foreach (Popup p in recent)
                {
                    double gap = (s.Time - p.Start).TotalSeconds;
                    if (p.Visible || gap < -0.2 || gap > 5) continue;
                    if (hit == null || Score(s, p) >= Score(s, hit)) hit = p;
                }
                if (hit != null) hit.Guessed = true;
            }
            if (hit != null)
            {
                hit.Visible = true;
                if (!string.IsNullOrEmpty(s.Title) && s.Title != "Windows Terminal") hit.WindowTitle = s.Title;
                Changed(hit);
            }
            if (hit != null || age > 10) sightings.RemoveAt(i);
        }
    }

    bool Owns(Popup p, int pid)
    {
        Proc x;
        return procs.TryGetValue(pid, out x) && x.Group == p;
    }

    static int Score(Sighting s, Popup p) { return (p.HandedOff ? 2 : 0) + (Titled(s, p) ? 1 : 0); }

    static bool Titled(Sighting s, Popup p)
    {
        return s.Title != null && s.Title.IndexOf(System.IO.Path.GetFileNameWithoutExtension(p.Program), StringComparison.OrdinalIgnoreCase) >= 0;
    }
}

// Notices console windows the moment they appear on screen. Needs a thread with a message loop.
class WindowWatcher : IDisposable
{
    delegate void WinEventProc(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);
    [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr mod, WinEventProc cb, uint pid, uint tid, uint flags);
    [DllImport("user32.dll")] static extern bool UnhookWinEvent(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);

    readonly WinEventProc cb;
    readonly Action<Sighting> sink;
    readonly IntPtr hook;

    public WindowWatcher(Action<Sighting> sink)
    {
        this.sink = sink;
        cb = OnEvent;
        hook = SetWinEventHook(0x8002, 0x8002, IntPtr.Zero, cb, 0, 0, 0); // EVENT_OBJECT_SHOW
    }

    void OnEvent(IntPtr h, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (idObject != 0 || hwnd == IntPtr.Zero) return;
        StringBuilder c = new StringBuilder(128);
        GetClassNameW(hwnd, c, 128);
        string cls = c.ToString();
        if (cls != "ConsoleWindowClass" && cls != "CASCADIA_HOSTING_WINDOW_CLASS") return;
        Sighting s = new Sighting();
        s.Time = DateTime.UtcNow;
        s.Terminal = cls != "ConsoleWindowClass";
        GetWindowThreadProcessId(hwnd, out s.Pid);
        StringBuilder t = new StringBuilder(512);
        GetWindowTextW(hwnd, t, 512);
        s.Title = t.ToString();
        sink(s);
    }

    public void Dispose() { UnhookWinEvent(hook); }
}
