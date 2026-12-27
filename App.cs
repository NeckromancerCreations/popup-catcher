using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

[assembly: AssemblyTitle("Popup Catcher")]
[assembly: AssemblyVersion("1.0.0.0")]

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        bool first;
        using (Mutex m = new Mutex(true, "PopupCatcher.Single", out first))
        using (EventWaitHandle show = new EventWaitHandle(false, EventResetMode.AutoReset, "PopupCatcher.Show"))
        {
            if (!first) { show.Set(); return; }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            int test = args.Length == 2 && args[0] == "--test" ? int.Parse(args[1]) : 0; // record everything, quit after N seconds
            MainForm f = new MainForm(show, Array.IndexOf(args, "--tray") >= 0, test);
            Application.Run(f);
        }
    }
}

class MainForm : Form
{
    const string TaskName = "PopupCatcher";
    const double FlashSeconds = 10; // windows that close faster than this trigger a notification
    static readonly string DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PopupCatcher");
    static readonly string LogFile = Path.Combine(DataDir, "history.jsonl");
    static readonly string QuietFile = Path.Combine(DataDir, "notifications-off");
    static readonly string InstallDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PopupCatcher");

    readonly Tracker tracker = new Tracker();
    readonly EtwProcessTrace trace;
    readonly WindowWatcher watcher;
    readonly List<Popup> all = new List<Popup>();
    readonly Dictionary<Popup, ListViewItem> rows = new Dictionary<Popup, ListViewItem>();
    readonly JavaScriptSerializer json = new JavaScriptSerializer();
    readonly ListView list = new ListView();
    readonly TextBox details = new TextBox();
    readonly CheckBox showHidden = new CheckBox();
    readonly Label status = new Label();
    readonly NotifyIcon tray = new NotifyIcon();
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
    readonly EventWaitHandle showSignal;
    readonly bool testMode;
    readonly DateTime started = DateTime.UtcNow;
    readonly int testSeconds;
    bool startHidden, quitting, toldAboutTray;
    Popup lastNotified;
    volatile string problem;

    public MainForm(EventWaitHandle showSignal, bool startHidden, int testSeconds)
    {
        this.showSignal = showSignal;
        this.startHidden = startHidden;
        this.testSeconds = testSeconds;
        testMode = testSeconds > 0;
        json.MaxJsonLength = int.MaxValue;
        Directory.CreateDirectory(DataDir);
        BuildUi();
        LoadHistory();

        tracker.Changed = OnChanged;
        watcher = new WindowWatcher(tracker.See);
        trace = new EtwProcessTrace(tracker.Events.Enqueue);
        trace.Failed = delegate(string s) { problem = s; };
        try
        {
            trace.Start();
            tracker.Snapshot();
        }
        catch (Exception ex) { problem = "Not recording: " + ex.Message; }
        timer.Interval = 300;
        timer.Tick += delegate { Tick(); };
        timer.Start();
        // Being launched from a hidden or minimized program can otherwise make us start minimized.
        Shown += delegate { if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal; };
    }

    void BuildUi()
    {
        Text = "Popup Catcher";
        Font = new Font("Segoe UI", 9f);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(1000, 620);
        StartPosition = FormStartPosition.CenterScreen;
        Icon = MakeIcon();

        list.Dock = DockStyle.Fill;
        list.View = View.Details;
        list.FullRowSelect = true;
        list.HideSelection = false;
        list.MultiSelect = false;
        list.Columns.Add("When", 180);
        list.Columns.Add("Program", 120);
        list.Columns.Add("What it ran", 355);
        list.Columns.Add("Launched by", 200);
        list.Columns.Add("Lasted", 90);
        list.SelectedIndexChanged += delegate { ShowDetails(); };
        typeof(Control).GetProperty("DoubleBuffered", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(list, true, null);

        details.Dock = DockStyle.Fill;
        details.Multiline = true;
        details.ReadOnly = true;
        details.ScrollBars = ScrollBars.Vertical;
        details.BackColor = Color.White;
        details.Font = new Font("Consolas", 9.5f);
        details.Text = "Waiting for something to pop up. Click a row to see the full story.";

        SplitContainer split = new SplitContainer();
        split.Dock = DockStyle.Fill;
        split.Orientation = Orientation.Horizontal;
        split.Size = new Size(1000, 580);
        split.SplitterDistance = 270;
        split.Panel1.Controls.Add(list);
        split.Panel2.Controls.Add(details);

        FlowLayoutPanel bar = new FlowLayoutPanel();
        bar.Dock = DockStyle.Top;
        bar.AutoSize = true;
        bar.Padding = new Padding(4);
        showHidden.Text = "Also show background ones (no window)";
        showHidden.AutoSize = true;
        showHidden.Margin = new Padding(8, 8, 8, 3);
        showHidden.CheckedChanged += delegate { Rebuild(); };
        bar.Controls.Add(MakeButton("Copy details", delegate { if (details.TextLength > 0) Clipboard.SetText(details.Text); }));
        bar.Controls.Add(MakeButton("Clear history", delegate { ClearHistory(); }));
        bar.Controls.Add(showHidden);
        status.AutoSize = true;
        status.Margin = new Padding(8, 9, 3, 3);
        bar.Controls.Add(status);

        Controls.Add(split);
        Controls.Add(bar);

        ContextMenuStrip menu = new ContextMenuStrip();
        menu.Items.Add("Open", null, delegate { ShowWindow(); });
        ToolStripMenuItem notify = new ToolStripMenuItem("Notify me when something flashes");
        notify.Checked = !File.Exists(QuietFile);
        notify.Click += delegate
        {
            notify.Checked = !notify.Checked;
            if (notify.Checked) File.Delete(QuietFile); else File.WriteAllText(QuietFile, "");
        };
        menu.Items.Add(notify);
        ToolStripMenuItem auto = new ToolStripMenuItem("Start with Windows");
        auto.Click += delegate { ToggleAutostart(auto.Checked); };
        menu.Items.Add(auto);
        menu.Opening += delegate { auto.Checked = Schtasks("/Query /TN " + TaskName) == 0; };
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit", null, delegate { quitting = true; Close(); });
        tray.Icon = Icon;
        tray.Text = "Popup Catcher";
        tray.ContextMenuStrip = menu;
        tray.Visible = true;
        tray.DoubleClick += delegate { ShowWindow(); };
        tray.BalloonTipClicked += delegate { ShowWindow(); Select(lastNotified); };
    }

    static Button MakeButton(string text, EventHandler onClick)
    {
        Button b = new Button();
        b.Text = text;
        b.AutoSize = true;
        b.Click += onClick;
        return b;
    }

    static Icon MakeIcon()
    {
        using (Bitmap bmp = new Bitmap(32, 32))
        using (Graphics g = Graphics.FromImage(bmp))
        using (Pen p = new Pen(Color.LimeGreen, 3))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.FillRectangle(Brushes.Black, 1, 3, 30, 26);
            g.DrawRectangle(Pens.Gray, 1, 3, 29, 25);
            g.DrawLines(p, new Point[] { new Point(7, 10), new Point(13, 16), new Point(7, 22) });
            g.DrawLine(p, 16, 23, 25, 23);
            return Icon.FromHandle(bmp.GetHicon());
        }
    }

    protected override void SetVisibleCore(bool value)
    {
        if (startHidden && value)
        {
            startHidden = false;
            if (!IsHandleCreated) CreateHandle();
            value = false;
        }
        base.SetVisibleCore(value);
    }

    void ShowWindow()
    {
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
    }

    void Tick()
    {
        if (showSignal.WaitOne(0)) ShowWindow();
        tracker.Pump();
        foreach (Popup p in all)
        {
            if (p.Saved || !p.End.HasValue) continue;
            double since = (DateTime.UtcNow - p.End.Value).TotalSeconds;
            if (p.Visible && !p.Notified && since > 1)
            {
                p.Notified = true;
                if (p.Seconds < FlashSeconds && !File.Exists(QuietFile)) Notify(p);
            }
            if (since > 8) Save(p); // leave time for late window matches
        }
        status.Text = problem ?? "Recording";
        status.ForeColor = problem == null ? Color.Green : Color.Firebrick;
        if (testMode && (DateTime.UtcNow - started).TotalSeconds > testSeconds)
        {
            if (list.Items.Count > 0) list.Items[0].Selected = true;
            using (Bitmap shot = new Bitmap(Width, Height)) { DrawToBitmap(shot, new Rectangle(0, 0, Width, Height)); shot.Save(Path.Combine(DataDir, "test.png")); }
            quitting = true; Close(); }
    }

    void OnChanged(Popup p)
    {
        if (!all.Contains(p))
        {
            all.Add(p);
            if (all.Count > 3000)
            {
                Popup drop = all.Find(delegate(Popup x) { return x.End.HasValue && !x.Visible; }) ?? all[0];
                all.Remove(drop);
                ListViewItem gone;
                if (rows.TryGetValue(drop, out gone)) { list.Items.Remove(gone); rows.Remove(drop); }
            }
        }
        UpdateRow(p);
    }

    void UpdateRow(Popup p)
    {
        if (!p.Visible && !showHidden.Checked) return;
        ListViewItem it;
        if (!rows.TryGetValue(p, out it))
        {
            it = new ListViewItem(new string[] { "", "", "", "", "" });
            it.Tag = p;
            rows[p] = it;
            int at = 0;
            while (at < list.Items.Count && ((Popup)list.Items[at].Tag).Start > p.Start) at++;
            list.Items.Insert(at, it);
        }
        string cmd = p.Decoded ?? p.CommandLine ?? "";
        it.SubItems[0].Text = p.Start.ToLocalTime().ToString("MMM d, h:mm:ss tt");
        it.SubItems[1].Text = p.Program;
        it.SubItems[2].Text = cmd.Length > 250 ? cmd.Substring(0, 250) : cmd;
        it.SubItems[3].Text = p.Launcher;
        it.SubItems[4].Text = p.Seconds.HasValue ? p.Seconds.Value.ToString("0.00") + " s" : p.StillOpen;
        it.ForeColor = p.Visible ? SystemColors.WindowText : Color.Gray;
        if (it.Selected) ShowDetails();
    }

    void Rebuild()
    {
        list.BeginUpdate();
        list.Items.Clear();
        rows.Clear();
        foreach (Popup p in all) UpdateRow(p);
        list.EndUpdate();
    }

    void ShowDetails()
    {
        if (list.SelectedItems.Count == 0) return;
        string s = ((Popup)list.SelectedItems[0].Tag).Describe();
        if (details.Text != s) details.Text = s;
    }

    void Select(Popup p)
    {
        ListViewItem it;
        if (p == null || !rows.TryGetValue(p, out it)) return;
        it.Selected = true;
        it.EnsureVisible();
    }

    void Notify(Popup p)
    {
        lastNotified = p;
        string cmd = p.Decoded ?? p.CommandLine;
        if (cmd.Length > 130) cmd = cmd.Substring(0, 130) + "...";
        tray.ShowBalloonTip(8000, p.Program + " flashed for " + p.Seconds.Value.ToString("0.0") + "s",
            cmd + "\nLaunched by: " + p.Launcher, ToolTipIcon.Info);
    }

    void Save(Popup p)
    {
        p.Saved = true;
        if (!p.Visible && !testMode) return;
        try { File.AppendAllText(LogFile, json.Serialize(p) + "\n"); }
        catch (IOException ex) { problem = "Could not save history: " + ex.Message; }
    }

    void LoadHistory()
    {
        if (!File.Exists(LogFile)) return;
        string[] lines = File.ReadAllLines(LogFile);
        int from = Math.Max(0, lines.Length - 1000);
        for (int i = from; i < lines.Length; i++)
        {
            try
            {
                Popup p = json.Deserialize<Popup>(lines[i]);
                if (p == null) continue;
                p.Saved = p.Notified = p.FromHistory = true;
                all.Add(p);
            }
            catch (Exception) { } // a half-written last line is not worth failing over
        }
        if (from > 0) File.WriteAllLines(LogFile, new List<string>(lines).GetRange(from, 1000));
        Rebuild();
    }

    void ClearHistory()
    {
        if (MessageBox.Show(this, "Delete all recorded popups?", Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        File.Delete(LogFile);
        all.RemoveAll(delegate(Popup p) { return p.End.HasValue; });
        details.Clear();
        Rebuild();
    }

    static int Schtasks(string args)
    {
        ProcessStartInfo i = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), args);
        i.UseShellExecute = false;
        i.CreateNoWindow = true;
        using (Process p = Process.Start(i)) { p.WaitForExit(); return p.ExitCode; }
    }

    // The task runs as administrator, so the exe it points at must live where only administrators can change it.
    void ToggleAutostart(bool on)
    {
        try
        {
            if (on) { Schtasks("/Delete /F /TN " + TaskName); return; }
            Directory.CreateDirectory(InstallDir);
            string exe = Path.Combine(InstallDir, "PopupCatcher.exe");
            if (!string.Equals(Application.ExecutablePath, exe, StringComparison.OrdinalIgnoreCase)) File.Copy(Application.ExecutablePath, exe, true);
            string user = System.Security.SecurityElement.Escape(WindowsIdentity.GetCurrent().Name);
            string xml = "<?xml version=\"1.0\" encoding=\"UTF-16\"?><Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">" +
                "<Triggers><LogonTrigger><UserId>" + user + "</UserId></LogonTrigger></Triggers>" +
                "<Principals><Principal id=\"A\"><UserId>" + user + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>" +
                "<Settings><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><ExecutionTimeLimit>PT0S</ExecutionTimeLimit></Settings>" +
                "<Actions Context=\"A\"><Exec><Command>" + System.Security.SecurityElement.Escape(exe) + "</Command><Arguments>--tray</Arguments></Exec></Actions></Task>";
            string file = Path.Combine(InstallDir, "task.xml");
            File.WriteAllText(file, xml, Encoding.Unicode);
            int rc = Schtasks("/Create /F /TN " + TaskName + " /XML \"" + file + "\"");
            File.Delete(file);
            if (rc != 0) throw new Exception("Task Scheduler returned code " + rc);
        }
        catch (Exception ex) { MessageBox.Show("Could not change the startup setting: " + ex.Message, Text); }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!quitting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            if (!toldAboutTray) tray.ShowBalloonTip(4000, "Still watching", "Popup Catcher is running down here. Right-click to quit.", ToolTipIcon.Info);
            toldAboutTray = true;
            return;
        }
        timer.Stop();
        trace.Dispose();
        watcher.Dispose();
        foreach (Popup p in all) if (!p.Saved) Save(p);
        tray.Visible = false;
        base.OnFormClosing(e);
    }
}
