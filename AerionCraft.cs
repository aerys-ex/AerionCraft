using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Drawing.Drawing2D;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

class Theme
{
    public string Name;
    public Color Bg, Panel, Field, Text, Dim, Accent, AccentText, Danger, LogBg;
    public Theme(string name, Color bg, Color panel, Color field, Color text, Color dim,
                 Color accent, Color accentText, Color danger, Color logBg)
    {
        Name = name; Bg = bg; Panel = panel; Field = field; Text = text; Dim = dim;
        Accent = accent; AccentText = accentText; Danger = danger; LogBg = logBg;
    }
}

// Talks to the Discord desktop app over its local named pipe (Rich Presence).
// Reconnects by itself whenever Discord closes, restarts or isn't ready yet.
class DiscordPresence
{
    string clientId, imageKey, imageText;
    Thread thread;
    volatile bool stopping = false;
    volatile bool dirty = false;
    volatile bool ready = false;
    volatile bool readerDead = false;
    public volatile bool Enabled = true;
    public Action<string> StatusChanged;

    object lk = new object();
    object wlock = new object();
    string details = "", state = "";
    long startTs = 0;

    public DiscordPresence(string clientId, string imageKey, string imageText)
    {
        this.clientId = clientId; this.imageKey = imageKey; this.imageText = imageText;
    }

    public void Start()
    {
        thread = new Thread(Run);
        thread.IsBackground = true;
        thread.Start();
    }

    public void Stop() { stopping = true; }

    public void SetActivity(string d, string s, long start)
    {
        lock (lk) { details = d; state = s; startTs = start; }
        dirty = true;
    }

    void Status(string s)
    {
        Action<string> cb = StatusChanged;
        if (cb != null) { try { cb(s); } catch { } }
    }

    void Sleep(int ms)
    {
        int t = 0;
        while (t < ms && !stopping) { Thread.Sleep(100); t += 100; }
    }

    static string J(string s)
    {
        StringBuilder sb = new StringBuilder("\"");
        foreach (char c in s)
        {
            if (c == '"') sb.Append("\\\"");
            else if (c == '\\') sb.Append("\\\\");
            else if (c < ' ' || c > '~') sb.Append("\\u").Append(((int)c).ToString("x4"));
            else sb.Append(c);
        }
        sb.Append('"');
        return sb.ToString();
    }

    static byte[] Frame(int op, string json)
    {
        byte[] p = Encoding.UTF8.GetBytes(json);
        byte[] f = new byte[8 + p.Length];
        BitConverter.GetBytes(op).CopyTo(f, 0);
        BitConverter.GetBytes(p.Length).CopyTo(f, 4);
        p.CopyTo(f, 8);
        return f;
    }

    void Write(Stream s, byte[] data)
    {
        lock (wlock) { s.Write(data, 0, data.Length); s.Flush(); }
    }

    static bool ReadExact(Stream s, byte[] buf, int n)
    {
        int got = 0;
        while (got < n)
        {
            int r = s.Read(buf, got, n - got);
            if (r <= 0) return false;
            got += r;
        }
        return true;
    }

    void Run()
    {
        while (!stopping)
        {
            if (!Enabled) { Status("Off"); Sleep(500); continue; }

            NamedPipeClientStream pipe = null;
            bool denied = false;
            for (int i = 0; i < 10 && pipe == null; i++)
            {
                NamedPipeClientStream p = null;
                try
                {
                    p = new NamedPipeClientStream(".", "discord-ipc-" + i, PipeDirection.InOut, PipeOptions.Asynchronous);
                    p.Connect(300);
                    pipe = p;
                }
                catch (Exception ex)
                {
                    if (ex is UnauthorizedAccessException) denied = true;
                    if (p != null) { try { p.Dispose(); } catch { } }
                }
            }
            if (pipe == null)
            {
                Status(denied ? "Discord found, but access denied (run both normally, not as admin)"
                              : "Discord not found (no discord-ipc pipe)");
                Sleep(5000);
                continue;
            }

            try
            {
                ready = false; readerDead = false; dirty = true;
                Write(pipe, Frame(0, "{\"v\":1,\"client_id\":" + J(clientId) + "}"));
                NamedPipeClientStream pp = pipe;
                Thread rd = new Thread(delegate() { ReadLoop(pp); });
                rd.IsBackground = true;
                rd.Start();
                Status("Connecting...");

                while (!stopping && Enabled && !readerDead && pipe.IsConnected)
                {
                    if (ready && dirty)
                    {
                        dirty = false;
                        SendActivity(pipe);
                    }
                    Thread.Sleep(200);
                }
            }
            catch { }
            finally { try { pipe.Dispose(); } catch { } }

            if (!stopping) { Status("Reconnecting..."); Sleep(3000); }
        }
    }

    void SendActivity(Stream pipe)
    {
        string d, s; long start;
        lock (lk) { d = details; s = state; start = startTs; }
        string act = "{\"details\":" + J(d) + ",\"state\":" + J(s);
        if (start > 0) act += ",\"timestamps\":{\"start\":" + start + "}";
        act += ",\"assets\":{\"large_image\":" + J(imageKey) + ",\"large_text\":" + J(imageText) + "}}";
        string json = "{\"cmd\":\"SET_ACTIVITY\",\"args\":{\"pid\":" + Process.GetCurrentProcess().Id +
                      ",\"activity\":" + act + "},\"nonce\":\"" + Guid.NewGuid().ToString() + "\"}";
        Write(pipe, Frame(1, json));
    }

    void ReadLoop(Stream pipe)
    {
        byte[] head = new byte[8];
        try
        {
            while (true)
            {
                if (!ReadExact(pipe, head, 8)) break;
                int op = BitConverter.ToInt32(head, 0);
                int len = BitConverter.ToInt32(head, 4);
                if (len < 0 || len > 1000000) break;
                byte[] body = new byte[len];
                if (len > 0 && !ReadExact(pipe, body, len)) break;
                string text = Encoding.UTF8.GetString(body);

                if (op == 3) { Write(pipe, Frame(4, text)); }          // ping -> pong
                else if (op == 2) break;                                // Discord closed the connection
                else if (op == 1)
                {
                    if (text.IndexOf("\"evt\":\"READY\"") >= 0)
                    {
                        ready = true;
                        Match m = Regex.Match(text, "\"username\":\"([^\"]*)\"");
                        Status(m.Success ? "Connected as " + m.Groups[1].Value : "Connected");
                    }
                    else if (text.IndexOf("\"evt\":\"ERROR\"") >= 0)
                    {
                        Match m = Regex.Match(text, "\"message\":\"([^\"]*)\"");
                        Status("Discord error: " + (m.Success ? m.Groups[1].Value : "unknown"));
                    }
                }
            }
        }
        catch { }
        readerDead = true;
    }
}

// Rounded button with a smooth hover / press colour transition.
// RichTextBox that can show a hand cursor over clickable chat buttons.
class ChatBox : RichTextBox
{
    public bool Hand;
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x20 && Hand) { Cursor.Current = Cursors.Hand; m.Result = (IntPtr)1; return; }
        base.WndProc(ref m);
    }
}

class ClickLink { public int Start, Len; public string Cmd, Url; public bool Run; }

class PillButton : Button
{
    double t, target;
    bool down;
    System.Windows.Forms.Timer tm;

    public PillButton()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        tm = new System.Windows.Forms.Timer();
        tm.Interval = 15;
        tm.Tick += delegate
        {
            double goal = Enabled ? target : 0;
            t += (goal - t) * 0.35;
            if (Math.Abs(goal - t) < 0.01) { t = goal; tm.Stop(); }
            Invalidate();
        };
    }

    void Go(double v) { target = v; tm.Start(); }
    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); Go(1); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); down = false; Go(0); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); down = true; Invalidate(); }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); down = false; Invalidate(); }
    protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }

    static Color Mix(Color a, Color b, double k)
    {
        if (k < 0) k = 0; if (k > 1) k = 1;
        return Color.FromArgb((int)(a.R + (b.R - a.R) * k), (int)(a.G + (b.G - a.G) * k), (int)(a.B + (b.B - a.B) * k));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        Color pbg = Parent != null ? Parent.BackColor : BackColor;
        g.Clear(pbg);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        double lum = 0.299 * BackColor.R + 0.587 * BackColor.G + 0.114 * BackColor.B;
        Color tint = lum < 140 ? Color.White : Color.Black;
        Color fill = Mix(BackColor, tint, t * 0.14 + (down ? 0.10 : 0));
        Color fore = ForeColor;
        if (!Enabled) { fill = Mix(BackColor, pbg, 0.55); fore = Mix(ForeColor, pbg, 0.55); }
        Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1);
        int rad = 10;
        using (System.Drawing.Drawing2D.GraphicsPath path = new System.Drawing.Drawing2D.GraphicsPath())
        {
            path.AddArc(r.X, r.Y, rad, rad, 180, 90);
            path.AddArc(r.Right - rad, r.Y, rad, rad, 270, 90);
            path.AddArc(r.Right - rad, r.Bottom - rad, rad, rad, 0, 90);
            path.AddArc(r.X, r.Bottom - rad, rad, rad, 90, 90);
            path.CloseFigure();
            using (SolidBrush b = new SolidBrush(fill)) g.FillPath(b, path);
        }
        using (StringFormat sf = new StringFormat())
        using (SolidBrush tb = new SolidBrush(fore))
        {
            sf.Alignment = StringAlignment.Center;
            sf.LineAlignment = StringAlignment.Center;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            g.DrawString(Text, Font, tb, new RectangleF(0, 0, Width, Height), sf);
        }
    }
}

static class Native
{
    [DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, ref Point l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, string l);
    [DllImport("user32.dll")] public static extern bool GetScrollInfo(IntPtr h, int bar, ref SCROLLINFO si);
    [DllImport("user32.dll")] public static extern bool FlashWindowEx(ref FLASHWINFO f);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int v, int size);
    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] static extern int SetWindowTheme(IntPtr h, string app, string idList);

    [StructLayout(LayoutKind.Sequential)]
    public struct SCROLLINFO { public int cbSize, fMask, nMin, nMax; public uint nPage; public int nPos, nTrackPos; }
    [StructLayout(LayoutKind.Sequential)]
    public struct FLASHWINFO { public int cbSize; public IntPtr hwnd; public int dwFlags; public uint uCount; public int dwTimeout; }

    static int Bgr(Color c) { return c.R | (c.G << 8) | (c.B << 16); }

    // Dark title bar + title bar colours that match the theme (Win10 dark flag, Win11 colours).
    public static void StyleTitleBar(IntPtr h, Color cap, Color text, bool dark)
    {
        try
        {
            int d = dark ? 1 : 0;
            if (DwmSetWindowAttribute(h, 20, ref d, 4) != 0) DwmSetWindowAttribute(h, 19, ref d, 4);
            int c = Bgr(cap), t = Bgr(text);
            DwmSetWindowAttribute(h, 35, ref c, 4);
            DwmSetWindowAttribute(h, 34, ref c, 4);
            DwmSetWindowAttribute(h, 36, ref t, 4);
        }
        catch { }
    }

    public static void DarkScroll(IntPtr h, bool dark)
    {
        try { SetWindowTheme(h, dark ? "DarkMode_Explorer" : "Explorer", null); } catch { }
    }

    public static bool AtBottom(IntPtr h)
    {
        SCROLLINFO si = new SCROLLINFO();
        si.cbSize = Marshal.SizeOf(typeof(SCROLLINFO));
        si.fMask = 0x17;
        if (!GetScrollInfo(h, 1, ref si)) return true;
        if (si.nMax <= 0) return true;
        return si.nPos + (int)si.nPage >= si.nMax - 2;
    }

    public static Point GetScroll(IntPtr h) { Point p = new Point(); SendMessage(h, 0x4DD, IntPtr.Zero, ref p); return p; }
    public static void SetScroll(IntPtr h, Point p) { SendMessage(h, 0x4DE, IntPtr.Zero, ref p); }
    public static void Cue(IntPtr h, string text) { SendMessage(h, 0x1501, new IntPtr(1), text); }

    public static void Flash(IntPtr h)
    {
        try
        {
            FLASHWINFO f = new FLASHWINFO();
            f.cbSize = Marshal.SizeOf(typeof(FLASHWINFO));
            f.hwnd = h; f.dwFlags = 0x0000000E; f.uCount = 3; f.dwTimeout = 0; // tray + taskbar until focused, 3 pulses
            FlashWindowEx(ref f);
        }
        catch { }
    }
}

// Writes MCC's console output to a plain-text file: colour codes stripped, one timestamp per line.
class ChatLogger
{
    static readonly Regex Ansi = new Regex("\x1B\\[[0-9;?]*[A-Za-z]", RegexOptions.Compiled);
    static readonly Regex Section = new Regex("\u00A7[0-9a-fk-orA-FK-OR]", RegexOptions.Compiled);
    StreamWriter w;
    StringBuilder partial = new StringBuilder();
    public string FilePath;

    public static string LogDir()
    {
        string d = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs");
        try { Directory.CreateDirectory(d); string t = Path.Combine(d, ".w"); File.WriteAllText(t, ""); File.Delete(t); return d; }
        catch { }
        d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AerionCraft", "logs");
        try { Directory.CreateDirectory(d); } catch { }
        return d;
    }

    public bool Open(string server)
    {
        Close();
        try
        {
            string name = server;
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            name = name.Trim();
            if (name.Length == 0) name = "server";
            if (name.Length > 60) name = name.Substring(0, 60);
            FilePath = Path.Combine(LogDir(), "chat-" + name + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt");
            w = new StreamWriter(new FileStream(FilePath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(true));
            w.AutoFlush = true;
            w.WriteLine("# AerionCraft chat log - " + (server.Length > 0 ? server : "unknown server") + " - started " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            return true;
        }
        catch { w = null; return false; }
    }

    public bool IsOpen { get { return w != null; } }

    public void Feed(string raw)
    {
        if (w == null) return;
        try
        {
            string t = Section.Replace(Ansi.Replace(raw, ""), "").Replace("\r\n", "\n").Replace("\r", "");
            partial.Append(t);
            string all = partial.ToString();
            int nl;
            int start = 0;
            while ((nl = all.IndexOf('\n', start)) >= 0)
            {
                WriteLine(all.Substring(start, nl - start));
                start = nl + 1;
            }
            partial.Length = 0;
            partial.Append(all.Substring(start));
        }
        catch { }
    }

    void WriteLine(string line)
    {
        string t = line.TrimEnd();
        if (t.Length == 0) return;
        if (t.StartsWith("[MCC]")) return; // MCC's own status lines, not chat
        w.WriteLine("[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] " + t);
    }

    public void Close()
    {
        try
        {
            if (w != null)
            {
                if (partial.Length > 0) WriteLine(partial.ToString());
                partial.Length = 0;
                w.Dispose();
            }
        }
        catch { }
        w = null;
    }
}

class MainForm : Form
{
    static long NowUnix() { return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds; }

    Font fNorm, fBold, fSym, fEmoji;
    CheckBox discordBox;
    Label discordLabel;
    FlowLayoutPanel discordRow;
    DiscordPresence presence;
    long appStart = NowUnix();

    static Color C(int r, int g, int b) { return Color.FromArgb(r, g, b); }

    static readonly Theme[] Themes = new Theme[] {
        new Theme("Creeper Green", C(14,18,15), C(22,29,24), C(33,43,36), C(226,236,228), C(140,160,146), C(92,214,92),  C(8,24,10),    C(235,96,96),  C(10,13,11)),
        new Theme("Midnight",      C(24,25,30), C(32,34,41), C(44,47,56), C(225,228,235), C(150,156,170), C(88,166,255), C(10,20,35),   C(220,80,80),  C(16,17,21)),
        new Theme("Ocean",         C(10,20,30), C(16,32,48), C(26,48,68), C(224,236,246), C(130,160,185), C(56,189,248), C(5,20,35),    C(240,100,100),C(7,15,24)),
        new Theme("Amethyst",      C(20,15,30), C(30,23,45), C(44,34,64), C(236,228,248), C(160,145,185), C(167,119,255),C(20,8,40),    C(240,100,120),C(14,10,22)),
        new Theme("Nether",        C(26,12,12), C(38,18,18), C(56,28,28), C(245,226,220), C(185,140,130), C(255,112,67), C(40,10,5),    C(255,90,90),  C(18,8,8)),
        new Theme("Light",         C(240,242,246),C(255,255,255),C(236,239,245),C(28,32,42), C(100,108,125),C(37,99,235), C(255,255,255),C(200,40,40),  C(250,251,253))
    };

    Theme theme = Themes[0];

    TextBox exeBox, loginBox, serverBox, inputBox, packBox;
    CheckBox hidePathsBox;
    CheckBox saveLogBox;
    Button openLogsBtn;
    FlowLayoutPanel logRow;
    ChatLogger chatLog = new ChatLogger();
    Button packBtn;
    System.Windows.Forms.Timer packTimer;
    CheckBox separateBox;
    Button browseBtn, launchBtn, stopBtn, sendBtn;
    ComboBox themeBox;
    Label titleLabel;
    PictureBox logoBox;
    ChatBox log;
    Panel logWrap, bottom, bottomGap;
    TableLayoutPanel root, head, form;
    List<Label> dimLabels = new List<Label>();
    List<TextBox> fields = new List<TextBox>();
    FlowLayoutPanel btns;

    Process proc;
    string settingsPath;
    StringBuilder history = new StringBuilder();
    List<string> cmdHistory = new List<string>();
    int cmdIndex = 0;
    bool loading = true;

    static readonly Regex Esc = new Regex("\x1B\\[([0-9;?]*)([A-Za-z])", RegexOptions.Compiled);
    static readonly Regex IncompleteEsc = new Regex("\x1B(\\[[0-9;?]*)?$", RegexOptions.Compiled);

    Color curFg;
    bool curBold = false;

    static readonly Color[] Ansi16 = new Color[] {
        C(0,0,0), C(205,49,49), C(13,188,121), C(229,229,16),
        C(36,114,200), C(188,63,188), C(17,168,205), C(229,229,229),
        C(102,102,102), C(241,76,76), C(35,209,139), C(245,245,67),
        C(59,142,234), C(214,112,214), C(41,184,219), C(255,255,255)
    };

    [STAThread]
    static void Main()
    {
        Application.EnableVisualStyles();
        Application.Run(new MainForm());
    }

    MainForm()
    {
        Text = "AerionCraft";
        Size = new Size(920, 660);
        MinimumSize = new Size(720, 480);
        Font = new Font("Segoe UI", 9.5f);
        DoubleBuffered = true;
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AerionCraft");
        Directory.CreateDirectory(dir);
        settingsPath = Path.Combine(dir, "settings.txt");

        // ---- header ----
        logoBox = new PictureBox();
        logoBox.Size = new Size(44, 44);
        logoBox.SizeMode = PictureBoxSizeMode.Zoom;
        try
        {
            Stream rs = Assembly.GetExecutingAssembly().GetManifestResourceStream("logo.png");
            if (rs != null) logoBox.Image = Image.FromStream(rs);
        }
        catch { }

        titleLabel = new Label();
        titleLabel.Text = "AerionCraft";
        titleLabel.Font = new Font("Segoe UI Semibold", 17f);
        titleLabel.AutoSize = true;
        titleLabel.Anchor = AnchorStyles.Left;
        titleLabel.Margin = new Padding(8, 0, 0, 0);

        themeBox = new ComboBox();
        themeBox.DropDownStyle = ComboBoxStyle.DropDownList;
        themeBox.FlatStyle = FlatStyle.Flat;
        themeBox.Width = 150;
        themeBox.Anchor = AnchorStyles.Right;
        foreach (Theme t in Themes) themeBox.Items.Add(t.Name);
        themeBox.SelectedIndex = 0;
        themeBox.SelectedIndexChanged += delegate
        {
            if (themeBox.SelectedIndex >= 0) ApplyTheme(Themes[themeBox.SelectedIndex], true);
        };

        head = new TableLayoutPanel();
        head.Dock = DockStyle.Fill;
        head.AutoSize = true;
        head.ColumnCount = 3;
        head.RowCount = 1;
        head.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        head.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        head.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        head.Controls.Add(logoBox, 0, 0);
        head.Controls.Add(titleLabel, 1, 0);
        head.Controls.Add(themeBox, 2, 0);
        head.Margin = new Padding(0, 0, 0, 8);

        // ---- form rows ----
        form = new TableLayoutPanel();
        form.Dock = DockStyle.Fill;
        form.AutoSize = true;
        form.ColumnCount = 3;
        form.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 70));
        form.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        form.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        exeBox = MakeBox();
        exeBox.Text = FindMcc();
        browseBtn = MakeButton("Browse");
        browseBtn.Click += Browse;
        loginBox = MakeBox();
        serverBox = MakeBox();
        packBox = MakeBox();
        packBtn = MakeButton("Browse");
        packBtn.Click += BrowsePack;
        packBox.TextChanged += delegate
        {
            if (packTimer == null)
            {
                packTimer = new System.Windows.Forms.Timer();
                packTimer.Interval = 500;
                packTimer.Tick += delegate { packTimer.Stop(); ApplyPack(); };
            }
            packTimer.Stop(); packTimer.Start();
        };

        separateBox = new CheckBox();
        separateBox.Text = "Open in a separate console window instead";
        separateBox.AutoSize = true;
        separateBox.Margin = new Padding(3, 8, 3, 8);

        launchBtn = MakeButton("Launch");
        launchBtn.Click += Launch;
        stopBtn = MakeButton("Stop");
        stopBtn.Enabled = false;
        stopBtn.Click += Stop;
        btns = new FlowLayoutPanel();
        btns.AutoSize = true;
        btns.Margin = new Padding(0);
        btns.Controls.Add(launchBtn);
        btns.Controls.Add(stopBtn);
        BuildGameUI();

        AddRow(form, "MCC exe", exeBox, browseBtn);
        AddRow(form, "Login", loginBox, null);
        AddRow(form, "Server", serverBox, null);
        AddRow(form, "Item pack", packBox, packBtn);

        hidePathsBox = new CheckBox();
        hidePathsBox.Text = "Hide file paths (for screenshots)";
        hidePathsBox.AutoSize = true;
        hidePathsBox.Checked = true;
        hidePathsBox.Margin = new Padding(3, 4, 3, 4);
        hidePathsBox.CheckedChanged += delegate { ApplyHidePaths(); SaveSettings(); };
        AddRow(form, "", hidePathsBox, null);
        ApplyHidePaths();
        AddRow(form, "", separateBox, null);

        discordBox = new CheckBox();
        discordBox.Text = "Show Discord status";
        discordBox.AutoSize = true;
        discordBox.Checked = true;
        discordBox.Margin = new Padding(3, 4, 14, 4);
        discordBox.CheckedChanged += delegate
        {
            if (presence != null) presence.Enabled = discordBox.Checked;
            SaveSettings();
        };
        discordLabel = new Label();
        discordLabel.AutoSize = true;
        discordLabel.Margin = new Padding(0, 6, 0, 0);
        dimLabels.Add(discordLabel);
        discordRow = new FlowLayoutPanel();
        discordRow.AutoSize = true;
        discordRow.Margin = new Padding(0);
        discordRow.Controls.Add(discordBox);
        discordRow.Controls.Add(discordLabel);
        AddRow(form, "", discordRow, null);

        saveLogBox = new CheckBox();
        saveLogBox.Text = "Save chat log to file";
        saveLogBox.AutoSize = true;
        saveLogBox.Checked = true;
        saveLogBox.Margin = new Padding(3, 8, 14, 4);
        saveLogBox.CheckedChanged += delegate { SaveSettings(); };
        openLogsBtn = MakeButton("Open logs");
        openLogsBtn.Size = new Size(96, 28);
        openLogsBtn.Margin = new Padding(0, 3, 0, 0);
        openLogsBtn.Click += delegate
        {
            try { Process.Start("explorer.exe", "\"" + ChatLogger.LogDir() + "\""); }
            catch { }
        };
        logRow = new FlowLayoutPanel();
        logRow.AutoSize = true;
        logRow.Margin = new Padding(0);
        logRow.Controls.Add(saveLogBox);
        logRow.Controls.Add(openLogsBtn);
        AddRow(form, "", logRow, null);

        AddRow(form, "", btns, null);

        root = new TableLayoutPanel();
        root.Dock = DockStyle.Top;
        root.AutoSize = true;
        root.ColumnCount = 1;
        root.RowCount = 2;
        root.Padding = new Padding(16, 14, 16, 14);
        root.Controls.Add(head, 0, 0);
        root.Controls.Add(form, 0, 1);

        // ---- bottom input ----
        bottom = new Panel();
        bottom.Dock = DockStyle.Bottom;
        bottom.Height = 54;
        bottom.Padding = new Padding(16, 10, 16, 12);

        sendBtn = MakeButton("Send");
        sendBtn.Dock = DockStyle.Right;
        sendBtn.Enabled = false;
        sendBtn.Click += delegate { SendLine(); };
        inputBox = MakeBox();
        inputBox.Dock = DockStyle.Fill;
        inputBox.Enabled = false;
        inputBox.KeyDown += InputKeyDown;
        bottomGap = new Panel();
        bottomGap.Dock = DockStyle.Right;
        bottomGap.Width = 8;
        bottom.Controls.Add(inputBox);
        bottom.Controls.Add(bottomGap);
        bottom.Controls.Add(sendBtn);

        // ---- log ----
        log = new ChatBox();
        log.Dock = DockStyle.Fill;
        log.ReadOnly = true;
        log.BorderStyle = BorderStyle.None;
        log.Font = new Font("Consolas", 10.5f);
        fNorm = log.Font;
        fBold = new Font(log.Font, FontStyle.Bold);
        fSym = new Font("Segoe UI Symbol", 10f);
        fEmoji = new Font("Segoe UI Emoji", 10f);
        log.DetectUrls = false;
        log.MouseMove += LogLinkMove;
        log.MouseUp += LogLinkUp;
        log.MouseLeave += delegate { log.Hand = false; };
        log.WordWrap = true;
        log.ScrollBars = RichTextBoxScrollBars.Vertical;

        logWrap = new Panel();
        logWrap.Dock = DockStyle.Fill;
        logWrap.Padding = new Padding(12, 10, 12, 10);
        logWrap.Controls.Add(log);

        Controls.Add(logWrap);
        Controls.Add(bottom);
        Controls.Add(root);
        Controls.Add(sidePanel);   // added last so it docks first: full-height column on the right

        BuildTabList();
        BuildPolish();
        LoadSettings();
        RestoreWindow();
        loading = false;
        ApplyPack();
        ApplyTheme(theme, false);
        if (showGame) SetGamePanel(true, !boundsRestored);

        // Application ID from the user's Discord app; "mcc_icon" is the art asset key from their MCC config.
        presence = new DiscordPresence("1568899656656879717", "mcc_icon", "AerionCraft");
        presence.Enabled = discordBox.Checked;
        presence.StatusChanged = delegate(string s)
        {
            try { BeginInvoke((MethodInvoker)delegate { discordLabel.Text = s; }); } catch { }
        };
        presence.SetActivity("In the launcher", "AerionCraft", appStart);
        presence.Start();

        FormClosing += delegate { gameRun = false; SaveSettings(); KillProc(); chatLog.Close(); presence.Stop(); };
    }

    // ---------- game panel: minimap, WASD and inventory over MCC's MCP server ----------
    GameState gs = new GameState();
    Panel sidePanel;
    TableLayoutPanel sideTable;
    Label gameStatus, gameHint;
    MiniMap mini;
    InvView inv;
    Button gameBtn;
    System.Windows.Forms.Timer moveTimer;
    HashSet<Keys> held = new HashSet<Keys>();
    Queue<Action<Mcp>> moveJobs = new Queue<Action<Mcp>>();
    Queue<Action<Mcp>> miscJobs = new Queue<Action<Mcp>>();
    volatile bool gameRun;
    volatile bool moveBusy;
    DateTime moveBusySince = DateTime.MinValue;
    double lastTx, lastTz;
    DateTime lastMoveAt = DateTime.MinValue;
    DateTime yawHold = DateTime.MinValue; // ignore polled yaw/slot briefly after we set them ourselves
    volatile bool invDirty;
    volatile int gen;
    bool gameOn;
    bool showGame;
    bool scanDumped;
    int mcpPort = 33333;

    // ---- polish: jump-to-bottom pill, mention flash, window state ----
    Label jumpPill;
    bool following = true;   // true = stick to the newest line; false = user scrolled up on purpose
    int busyScroll;          // >0 while the app itself is scrolling/recolouring (ignore scroll events)
    int unread;
    string baseTitle;
    Rectangle savedBounds = Rectangle.Empty;
    bool savedMax;

    void BuildPolish()
    {
        baseTitle = Text;
        jumpPill = new Label();
        jumpPill.Text = "\u2193  New messages";
        jumpPill.AutoSize = false;
        jumpPill.Size = new Size(150, 28);
        jumpPill.TextAlign = ContentAlignment.MiddleCenter;
        jumpPill.Font = new Font("Segoe UI Semibold", 9f);
        jumpPill.Cursor = Cursors.Hand;
        jumpPill.Visible = false;
        jumpPill.Click += delegate { ScrollToBottom(); };
        logWrap.Controls.Add(jumpPill);
        logWrap.Resize += delegate { PlacePill(); };
        HookFollow();
        PlacePill();
        Activated += delegate { unread = 0; Text = baseTitle; };
        inputBox.HandleCreated += delegate { Native.Cue(inputBox.Handle, "Message or /command  \u2022  Tab completes player names  \u2022  F2 player list"); };
    }

    bool AtBottomLine()
    {
        try
        {
            if (log.TextLength == 0) return true;
            int idx = log.GetCharIndexFromPosition(new Point(4, Math.Max(1, log.ClientSize.Height - 4)));
            return log.GetLineFromCharIndex(idx) >= log.GetLineFromCharIndex(log.TextLength) - 1;
        }
        catch { return true; }
    }

    // user scrolled (wheel, bar, PageUp...): follow again only once they are back at the bottom
    void UpdateFollow()
    {
        if (busyScroll > 0) return;
        following = AtBottomLine();
        if (jumpPill != null && following) jumpPill.Visible = false;
    }

    void HookFollow()
    {
        log.VScroll += delegate { UpdateFollow(); };
        log.MouseWheel += delegate { busyScroll = 0; try { BeginInvoke((MethodInvoker)delegate { UpdateFollow(); }); } catch { } };
        log.MouseUp += delegate { busyScroll = 0; UpdateFollow(); };
        log.KeyUp += delegate { busyScroll = 0; UpdateFollow(); };
    }

    void PlacePill()
    {
        if (jumpPill == null) return;
        jumpPill.Location = new Point((logWrap.ClientSize.Width - jumpPill.Width) / 2, logWrap.ClientSize.Height - jumpPill.Height - 14);
    }

    void ScrollToBottom()
    {
        log.SelectionStart = log.TextLength;
        log.ScrollToCaret();
        jumpPill.Visible = false;
        following = true;
    }

    // taskbar flash + unread counter when your name shows up while the window isn't focused
    void NotifyMention(string text)
    {
        if (ContainsFocus || Form.ActiveForm == this) return;
        string name;
        lock (gs) { name = gs.User; }
        if (string.IsNullOrEmpty(name)) name = loginBox.Text.Trim();
        if (string.IsNullOrEmpty(name) || name.Contains("@")) return;
        if (text.IndexOf(name, StringComparison.OrdinalIgnoreCase) < 0) return;
        if (Regex.IsMatch(text, Regex.Escape(name) + @"\s+(joined|left) the (game|server)", RegexOptions.IgnoreCase)) return;
        unread++;
        Text = "\u25CF (" + unread + ") " + baseTitle;
        Native.Flash(Handle);
    }

    void StyleChrome()
    {
        if (!IsHandleCreated) return;
        bool dark = Lum(theme.Bg) < 128;
        Native.StyleTitleBar(Handle, theme.Panel, theme.Text, dark);
        Native.DarkScroll(log.Handle, dark);
        if (tabList != null) Native.DarkScroll(tabList.Handle, dark);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (theme != null && log != null) StyleChrome();
    }

    // ---- TAB player list (press Tab or Esc to toggle/close; needs the Game panel on) ----
    Panel tabPanel;
    Label tabTitle;
    ListView tabList;
    System.Windows.Forms.Timer tabTimer;

    void BuildTabList()
    {
        tabPanel = new Panel();
        tabPanel.Size = new Size(380, 360);
        tabPanel.Visible = false;
        tabPanel.Padding = new Padding(8);
        tabTitle = new Label();
        tabTitle.Dock = DockStyle.Top;
        tabTitle.Height = 26;
        tabTitle.Font = new Font("Segoe UI", 10f, FontStyle.Bold);
        tabTitle.TextAlign = ContentAlignment.MiddleCenter;
        tabList = new ListView();
        tabList.Dock = DockStyle.Fill;
        tabList.View = View.Details;
        tabList.FullRowSelect = true;
        tabList.HeaderStyle = ColumnHeaderStyle.Nonclickable;
        tabList.BorderStyle = BorderStyle.None;
        tabList.Columns.Add("Player", 200);
        tabList.Columns.Add("Ping", 60);
        tabList.Columns.Add("Mode", 90);
        tabPanel.Controls.Add(tabList);
        tabPanel.Controls.Add(tabTitle);
        logWrap.Controls.Add(tabPanel);
        logWrap.Resize += delegate { CenterTab(); };
        tabTimer = new System.Windows.Forms.Timer();
        tabTimer.Interval = 1500;
        tabTimer.Tick += delegate { if (!gameOn) HideTab(); else PollTab(); };
    }

    void CenterTab()
    {
        if (tabPanel == null) return;
        int w = Math.Min(380, Math.Max(200, logWrap.ClientSize.Width - 20));
        int h = Math.Min(360, Math.Max(120, logWrap.ClientSize.Height - 20));
        tabPanel.Size = new Size(w, h);
        tabPanel.Location = new Point((logWrap.ClientSize.Width - w) / 2, 10);
    }

    void ToggleTab()
    {
        if (tabPanel == null) return;
        if (tabPanel.Visible) { HideTab(); return; }
        tabPanel.BackColor = theme.Panel; tabPanel.ForeColor = theme.Text;
        tabList.BackColor = theme.Field; tabList.ForeColor = theme.Text;
        tabTitle.BackColor = theme.Panel; tabTitle.ForeColor = theme.Text;
        CenterTab();
        tabList.Items.Clear();
        if (!gameOn)
        {
            tabTitle.Text = "Players";
            tabList.Items.Add(new ListViewItem("Turn on the Game panel first"));
        }
        else { tabTitle.Text = "Players online"; PollTab(); tabTimer.Start(); }
        tabPanel.Visible = true;
        tabPanel.BringToFront();
    }

    void HideTab()
    {
        if (tabPanel == null) return;
        tabPanel.Visible = false;
        tabTimer.Stop();
    }

    static string ModeName(object o)
    {
        string str = o as string;
        if (str != null) return str;
        if (o is double)
        {
            switch ((int)(double)o)
            {
                case 0: return "Survival";
                case 1: return "Creative";
                case 2: return "Adventure";
                case 3: return "Spectator";
            }
        }
        return "";
    }

    void PollTab()
    {
        Enqueue(miscJobs, delegate(Mcp m)
        {
            Dictionary<string, object> d = m.Call("mcc_players_detailed", "{\"includeSelf\":true,\"includeCoordinates\":false}");
            if (d == null) return;
            List<object> arr = G.L(G.Get(d, "players"));
            if (arr == null) return;
            List<string[]> rows = new List<string[]>();
            foreach (object o in arr)
            {
                string name = o as string, ping = "", mode = "";
                Dictionary<string, object> pd = G.D(o);
                if (pd != null)
                {
                    name = G.Str(G.Get(pd, "name")) ?? G.Str(G.Get(pd, "username")) ?? G.Str(G.Get(pd, "playerName"));
                    object lat = G.Get(pd, "latency");
                    if (lat is double) ping = ((int)(double)lat) + " ms";
                    mode = ModeName(G.Get(pd, "gamemode"));
                }
                if (name != null) rows.Add(new string[] { name, ping, mode });
            }
            List<string> fresh = new List<string>();
            foreach (string[] r0 in rows) fresh.Add(r0[0]);
            nameCache = fresh; nameCacheAt = DateTime.UtcNow;
            rows.Sort(delegate(string[] a, string[] b) { return string.Compare(a[0], b[0], StringComparison.OrdinalIgnoreCase); });
            try
            {
                BeginInvoke((MethodInvoker)delegate
                {
                    if (!tabPanel.Visible) return;
                    tabList.BeginUpdate();
                    tabList.Items.Clear();
                    foreach (string[] r in rows) tabList.Items.Add(new ListViewItem(r));
                    tabList.EndUpdate();
                    tabTitle.Text = "Players online (" + rows.Count + ")";
                });
            }
            catch { }
        });
    }

    // ---- Tab completion for player names in the chat box ----
    List<string> nameCache = new List<string>();
    DateTime nameCacheAt = DateTime.MinValue;
    bool nameRefreshing;
    List<string> tcMatches = new List<string>();
    int tcIndex = -1, tcWordStart, tcLen;
    string tcLastText = null;
    int tcLastCaret = -1;

    void RefreshNames(bool thenComplete, bool back)
    {
        if (nameRefreshing) return;
        nameRefreshing = true;
        int port = mcpPort;
        ThreadPool.QueueUserWorkItem(delegate
        {
            List<string> names = new List<string>();
            try
            {
                Mcp m = new Mcp(port);
                if (m.Init())
                {
                    Dictionary<string, object> d = m.Call("mcc_players_list", null);
                    List<object> arr = G.L(G.Get(d, "players"));
                    if (arr != null) foreach (object o in arr) { string n = o as string; if (n != null) names.Add(n); }
                }
            }
            catch { }
            try
            {
                BeginInvoke((MethodInvoker)delegate
                {
                    nameRefreshing = false;
                    if (names.Count > 0) { nameCache = names; nameCacheAt = DateTime.UtcNow; }
                    if (thenComplete) DoComplete(back);
                });
            }
            catch { nameRefreshing = false; }
        });
    }

    void TabComplete(bool back)
    {
        bool continuing = tcLastText != null && inputBox.Text == tcLastText && inputBox.SelectionStart == tcLastCaret && tcMatches.Count > 0;
        if (!continuing && (DateTime.UtcNow - nameCacheAt).TotalSeconds > 4) { RefreshNames(true, back); return; }
        DoComplete(back);
    }

    void DoComplete(bool back)
    {
        string text = inputBox.Text;
        int caret = inputBox.SelectionStart;
        bool continuing = tcLastText != null && text == tcLastText && caret == tcLastCaret && tcMatches.Count > 0;
        if (!continuing)
        {
            int ws = caret;
            while (ws > 0 && !char.IsWhiteSpace(text[ws - 1])) ws--;
            string prefix = text.Substring(ws, caret - ws);
            if (prefix.Length == 0) return;
            tcMatches = new List<string>();
            foreach (string n in nameCache)
                if (n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) tcMatches.Add(n);
            tcMatches.Sort(StringComparer.OrdinalIgnoreCase);
            if (tcMatches.Count == 0) return;
            tcWordStart = ws; tcLen = prefix.Length; tcIndex = back ? tcMatches.Count - 1 : 0;
            if (tcMatches.Count > 1) AppendRaw("[Tab] " + string.Join(", ", tcMatches.ToArray()) + "\n");
        }
        else
        {
            tcIndex = (tcIndex + (back ? -1 : 1) + tcMatches.Count) % tcMatches.Count;
        }
        string pick = tcMatches[tcIndex];
        string newText = text.Substring(0, tcWordStart) + pick + text.Substring(tcWordStart + tcLen);
        inputBox.Text = newText;
        inputBox.SelectionStart = tcWordStart + pick.Length;
        inputBox.SelectionLength = 0;
        tcLen = pick.Length;
        tcLastText = inputBox.Text;
        tcLastCaret = inputBox.SelectionStart;
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.F2) { ToggleTab(); return true; }
        if (keyData == (Keys.Control | Keys.L)) { fades.Clear(); log.Clear(); ResetLinks(); history.Length = 0; following = true; if (jumpPill != null) jumpPill.Visible = false; return true; }
        if (keyData == (Keys.Control | Keys.End)) { ScrollToBottom(); return true; }
        if ((keyData == Keys.Tab || keyData == (Keys.Tab | Keys.Shift)) && inputBox != null && inputBox.Focused)
        {
            TabComplete((keyData & Keys.Shift) == Keys.Shift);
            return true;
        }
        if (keyData == Keys.Escape && tabPanel != null && tabPanel.Visible) { HideTab(); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    void BuildGameUI()
    {
        gameBtn = MakeButton("Game panel");
        gameBtn.Width = 108;
        gameBtn.Click += delegate { SetGamePanel(!gameOn); };
        btns.Controls.Add(gameBtn);

        gameStatus = new Label();
        gameStatus.AutoSize = true;
        gameStatus.MaximumSize = new Size(280, 0);
        gameStatus.Margin = new Padding(0, 0, 0, 6);
        gameStatus.Text = "Not connected";

        mini = new MiniMap();
        mini.St = gs;
        mini.Dock = DockStyle.Fill;
        mini.Margin = new Padding(0, 0, 0, 6);
        mini.WalkRequested += OnWalk;
        mini.KeyDown += GameKeyDown;
        mini.KeyUp += GameKeyUp;
        mini.LostFocus += delegate { ReleaseKeys(); };

        inv = new InvView();
        inv.St = gs;
        inv.Dock = DockStyle.Fill;
        inv.Margin = new Padding(0, 0, 0, 6);
        inv.SlotClicked += OnSlotClick;
        inv.KeyDown += GameKeyDown;
        inv.KeyUp += GameKeyUp;
        inv.LostFocus += delegate { ReleaseKeys(); };

        gameHint = new Label();
        gameHint.AutoSize = true;
        gameHint.MaximumSize = new Size(280, 0);
        gameHint.Text = "Click the map or inventory first, then: F2 player list | W A S D walk | Left/Right or Q/E turn | Shift sneak | Ctrl sprint | 1-9 hotbar | click the map to walk there | mouse wheel zooms the map | click inventory slots (Shift = quick move)";
        gameHint.Font = new Font("Segoe UI", 8f);
        dimLabels.Add(gameHint);

        sideTable = new TableLayoutPanel();
        sideTable.Dock = DockStyle.Fill;
        sideTable.ColumnCount = 1;
        sideTable.RowCount = 4;
        sideTable.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        sideTable.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        sideTable.RowStyles.Add(new RowStyle(SizeType.Absolute, 286));
        sideTable.RowStyles.Add(new RowStyle(SizeType.Absolute, 172));
        sideTable.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        sideTable.Controls.Add(gameStatus, 0, 0);
        sideTable.Controls.Add(mini, 0, 1);
        sideTable.Controls.Add(inv, 0, 2);
        sideTable.Controls.Add(gameHint, 0, 3);

        sidePanel = new Panel();
        sidePanel.Dock = DockStyle.Right;
        sidePanel.Width = 300;
        sidePanel.Padding = new Padding(10, 14, 10, 10);
        sidePanel.Visible = false;
        sidePanel.Controls.Add(sideTable);

        moveTimer = new System.Windows.Forms.Timer();
        moveTimer.Interval = 120;
        moveTimer.Tick += MoveTick;
    }

    void SetGamePanel(bool on) { SetGamePanel(on, true); }

    void SetGamePanel(bool on, bool resize)
    {
        if (on == gameOn) return;
        gameOn = on;
        sidePanel.Visible = on;
        if (resize && WindowState == FormWindowState.Normal) Width += on ? sidePanel.Width : -sidePanel.Width;
        gameBtn.Text = on ? "Hide panel" : "Game panel";
        if (on) StartGame(); else StopGame();
        SaveSettings();
    }

    void StartGame()
    {
        gen = gen + 1;
        int my = gen;
        gameRun = true;
        moveBusy = false;
        lock (moveJobs) { moveJobs.Clear(); }
        lock (miscJobs) { miscJobs.Clear(); }
        StartThread(delegate { PollLoop(my); });
        StartThread(delegate { ActionLoop(my, moveJobs); });
        StartThread(delegate { ActionLoop(my, miscJobs); });
        moveTimer.Start();
    }

    void StopGame()
    {
        gameRun = false;
        moveTimer.Stop();
        held.Clear();
    }

    void StartThread(ThreadStart ts)
    {
        Thread t = new Thread(ts);
        t.IsBackground = true;
        t.Start();
    }

    // ---- polling (background thread): player, entities, nearby blocks, inventory ----
    void PollLoop(int my)
    {
        Mcp m = new Mcp(mcpPort);
        int tick = 0;
        while (gameRun && gen == my)
        {
            try
            {
                if (!m.Ok && !m.Init())
                {
                    SetOffline("MCC's MCP server isn't reachable on 127.0.0.1:" + mcpPort + ". In MCC's config set [ChatBot.McpServer] Enabled = true, then (re)start MCC.");
                    Thread.Sleep(2000);
                    continue;
                }
                if (!PollState(m))
                {
                    SetOffline("Connected to MCC, but it isn't in a server yet. " + m.LastError);
                    Thread.Sleep(1000);
                    continue;
                }
                if (tick % 2 == 0) PollEntities(m);
                if (tick % 3 == 0) PollMap(m);
                if (tick % 6 == 0 || invDirty) { invDirty = false; PollInventory(m); }
                tick++;
                RefreshGameUi();
            }
            catch { }
            Thread.Sleep(350);
        }
    }

    void SetOffline(string msg)
    {
        lock (gs) { gs.Valid = false; gs.Status = msg; }
        RefreshGameUi();
    }

    void RefreshGameUi()
    {
        try
        {
            BeginInvoke((MethodInvoker)delegate
            {
                UpdateGameLabel();
                mini.Invalidate();
                inv.Invalidate();
            });
        }
        catch { }
    }

    void UpdateGameLabel()
    {
        string t;
        lock (gs)
        {
            if (gs.Valid)
                t = string.Format(CultureInfo.InvariantCulture, "{0}   x {1:0.0}  y {2:0}  z {3:0.0}   HP {4:0}", gs.User, gs.X, gs.Y, gs.Z, gs.Health);
            else
                t = gs.Status;
        }
        gameStatus.Text = t;
    }

    bool PollState(Mcp m)
    {
        Dictionary<string, object> d = m.Call("mcc_player_state", null);
        if (d == null) { lock (gs) { gs.Valid = false; } return false; }
        lock (gs)
        {
            gs.Valid = true;
            string u = G.Str(G.Get(d, "username"));
            if (u != null) gs.User = u;
            Dictionary<string, object> loc = G.D(G.Get(d, "location"));
            gs.X = G.Num(G.Get(loc, "x"), gs.X);
            gs.Y = G.Num(G.Get(loc, "y"), gs.Y);
            gs.Z = G.Num(G.Get(loc, "z"), gs.Z);
            if (DateTime.UtcNow > yawHold)
            {
                gs.Yaw = G.Num(G.Get(d, "yaw"), gs.Yaw);
                gs.Pitch = G.Num(G.Get(d, "pitch"), gs.Pitch);
            }
            gs.Health = G.Num(G.Get(d, "health"), gs.Health);
            if (DateTime.UtcNow > yawHold) gs.Hotbar = (int)G.Num(G.Get(d, "currentSlot"), gs.Hotbar);
        }
        return true;
    }

    void PollEntities(Mcp m)
    {
        int r;
        lock (gs) { r = gs.Radius; }
        Dictionary<string, object> d = m.Call("mcc_entities_list", "{\"maxCount\":300,\"radius\":" + (r + 8) + "}");
        if (d == null) return;
        List<object> el = G.L(G.Get(d, "entities"));
        if (el == null) return;
        List<Ent> res = new List<Ent>();
        foreach (object o in el)
        {
            Dictionary<string, object> ed = G.D(o);
            if (ed == null) continue;
            string type = G.Str(G.Get(ed, "type")) ?? "";
            if (type == "ArmorStand") continue;
            Ent en = new Ent();
            en.Type = type;
            en.Name = G.Str(G.Get(ed, "name"));
            en.X = G.Num(G.Get(ed, "x"), 0);
            en.Y = G.Num(G.Get(ed, "y"), 0);
            en.Z = G.Num(G.Get(ed, "z"), 0);
            res.Add(en);
        }
        lock (gs) { gs.Ents = res; }
    }

    void PollMap(Mcp m)
    {
        int r;
        double px, py, pz;
        lock (gs) { r = gs.Radius; px = gs.X; py = gs.Y; pz = gs.Z; }
        Dictionary<string, object> d = m.Call("mcc_block_scan", "{\"radius\":" + r + ",\"maxCount\":20000}");
        if (d == null) return;
        DumpScan(m.LastRaw);
        Scan sc = MapUtil.ParseScan(d, px, py, pz, r);
        if (sc != null) { lock (gs) { gs.Map = sc; } }
    }

    // Saves the first block-scan reply so the parser can be adjusted if MCC formats it differently.
    void DumpScan(string raw)
    {
        if (scanDumped || raw == null) return;
        scanDumped = true;
        try
        {
            string p = Path.Combine(Path.GetDirectoryName(settingsPath), "mcp-blockscan-sample.txt");
            File.WriteAllText(p, raw.Length > 6000 ? raw.Substring(0, 6000) : raw, new UTF8Encoding(false));
        }
        catch { }
    }

    void PollInventory(Mcp m)
    {
        Dictionary<string, object> d = m.Call("mcc_inventory_snapshot", "{\"inventoryId\":0}");
        if (d == null) return;
        List<object> sl = G.L(G.Get(d, "slots"));
        if (sl == null) return;
        Dictionary<int, Slot> map = new Dictionary<int, Slot>();
        foreach (object o in sl)
        {
            Dictionary<string, object> sd = G.D(o);
            if (sd == null) continue;
            string type = G.Str(G.Get(sd, "type"));
            if (type == null) continue;
            int idx = (int)G.Num(G.Get(sd, "slot"), -1);
            if (idx < 0) continue;
            Slot it = new Slot();
            it.Type = type;
            it.Count = (int)G.Num(G.Get(sd, "count"), 1);
            map[idx] = it;
        }
        lock (gs) { gs.Slots = map; }
    }

    // ---- actions (background threads): movement runs on its own connection so turning never waits for a walk ----
    void ActionLoop(int my, Queue<Action<Mcp>> q)
    {
        Mcp m = new Mcp(mcpPort);
        while (gameRun && gen == my)
        {
            Action<Mcp> job = null;
            lock (q)
            {
                if (q.Count == 0) Monitor.Wait(q, 400);
                if (q.Count > 0) job = q.Dequeue();
            }
            if (job == null) continue;
            try
            {
                if (!m.Ok) m.Init();
                job(m);
            }
            catch { }
        }
    }

    void Enqueue(Queue<Action<Mcp>> q, Action<Mcp> job)
    {
        lock (q)
        {
            if (q.Count > 20) q.Clear();
            q.Enqueue(job);
            Monitor.Pulse(q);
        }
    }

    int SurfaceY(double wx, double wz, double refY)
    {
        lock (gs)
        {
            Scan m = gs.Map;
            if (m != null)
            {
                int n = m.R * 2 + 1;
                int ix = (int)Math.Floor(wx) - (m.Cx - m.R);
                int iz = (int)Math.Floor(wz) - (m.Cz - m.R);
                if (ix >= 0 && iz >= 0 && ix < n && iz < n && m.Top[ix, iz] != int.MinValue)
                    return m.Top[ix, iz] + 1;
            }
        }
        return (int)Math.Floor(refY);
    }

    void EnqueueMove(double x, double y, double z, int timeoutMs)
    {
        if (moveBusy && (DateTime.UtcNow - moveBusySince).TotalSeconds > 5) moveBusy = false; // un-stick a lost job
        if (moveBusy) return;
        moveBusy = true;
        moveBusySince = DateTime.UtcNow;
        lastTx = x; lastTz = z; lastMoveAt = DateTime.UtcNow;
        string args = "{\"x\":" + MapUtil.F(x) + ",\"y\":" + MapUtil.F(y) + ",\"z\":" + MapUtil.F(z) + ",\"timeoutMs\":" + timeoutMs + "}";
        Enqueue(moveJobs, delegate(Mcp m)
        {
            try { m.Call("mcc_move_to", args); }
            finally { moveBusy = false; }
        });
    }

    void OnWalk(double wx, double wz)
    {
        double py;
        lock (gs) { py = gs.Y; }
        EnqueueMove(Math.Floor(wx) + 0.5, SurfaceY(wx, wz, py), Math.Floor(wz) + 0.5, 10000);
    }

    // Held W/A/S/D: keep stepping a couple of blocks in that direction relative to where you face.
    void MoveTick(object sender, EventArgs ev)
    {
        if (!gameOn || moveBusy) return;
        bool w = held.Contains(Keys.W), a = held.Contains(Keys.A), s = held.Contains(Keys.S), d = held.Contains(Keys.D);
        if (!(w || a || s || d)) return;
        double px, py, pz, yaw;
        bool valid;
        lock (gs) { valid = gs.Valid; px = gs.X; py = gs.Y; pz = gs.Z; yaw = gs.Yaw; }
        if (!valid) return;
        double yr = yaw * Math.PI / 180.0;
        double fx = -Math.Sin(yr), fz = Math.Cos(yr);
        double rx = -Math.Cos(yr), rz = -Math.Sin(yr);
        double vx = 0, vz = 0;
        if (w) { vx += fx; vz += fz; }
        if (s) { vx -= fx; vz -= fz; }
        if (d) { vx += rx; vz += rz; }
        if (a) { vx -= rx; vz -= rz; }
        double len = Math.Sqrt(vx * vx + vz * vz);
        if (len < 0.01) return;
        double step = held.Contains(Keys.ControlKey) ? 6.0 : 4.0;
        // the polled position lags behind; while we're mid-walk, chain from the last target instead
        if ((DateTime.UtcNow - lastMoveAt).TotalMilliseconds < 900) { px = lastTx; pz = lastTz; }
        double tx = Math.Floor(px + vx / len * step) + 0.5;
        double tz = Math.Floor(pz + vz / len * step) + 0.5;
        EnqueueMove(tx, SurfaceY(tx, tz, py), tz, 1200);
    }

    void Turn(double delta)
    {
        double yaw, pitch;
        lock (gs)
        {
            yawHold = DateTime.UtcNow.AddMilliseconds(700);
            gs.Yaw += delta;
            if (gs.Yaw > 180) gs.Yaw -= 360;
            if (gs.Yaw < -180) gs.Yaw += 360;
            yaw = gs.Yaw;
            pitch = gs.Pitch;
        }
        string args = "{\"yaw\":" + MapUtil.F(yaw) + ",\"pitch\":" + MapUtil.F(pitch) + "}";
        Enqueue(miscJobs, delegate(Mcp m) { m.Call("mcc_look_angles", args); });
        mini.Invalidate();
    }

    void SelectHotbar(int n)
    {
        yawHold = DateTime.UtcNow.AddMilliseconds(700);
        lock (gs) { gs.Hotbar = n - 1; }
        string args = "{\"slot\":" + n + "}";
        Enqueue(miscJobs, delegate(Mcp m) { m.Call("mcc_change_hotbar_slot", args); });
        inv.Invalidate();
    }

    void Toggle(string tool, bool on)
    {
        string args = "{\"enabled\":" + (on ? "true" : "false") + "}";
        Enqueue(miscJobs, delegate(Mcp m) { m.Call(tool, args); });
    }

    bool AnyWasd() { return held.Contains(Keys.W) || held.Contains(Keys.A) || held.Contains(Keys.S) || held.Contains(Keys.D); }

    // Cancel the current walk by asking to path to where we already are.
    void StopMove()
    {
        if (!gameOn) return;
        double px, py, pz; bool valid;
        lock (gs) { valid = gs.Valid; px = gs.X; py = gs.Y; pz = gs.Z; }
        if (!valid) return;
        lastMoveAt = DateTime.MinValue;
        string args = "{\"x\":" + MapUtil.F(Math.Floor(px) + 0.5) + ",\"y\":" + MapUtil.F(Math.Floor(py)) + ",\"z\":" + MapUtil.F(Math.Floor(pz) + 0.5) + ",\"timeoutMs\":600}";
        Enqueue(miscJobs, delegate(Mcp m) { m.Call("mcc_move_to", args); });
    }

    void ReleaseKeys()
    {
        bool wasMoving = AnyWasd();
        bool sneak = held.Contains(Keys.ShiftKey), sprint = held.Contains(Keys.ControlKey);
        held.Clear();
        if (!gameOn) return;
        if (sneak) Toggle("mcc_toggle_sneak", false);
        if (sprint) Toggle("mcc_toggle_sprint", false);
        if (wasMoving) StopMove();
    }

    void GameKeyDown(object sender, KeyEventArgs e)
    {
        Keys k = e.KeyCode;
        if (k == Keys.W || k == Keys.A || k == Keys.S || k == Keys.D) { held.Add(k); e.Handled = true; }
        else if (k == Keys.Left || k == Keys.Q) { Turn(-30); e.Handled = true; }
        else if (k == Keys.Right || k == Keys.E) { Turn(30); e.Handled = true; }
        else if (k >= Keys.D1 && k <= Keys.D9) { SelectHotbar(k - Keys.D1 + 1); e.Handled = true; }
        else if (k >= Keys.NumPad1 && k <= Keys.NumPad9) { SelectHotbar(k - Keys.NumPad1 + 1); e.Handled = true; }
        else if (k == Keys.ShiftKey) { if (held.Add(k)) Toggle("mcc_toggle_sneak", true); e.Handled = true; }
        else if (k == Keys.ControlKey) { if (held.Add(k)) Toggle("mcc_toggle_sprint", true); e.Handled = true; }
        if (e.Handled) e.SuppressKeyPress = true;
    }

    void GameKeyUp(object sender, KeyEventArgs e)
    {
        Keys k = e.KeyCode;
        if (!held.Remove(k)) return;
        if ((k == Keys.W || k == Keys.A || k == Keys.S || k == Keys.D) && !AnyWasd()) StopMove();
        if (k == Keys.ShiftKey) Toggle("mcc_toggle_sneak", false);
        else if (k == Keys.ControlKey) Toggle("mcc_toggle_sprint", false);
    }

    void OnSlotClick(int slot, MouseButtons button, bool shift)
    {
        string act = "LeftClick";
        if (button == MouseButtons.Right) act = "RightClick";
        else if (button == MouseButtons.Middle) act = "MiddleClick";
        else if (shift) act = "ShiftClick";
        string args = "{\"inventoryId\":0,\"slotId\":" + slot + ",\"actionType\":\"" + act + "\"}";
        Enqueue(miscJobs, delegate(Mcp m)
        {
            m.Call("mcc_inventory_window_action", args);
            Thread.Sleep(150);
            PollInventory(m);
            RefreshGameUi();
        });
    }

    // ---------- widgets ----------
    TextBox MakeBox()
    {
        TextBox t = new TextBox();
        t.Dock = DockStyle.Fill;
        t.BorderStyle = BorderStyle.FixedSingle;
        t.Font = new Font("Segoe UI", 10f);
        t.Margin = new Padding(3, 4, 3, 4);
        t.KeyDown += EditKeys;
        fields.Add(t);
        return t;
    }

    Button MakeButton(string text)
    {
        Button b = new PillButton();
        b.Text = text;
        b.FlatStyle = FlatStyle.Flat;
        b.FlatAppearance.BorderSize = 0;
        b.Font = new Font("Segoe UI Semibold", 9.5f);
        b.Size = new Size(84, 32);
        b.Cursor = Cursors.Hand;
        b.UseVisualStyleBackColor = false;
        return b;
    }

    void AddRow(TableLayoutPanel t, string label, Control c, Control extra)
    {
        int r = t.RowCount++;
        Label l = new Label();
        l.Text = label;
        l.AutoSize = true;
        l.Anchor = AnchorStyles.Left;
        l.Margin = new Padding(3, 8, 6, 3);
        dimLabels.Add(l);
        t.Controls.Add(l, 0, r);
        t.Controls.Add(c, 1, r);
        if (extra != null) t.Controls.Add(extra, 2, r);
    }

    // ---------- themes ----------
    void ApplyTheme(Theme t, bool rerender)
    {
        theme = t;
        BackColor = t.Bg;
        ForeColor = t.Text;

        root.BackColor = t.Panel;
        head.BackColor = t.Panel;
        form.BackColor = t.Panel;
        btns.BackColor = t.Panel;
        bottom.BackColor = t.Panel;
        bottomGap.BackColor = t.Panel;
        logWrap.BackColor = t.LogBg;
        log.BackColor = t.LogBg;
        log.ForeColor = t.Text;

        titleLabel.ForeColor = t.Text;
        titleLabel.BackColor = t.Panel;
        logoBox.BackColor = t.Panel;
        themeBox.BackColor = t.Field;
        themeBox.ForeColor = t.Text;
        separateBox.ForeColor = t.Dim;
        separateBox.BackColor = t.Panel;
        discordBox.ForeColor = t.Dim;
        discordBox.BackColor = t.Panel;
        discordRow.BackColor = t.Panel;
        saveLogBox.ForeColor = t.Dim;
        saveLogBox.BackColor = t.Panel;
        logRow.BackColor = t.Panel;
        StyleBtn(openLogsBtn, t.Field, t.Text);
        foreach (Label l in dimLabels) { l.ForeColor = t.Dim; l.BackColor = t.Panel; }
        foreach (TextBox b in fields) { b.BackColor = t.Field; b.ForeColor = t.Text; }

        if (sidePanel != null)
        {
            sidePanel.BackColor = t.Panel;
            sideTable.BackColor = t.Panel;
            gameStatus.ForeColor = t.Text;
            gameStatus.BackColor = t.Panel;
            mini.Th = t;
            inv.Th = t;
            mini.Invalidate();
            inv.Invalidate();
            StyleBtn(gameBtn, t.Field, t.Text);
        }

        if (jumpPill != null) { jumpPill.BackColor = t.Accent; jumpPill.ForeColor = t.AccentText; }
        StyleChrome();
        StyleBtn(launchBtn, t.Accent, t.AccentText);
        StyleBtn(sendBtn, t.Accent, t.AccentText);
        StyleBtn(browseBtn, t.Field, t.Text);
        StyleBtn(packBtn, t.Field, t.Text);
        StyleBtn(stopBtn, t.Field, t.Danger);

        if (themeBox.SelectedIndex != Array.IndexOf(Themes, t)) themeBox.SelectedIndex = Array.IndexOf(Themes, t);

        curFg = t.Text;
        curBold = false;
        if (rerender)
        {
            fades.Clear();
            log.Clear();
            ResetLinks();
            string h = history.ToString();
            if (h.Length > 0) AppendColored(h, false);
            SaveSettings();
        }
    }

    void StyleBtn(Button b, Color back, Color fore)
    {
        b.BackColor = back;
        b.ForeColor = fore;
    }

    static double Lum(Color c) { return 0.299 * c.R + 0.587 * c.G + 0.114 * c.B; }

    // ---------- keyboard: Ctrl+Backspace etc. ----------
    void EditKeys(object sender, KeyEventArgs e)
    {
        TextBox t = (TextBox)sender;
        if (e.Control && e.KeyCode == Keys.Back)
        {
            e.SuppressKeyPress = true; e.Handled = true;
            DeleteWordBack(t);
        }
        else if (e.Control && e.KeyCode == Keys.Delete)
        {
            e.SuppressKeyPress = true; e.Handled = true;
            DeleteWordForward(t);
        }
        else if (e.Control && e.KeyCode == Keys.A)
        {
            e.SuppressKeyPress = true; e.Handled = true;
            t.SelectAll();
        }
    }

    static void DeleteWordBack(TextBox t)
    {
        if (t.SelectionLength > 0) { t.SelectedText = ""; return; }
        int pos = t.SelectionStart;
        if (pos == 0) return;
        string s = t.Text;
        int i = pos;
        while (i > 0 && char.IsWhiteSpace(s[i - 1])) i--;
        while (i > 0 && !char.IsWhiteSpace(s[i - 1])) i--;
        t.Select(i, pos - i);
        t.SelectedText = "";
    }

    static void DeleteWordForward(TextBox t)
    {
        if (t.SelectionLength > 0) { t.SelectedText = ""; return; }
        int pos = t.SelectionStart;
        string s = t.Text;
        if (pos >= s.Length) return;
        int i = pos;
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        while (i < s.Length && !char.IsWhiteSpace(s[i])) i++;
        t.Select(pos, i - pos);
        t.SelectedText = "";
    }

    void InputKeyDown(object s, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Enter)
        {
            e.SuppressKeyPress = true;
            SendLine();
        }
        else if (e.KeyCode == Keys.Up && cmdHistory.Count > 0)
        {
            e.SuppressKeyPress = true;
            if (cmdIndex > 0) cmdIndex--;
            inputBox.Text = cmdHistory[cmdIndex];
            inputBox.SelectionStart = inputBox.TextLength;
        }
        else if (e.KeyCode == Keys.Down && cmdHistory.Count > 0)
        {
            e.SuppressKeyPress = true;
            if (cmdIndex < cmdHistory.Count - 1) { cmdIndex++; inputBox.Text = cmdHistory[cmdIndex]; }
            else { cmdIndex = cmdHistory.Count; inputBox.Text = ""; }
            inputBox.SelectionStart = inputBox.TextLength;
        }
    }

    // ---------- settings ----------
    // masks the MCC exe and item pack boxes with dots; the real text is still used for launching
    void ApplyHidePaths()
    {
        bool hide = hidePathsBox == null || hidePathsBox.Checked;
        exeBox.UseSystemPasswordChar = hide;
        packBox.UseSystemPasswordChar = hide;
    }

    void Browse(object s, EventArgs e)
    {
        OpenFileDialog d = new OpenFileDialog();
        d.Filter = "MinecraftClient.exe|*.exe";
        if (d.ShowDialog() == DialogResult.OK) exeBox.Text = d.FileName;
    }

    void BrowsePack(object s, EventArgs e)
    {
        OpenFileDialog d = new OpenFileDialog();
        d.Filter = "Resource pack (.zip) or Minecraft jar|*.zip;*.jar";
        if (d.ShowDialog() == DialogResult.OK) packBox.Text = d.FileName;
    }

    // blank = auto-detect the newest vanilla client jar in .minecraft\versions
    void ApplyPack()
    {
        ItemTex.SetPack(packBox.Text.Trim().Trim('"'));
        if (inv != null) inv.Invalidate();
    }

    // Looks for MinecraftClient.exe next to AerionCraft.exe (or in an "mcc" subfolder) so the zip works after extracting.
    static string FindMcc()
    {
        try
        {
            string b = AppDomain.CurrentDomain.BaseDirectory;
            string[] c = new string[] {
                Path.Combine(b, "MinecraftClient.exe"),
                Path.Combine(b, "mcc", "MinecraftClient.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "MinecraftClient.exe") };
            foreach (string f in c) if (File.Exists(f)) return f;
            return c[0];
        }
        catch { return "MinecraftClient.exe"; }
    }

    void LoadSettings()
    {
        try
        {
            if (!File.Exists(settingsPath)) return;
            foreach (string line in File.ReadAllLines(settingsPath, Encoding.UTF8))
            {
                int i = line.IndexOf('=');
                if (i < 0) continue;
                string k = line.Substring(0, i), v = line.Substring(i + 1);
                if (k == "exe") exeBox.Text = File.Exists(v.Trim().Trim('"')) ? v : FindMcc();
                else if (k == "login") loginBox.Text = v;
                else if (k == "pack") packBox.Text = v;
                else if (k == "hidepaths") hidePathsBox.Checked = (v != "0");
                else if (k == "win")
                {
                    string[] w = v.Split(',');
                    int a, b, c2, d2;
                    if (w.Length >= 4 && int.TryParse(w[0], out a) && int.TryParse(w[1], out b) && int.TryParse(w[2], out c2) && int.TryParse(w[3], out d2))
                        savedBounds = new Rectangle(a, b, c2, d2);
                    if (w.Length >= 5) savedMax = (w[4] == "1");
                }
                else if (k == "server") serverBox.Text = v;
                else if (k == "separate") separateBox.Checked = (v == "1");
                else if (k == "chatlog") saveLogBox.Checked = (v != "0");
                else if (k == "discord") discordBox.Checked = (v == "1");
                else if (k == "game") showGame = (v == "1");
                else if (k == "mcpport")
                {
                    int pp;
                    if (int.TryParse(v, out pp) && pp > 0 && pp < 65536) mcpPort = pp;
                }
                else if (k == "theme")
                {
                    for (int n = 0; n < Themes.Length; n++)
                        if (Themes[n].Name == v) theme = Themes[n];
                }
            }
        }
        catch { }
    }

    string WinString()
    {
        Rectangle r = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        return r.X + "," + r.Y + "," + r.Width + "," + r.Height + "," + (WindowState == FormWindowState.Maximized ? "1" : "0");
    }

    bool boundsRestored;

    void RestoreWindow()
    {
        if (savedBounds.IsEmpty || savedBounds.Width < MinimumSize.Width || savedBounds.Height < MinimumSize.Height) return;
        foreach (Screen sc in Screen.AllScreens)
        {
            if (sc.WorkingArea.IntersectsWith(savedBounds))
            {
                StartPosition = FormStartPosition.Manual;
                Bounds = savedBounds;
                boundsRestored = true; // saved width already includes the game panel
                if (savedMax) WindowState = FormWindowState.Maximized;
                return;
            }
        }
    }

    void SaveSettings()
    {
        if (loading) return;
        try
        {
            File.WriteAllLines(settingsPath, new string[] {
                "exe=" + exeBox.Text, "login=" + loginBox.Text, "server=" + serverBox.Text, "pack=" + packBox.Text, "hidepaths=" + (hidePathsBox.Checked ? "1" : "0"),
                "separate=" + (separateBox.Checked ? "1" : "0"), "chatlog=" + (saveLogBox.Checked ? "1" : "0"), "discord=" + (discordBox.Checked ? "1" : "0"),
                "win=" + WinString(), "theme=" + theme.Name, "game=" + (gameOn ? "1" : "0"), "mcpport=" + mcpPort }, Encoding.UTF8);
        }
        catch { }
    }

    // ---------- launching ----------
    void Launch(object s, EventArgs e)
    {
        string exe = exeBox.Text.Trim().Trim('"');
        if (!File.Exists(exe))
        {
            string alt = FindMcc();
            if (File.Exists(alt)) { exe = alt; exeBox.Text = alt; }
        }
        if (!File.Exists(exe))
        {
            MessageBox.Show("MinecraftClient.exe not found. Put it next to AerionCraft.exe or use Browse to locate it.", "AerionCraft");
            return;
        }
        if (loginBox.Text.Trim().Length == 0)
        {
            MessageBox.Show("Type a username in the Login box (offline mode, no password needed).", "AerionCraft");
            return;
        }
        SaveSettings();

        string login = loginBox.Text.Trim(), server = serverBox.Text.Trim();
        string args = "";
        if (login.Length > 0)
        {
            args = login + " -";
            if (server.Length > 0) args += " " + server;
        }

        ProcessStartInfo psi = new ProcessStartInfo();
        psi.FileName = exe;
        psi.Arguments = args;
        psi.WorkingDirectory = Path.GetDirectoryName(exe);

        if (separateBox.Checked)
        {
            psi.UseShellExecute = true;
            Process.Start(psi);
            return;
        }

        presence.SetActivity("Playing on " + (server.Length > 0 ? server : "a server"), "AerionCraft", NowUnix());

        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardInput = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.StandardOutputEncoding = new UTF8Encoding(false);
        psi.StandardErrorEncoding = new UTF8Encoding(false);

        fades.Clear();
        log.Clear();
        ResetLinks();
        history.Length = 0;
        curFg = theme.Text;
        curBold = false;
        try
        {
            proc = Process.Start(psi);
        }
        catch (Exception ex)
        {
            string em = ex.Message;
            if (hidePathsBox.Checked) em = em.Replace(exe, "<hidden>");
            AppendRaw("Failed to start: " + em + "\n");
            return;
        }
        if (saveLogBox.Checked && chatLog.Open(server))
            AppendRaw("[AerionCraft] Saving chat log to logs\\" + Path.GetFileName(chatLog.FilePath) + "\n");
        StartPump(proc.StandardOutput);
        StartPump(proc.StandardError);
        proc.EnableRaisingEvents = true;
        proc.Exited += delegate
        {
            try { BeginInvoke((MethodInvoker)delegate { SetRunning(false); presence.SetActivity("In the launcher", "AerionCraft", appStart); AppendRaw("\n[AerionCraft] MCC exited.\n");
                System.Windows.Forms.Timer ct = new System.Windows.Forms.Timer();
                ct.Interval = 500;
                ct.Tick += delegate { ct.Stop(); ct.Dispose(); if (proc == null || proc.HasExited) chatLog.Close(); };
                ct.Start(); }); } catch { }
        };
        SetRunning(true);
        inputBox.Focus();
    }

    void StartPump(StreamReader r)
    {
        Thread t = new Thread(delegate() { Pump(r); });
        t.IsBackground = true;
        t.Start();
    }

    void Pump(StreamReader r)
    {
        char[] buf = new char[2048];
        string pending = "";
        int n;
        try
        {
            while ((n = r.Read(buf, 0, buf.Length)) > 0)
            {
                pending += new string(buf, 0, n);
                int cut = pending.Length;

                Match m = IncompleteEsc.Match(pending);
                if (m.Success) cut = m.Index;
                if (cut > 0 && char.IsHighSurrogate(pending[cut - 1])) cut--;
                if (cut > 0 && pending[cut - 1] == '§') cut--;

                if (cut > 0)
                {
                    string ready = pending.Substring(0, cut);
                    pending = pending.Substring(cut);
                    Post(ready);
                }
            }
        }
        catch { }
        if (pending.Length > 0) Post(pending);
    }

    void Post(string text)
    {
        try { BeginInvoke((MethodInvoker)delegate { chatLog.Feed(text); AppendColored(text, true); }); } catch { }
    }

    // ---------- colour rendering ----------
    // ---- smooth fade-in for new chat lines ----
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
    class FadeRun { public int Start, Len; public Color Target; public DateTime T0; }
    List<FadeRun> fades = new List<FadeRun>();
    System.Windows.Forms.Timer fadeTimer;
    bool fadeCollect;
    const int FadeMs = 280;

    static Color Lerp(Color a, Color b, double t)
    {
        return Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
    }

    void StartFadeTimer()
    {
        if (fadeTimer == null)
        {
            fadeTimer = new System.Windows.Forms.Timer();
            fadeTimer.Interval = 25;
            fadeTimer.Tick += delegate { FadeStep(false); };
        }
        fadeTimer.Start();
    }

    void FadeStep(bool finishAll)
    {
        if (fades.Count == 0) { if (fadeTimer != null) fadeTimer.Stop(); return; }
        int selS = log.SelectionStart, selL = log.SelectionLength;
        busyScroll++;
        Point scrollKeep = Native.GetScroll(log.Handle);
        SendMessage(log.Handle, 0x000B, IntPtr.Zero, IntPtr.Zero); // stop redraw
        try
        {
        DateTime now = DateTime.UtcNow;
        for (int i = fades.Count - 1; i >= 0; i--)
        {
            FadeRun f = fades[i];
            double t = finishAll ? 1.0 : (now - f.T0).TotalMilliseconds / FadeMs;
            if (t > 1) t = 1;
            t = 1 - (1 - t) * (1 - t); // ease-out
            if (f.Start + f.Len <= log.TextLength)
            {
                log.Select(f.Start, f.Len);
                log.SelectionColor = Lerp(theme.LogBg, f.Target, t);
            }
            if (t >= 1.0) fades.RemoveAt(i);
        }
        log.Select(selS, selL);
        Native.SetScroll(log.Handle, scrollKeep);
        }
        catch { }
        finally
        {
            SendMessage(log.Handle, 0x000B, new IntPtr(1), IntPtr.Zero); // resume redraw
            log.Invalidate();
            busyScroll--;
        }
        if (fades.Count == 0 && fadeTimer != null) fadeTimer.Stop();
    }

    void AppendColored(string text, bool remember)
    {
        text = text.Replace("\r\n", "\n").Replace("\r", "");
        if (remember)
        {
            history.Append(text);
            if (history.Length > 300000) history.Remove(0, 100000);
        }
        fadeCollect = remember;
        bool stick = !remember || following;
        if (!remember) following = true;
        Point keep = stick ? new Point() : Native.GetScroll(log.Handle);
        busyScroll++;
        try
        {
        int pos = 0;
        foreach (Match m in Esc.Matches(text))
        {
            if (m.Index > pos) AppendWithSection(text.Substring(pos, m.Index - pos));
            if (m.Groups[2].Value == "m") ApplySgr(m.Groups[1].Value);
            pos = m.Index + m.Length;
        }
        if (pos < text.Length) AppendWithSection(text.Substring(pos));
        lineBufStart = log.TextLength - lineBuf.Length;
        ScanCurrentLine();
        fadeCollect = false;
        if (stick)
        {
            log.SelectionStart = log.TextLength;
            log.ScrollToCaret();
            if (jumpPill != null) jumpPill.Visible = false;
        }
        else
        {
            Native.SetScroll(log.Handle, keep);
            if (jumpPill != null) { jumpPill.Visible = true; jumpPill.BringToFront(); }
        }
        }
        finally { busyScroll--; fadeCollect = false; }
        if (remember && jumpPill != null) NotifyMention(text);
        if (fades.Count > 0) StartFadeTimer();
    }

    void AppendWithSection(string s)
    {
        int start = 0;
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '§' && i + 1 < s.Length)
            {
                if (i > start) WriteChunk(s.Substring(start, i - start));
                ApplySection(char.ToLower(s[i + 1]));
                i++;
                start = i + 1;
            }
        }
        if (start < s.Length) WriteChunk(s.Substring(start));
    }

    void ApplySection(char c)
    {
        string map = "0123456789abcdef";
        int idx = map.IndexOf(c);
        if (idx >= 0)
        {
            int[] rgb = new int[] {
                0x000000, 0x0000AA, 0x00AA00, 0x00AAAA, 0xAA0000, 0xAA00AA, 0xFFAA00, 0xAAAAAA,
                0x555555, 0x5555FF, 0x55FF55, 0x55FFFF, 0xFF5555, 0xFF55FF, 0xFFFF55, 0xFFFFFF };
            int v = rgb[idx];
            curFg = Color.FromArgb((v >> 16) & 255, (v >> 8) & 255, v & 255);
            curBold = false;
        }
        else if (c == 'r') { curFg = theme.Text; curBold = false; }
        else if (c == 'l') curBold = true;
    }

    void ApplySgr(string param)
    {
        if (param.Length == 0) param = "0";
        string[] parts = param.Split(';');
        List<int> p = new List<int>();
        foreach (string x in parts)
        {
            int v;
            if (int.TryParse(x, out v)) p.Add(v); else p.Add(0);
        }
        for (int i = 0; i < p.Count; i++)
        {
            int c = p[i];
            if (c == 0) { curFg = theme.Text; curBold = false; }
            else if (c == 1) curBold = true;
            else if (c == 22) curBold = false;
            else if (c >= 30 && c <= 37) curFg = Ansi16[c - 30];
            else if (c >= 90 && c <= 97) curFg = Ansi16[c - 90 + 8];
            else if (c == 39) curFg = theme.Text;
            else if (c == 38 || c == 48)
            {
                bool fg = (c == 38);
                if (i + 4 < p.Count && p[i + 1] == 2)
                {
                    if (fg) curFg = Color.FromArgb(Clamp(p[i + 2]), Clamp(p[i + 3]), Clamp(p[i + 4]));
                    i += 4;
                }
                else if (i + 2 < p.Count && p[i + 1] == 5)
                {
                    if (fg) curFg = Color256(p[i + 2]);
                    i += 2;
                }
            }
        }
    }

    static int Clamp(int v) { return v < 0 ? 0 : (v > 255 ? 255 : v); }

    static Color Color256(int n)
    {
        if (n < 16) return Ansi16[Math.Max(0, n)];
        if (n < 232)
        {
            n -= 16;
            int r = n / 36, g = (n / 6) % 6, b = n % 6;
            Func<int, int> lv = delegate(int x) { return x == 0 ? 0 : 55 + x * 40; };
            return Color.FromArgb(lv(r), lv(g), lv(b));
        }
        int gray = 8 + (Math.Min(n, 255) - 232) * 10;
        return Color.FromArgb(gray, gray, gray);
    }

    void WriteChunk(string s)
    {
        if (s.Length == 0) return;
        if (log.TextLength > 300000)
        {
            FadeStep(true);
            log.Select(0, 100000);
            log.SelectedText = "";
            ShiftLinks(100000);
        }
        log.SelectionStart = log.TextLength;
        log.SelectionLength = 0;
        Color c = curFg;
        // text that would vanish into the background falls back to the theme's normal text colour
        if (Math.Abs(Lum(c) - Lum(theme.LogBg)) < 50) c = theme.Text;
        WriteRuns(s, c);
    }

    // Splits text into runs so emoji and symbols use fonts that actually have them
    // (Consolas doesn't, which is what showed up as empty boxes).
    void WriteRuns(string s, Color c)
    {
        int i = 0;
        while (i < s.Length)
        {
            int kind = CharKind(s, i);
            int j = i + (char.IsHighSurrogate(s[i]) && i + 1 < s.Length ? 2 : 1);
            while (j < s.Length)
            {
                int k = CharKind(s, j);
                if (k != kind) break;
                j += (char.IsHighSurrogate(s[j]) && j + 1 < s.Length) ? 2 : 1;
            }
            Font f = kind == 2 ? fEmoji : (kind == 1 ? fSym : (curBold ? fBold : fNorm));
            log.SelectionStart = log.TextLength;
            log.SelectionLength = 0;
            int runStart = log.TextLength;
            log.SelectionColor = fadeCollect ? theme.LogBg : c;
            log.SelectionFont = f;
            log.AppendText(s.Substring(i, j - i));
            TrackText(s.Substring(i, j - i));
            if (fadeCollect)
            {
                FadeRun fr = new FadeRun();
                fr.Start = runStart; fr.Len = log.TextLength - runStart; fr.Target = c; fr.T0 = DateTime.UtcNow;
                fades.Add(fr);
            }
            i = j;
        }
    }

    // 0 = normal text, 1 = symbols/arrows, 2 = emoji
    static int CharKind(string s, int i)
    {
        char ch = s[i];
        if (char.IsSurrogate(ch)) return 2;
        if (ch == '️' || ch == '‍') return 2;
        if (ch >= '←' && ch <= '⯿' && !(ch >= '─' && ch <= '╿')) return 1;
        return 0;
    }

    void AppendRaw(string s)
    {
        AppendColored("\x1B[90m" + s + "\x1B[0m", true);
    }

    // ---------- input / control ----------
    void SendLine()
    {
        if (proc == null || proc.HasExited) return;
        string line = inputBox.Text;
        inputBox.Clear();
        if (line.Length > 0)
        {
            cmdHistory.Add(line);
            if (cmdHistory.Count > 100) cmdHistory.RemoveAt(0);
        }
        cmdIndex = cmdHistory.Count;
        try
        {
            byte[] bytes = new UTF8Encoding(false).GetBytes(line + "\n");
            proc.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
            proc.StandardInput.BaseStream.Flush();
        }
        catch { }
    }

    void SendRaw(string line)
    {
        if (proc == null || proc.HasExited) return;
        try
        {
            byte[] bytes = new UTF8Encoding(false).GetBytes(line + "\n");
            proc.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
            proc.StandardInput.BaseStream.Flush();
        }
        catch { }
    }

    // ---------- clickable chat buttons ----------
    // MCC only gives us plain text (the server's click events get dropped), so we recognise the
    // usual buttons by their text: WorldGuard [Add] [Rem] [Flags] Allow/Deny and page arrows, /tpaccept etc.
    List<ClickLink> links = new List<ClickLink>();
    StringBuilder lineBuf = new StringBuilder();
    int lineBufStart = 0;
    string lastRegion = null, flagsPageBase = null;
    Font ulNorm, ulBold;
    static readonly Regex FlagRx = new Regex(@"(?<![\w-])(?<flag>[a-z][a-z0-9-]*)\*?\s*\.{3,}\s*(?<opts>Allow Deny|String|Integer|Boolean|Double|Location|Set)", RegexOptions.Compiled);
    static readonly Regex PageRx = new Regex(@"(<<<\s+)?Page (\d+) of (\d+)(\s+>>>)?", RegexOptions.Compiled);
    static readonly Regex AddRemRx = new Regex(@"\[(Add|Rem)\]", RegexOptions.Compiled);
    static readonly Regex CmdRx = new Regex(@"(?<![\w/.:<>-])/(?<c>(?:rg|region)(?: [\w-]+){1,3}|[A-Za-z][A-Za-z0-9_:-]*)", RegexOptions.Compiled);
    static readonly Regex UrlRx = new Regex(@"https?://[^\s]+", RegexOptions.Compiled);
    static readonly string[] RunCmds = new string[] { "tpaccept", "tpdeny", "tpacancel", "tpyes", "tpno" };

    void ResetLinks()
    {
        links.Clear(); lineBuf.Length = 0; lineBufStart = 0; lastRegion = null; flagsPageBase = null;
    }

    void ShiftLinks(int n)
    {
        for (int i = links.Count - 1; i >= 0; i--)
        {
            links[i].Start -= n;
            if (links[i].Start < 0) links.RemoveAt(i);
        }
        lineBufStart -= n;
    }

    // called for every piece of text appended to the log
    void TrackText(string piece)
    {
        int idx;
        while ((idx = piece.IndexOf('\n')) >= 0)
        {
            lineBuf.Append(piece, 0, idx);
            ScanCurrentLine();
            lineBufStart += lineBuf.Length + 1;
            lineBuf.Length = 0;
            piece = piece.Substring(idx + 1);
        }
        lineBuf.Append(piece);
    }

    void AddLink(int baseStart, int idx, int len, string cmd, bool run)
    {
        ClickLink l = new ClickLink();
        l.Start = baseStart + idx; l.Len = len; l.Cmd = cmd; l.Run = run;
        if (l.Start < 0) return;
        links.Add(l);
    }

    void ScanCurrentLine()
    {
        if (lineBuf.Length == 0 || lineBufStart < 0) return;
        for (int i = links.Count - 1; i >= 0; i--)
            if (links[i].Start >= lineBufStart) links.RemoveAt(i);
        int before = links.Count;
        string ln = lineBuf.ToString();
        if (ln.IndexOf('⇨') < 0)   // never make links out of player chat
            ScanLine(ln, lineBufStart);
        for (int i = before; i < links.Count; i++) StyleLink(links[i]);
    }

    void ScanLine(string ln, int b)
    {
        Match rm = Regex.Match(ln, @"Flags for (\S+) -");
        if (rm.Success) { lastRegion = rm.Groups[1].Value; flagsPageBase = lastRegion; }
        rm = Regex.Match(ln, @"Region: (\S+) \(type=");
        if (rm.Success) lastRegion = rm.Groups[1].Value;
        string R = lastRegion;

        if (R != null)
        {
            // [Add] / [Rem] next to Owners: / Members:  (fills the chat box so you can type the name)
            foreach (Match m in AddRemRx.Matches(ln))
            {
                int o = ln.LastIndexOf("Owners:", m.Index, StringComparison.Ordinal);
                int mb = ln.LastIndexOf("Members:", m.Index, StringComparison.Ordinal);
                if (o < 0 && mb < 0) continue;
                string who = o > mb ? "owner" : "member";
                string verb = m.Groups[1].Value == "Add" ? "add" : "remove";
                AddLink(b, m.Index, m.Length, "/rg " + verb + who + " " + R + " ", false);
            }
            int fi = ln.IndexOf("[Flags]", StringComparison.Ordinal);
            if (fi >= 0) AddLink(b, fi, 7, "/rg flags " + R, true);

            // flag list: Allow / Deny / String ...
            foreach (Match m in FlagRx.Matches(ln))
            {
                string flag = m.Groups["flag"].Value;
                Group g = m.Groups["opts"];
                if (g.Value == "Allow Deny")
                {
                    AddLink(b, g.Index, 5, "/rg flag " + R + " " + flag + " allow", true);
                    AddLink(b, g.Index + 6, 4, "/rg flag " + R + " " + flag + " deny", true);
                }
                else AddLink(b, g.Index, g.Length, "/rg flag " + R + " " + flag + " ", false);
            }
        }

        // <<< Page 1 of 7 >>>
        if (flagsPageBase != null)
        {
            Match pm = PageRx.Match(ln);
            if (pm.Success)
            {
                int pg = int.Parse(pm.Groups[2].Value), total = int.Parse(pm.Groups[3].Value);
                if (pm.Groups[1].Success && pg > 1)
                    AddLink(b, pm.Groups[1].Index, 3, "/rg flags " + flagsPageBase + " " + (pg - 1), true);
                if (pm.Groups[4].Success && pg < total)
                    AddLink(b, pm.Groups[4].Index + pm.Groups[4].Length - 3, 3, "/rg flags " + flagsPageBase + " " + (pg + 1), true);
            }
        }

        // generic /commands (fill the chat box) and links
        foreach (Match m in CmdRx.Matches(ln))
        {
            string cmd = "/" + m.Groups["c"].Value;
            string word = m.Groups["c"].Value.ToLowerInvariant();
            bool run = Array.IndexOf(RunCmds, word) >= 0;
            if (!run && cmd.Length < 3) continue;
            bool overlap = false;
            foreach (ClickLink x in links)
                if (x.Start < b + m.Index + m.Length && b + m.Index < x.Start + x.Len) { overlap = true; break; }
            if (overlap) continue;
            AddLink(b, m.Index, m.Length, run ? cmd : cmd + " ", run);
        }
        foreach (Match m in UrlRx.Matches(ln))
        {
            string u = m.Value.TrimEnd('.', ',', ')', '!', '?');
            ClickLink l = new ClickLink();
            l.Start = b + m.Index; l.Len = u.Length; l.Url = u;
            if (l.Start >= 0) links.Add(l);
        }
    }

    void StyleLink(ClickLink l)
    {
        try
        {
            if (l.Start + l.Len > log.TextLength) return;
            if (ulNorm == null) { ulNorm = new Font(fNorm, FontStyle.Underline); ulBold = new Font(fBold, FontStyle.Underline | FontStyle.Bold); }
            log.Select(l.Start, l.Len);
            Font f = log.SelectionFont;
            log.SelectionFont = (f != null && f.Bold) ? ulBold : ulNorm;
            log.SelectionStart = log.TextLength;
            log.SelectionLength = 0;
        }
        catch { }
    }

    ClickLink HitLink(Point pt)
    {
        if (links.Count == 0 || log.TextLength == 0) return null;
        int ci = log.GetCharIndexFromPosition(pt);
        if (ci < 0 || ci >= log.TextLength) return null;
        Point p0 = log.GetPositionFromCharIndex(ci);
        if (pt.Y < p0.Y - 2 || pt.Y > p0.Y + log.Font.Height + 4) return null;
        Point p1 = log.GetPositionFromCharIndex(ci + 1);
        int right = (p1.Y == p0.Y && p1.X > p0.X) ? p1.X : p0.X + 12;
        if (pt.X < p0.X || pt.X > right) return null;
        for (int i = links.Count - 1; i >= 0; i--)
            if (ci >= links[i].Start && ci < links[i].Start + links[i].Len) return links[i];
        return null;
    }

    void LogLinkMove(object sender, MouseEventArgs e)
    {
        log.Hand = (e.Button == MouseButtons.None) && HitLink(e.Location) != null;
    }

    void LogLinkUp(object sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left || log.SelectionLength != 0) return;
        ClickLink l = HitLink(e.Location);
        if (l == null) return;
        if (l.Url != null)
        {
            try { Process.Start(l.Url); } catch { }
        }
        else if (l.Run) SendRaw(l.Cmd);
        else
        {
            inputBox.Text = l.Cmd;
            inputBox.Focus();
            inputBox.SelectionStart = inputBox.TextLength;
            inputBox.SelectionLength = 0;
        }
    }

    void SetRunning(bool running)
    {
        launchBtn.Enabled = !running;
        stopBtn.Enabled = running;
        inputBox.Enabled = running;
        sendBtn.Enabled = running;
    }

    void Stop(object s, EventArgs e)
    {
        Process target = proc;
        try
        {
            if (proc != null && !proc.HasExited)
            {
                byte[] bytes = Encoding.ASCII.GetBytes("/quit\n");
                proc.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
                proc.StandardInput.BaseStream.Flush();
            }
        }
        catch { }
        System.Windows.Forms.Timer tm = new System.Windows.Forms.Timer();
        tm.Interval = 3000;
        tm.Tick += delegate
        {
            tm.Stop(); tm.Dispose();
            try { if (target != null && !target.HasExited) target.Kill(); } catch { }
        };
        tm.Start();
    }

    void KillProc()
    {
        try { if (proc != null && !proc.HasExited) proc.Kill(); } catch { }
    }
}

// ====================================================================
//  Game panel support: tiny JSON reader, MCC MCP client, minimap, inventory
// ====================================================================

// Minimal JSON parser (objects -> Dictionary, arrays -> List<object>, numbers -> double).
class JsonReader
{
    string s;
    int i;

    public static object Parse(string text)
    {
        JsonReader j = new JsonReader();
        j.s = text;
        j.i = 0;
        return j.Val();
    }

    void Ws() { while (i < s.Length && char.IsWhiteSpace(s[i])) i++; }

    object Val()
    {
        Ws();
        if (i >= s.Length) throw new FormatException("eof");
        char c = s[i];
        if (c == '{') return Obj();
        if (c == '[') return Arr();
        if (c == '"') return Str();
        if (c == 't') { i += 4; return true; }
        if (c == 'f') { i += 5; return false; }
        if (c == 'n') { i += 4; return null; }
        return Num();
    }

    Dictionary<string, object> Obj()
    {
        Dictionary<string, object> d = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        i++;
        Ws();
        if (s[i] == '}') { i++; return d; }
        while (true)
        {
            Ws();
            string k = Str();
            Ws();
            if (s[i] != ':') throw new FormatException("colon");
            i++;
            d[k] = Val();
            Ws();
            if (s[i] == ',') { i++; continue; }
            if (s[i] == '}') { i++; return d; }
            throw new FormatException("object");
        }
    }

    List<object> Arr()
    {
        List<object> l = new List<object>();
        i++;
        Ws();
        if (s[i] == ']') { i++; return l; }
        while (true)
        {
            l.Add(Val());
            Ws();
            if (s[i] == ',') { i++; continue; }
            if (s[i] == ']') { i++; return l; }
            throw new FormatException("array");
        }
    }

    string Str()
    {
        if (s[i] != '"') throw new FormatException("string");
        i++;
        StringBuilder b = new StringBuilder();
        while (i < s.Length)
        {
            char c = s[i++];
            if (c == '"') return b.ToString();
            if (c == '\\')
            {
                char e = s[i++];
                switch (e)
                {
                    case 'n': b.Append('\n'); break;
                    case 't': b.Append('\t'); break;
                    case 'r': b.Append('\r'); break;
                    case 'b': b.Append('\b'); break;
                    case 'f': b.Append('\f'); break;
                    case 'u':
                        b.Append((char)Convert.ToInt32(s.Substring(i, 4), 16));
                        i += 4;
                        break;
                    default: b.Append(e); break;
                }
            }
            else b.Append(c);
        }
        throw new FormatException("unterminated string");
    }

    object Num()
    {
        int st = i;
        while (i < s.Length && "+-0123456789.eE".IndexOf(s[i]) >= 0) i++;
        if (i == st) throw new FormatException("number");
        return double.Parse(s.Substring(st, i - st), CultureInfo.InvariantCulture);
    }
}

// Small null-safe accessors for parsed JSON.
static class G
{
    public static Dictionary<string, object> D(object o) { return o as Dictionary<string, object>; }
    public static List<object> L(object o) { return o as List<object>; }
    public static string Str(object o) { return o as string; }

    public static object Get(Dictionary<string, object> d, string k)
    {
        object v;
        if (d != null && d.TryGetValue(k, out v)) return v;
        return null;
    }

    public static double Num(object o, double def)
    {
        if (o is double) return (double)o;
        return def;
    }
}

// Talks to MCC's built-in MCP server (http://127.0.0.1:PORT/mcp), same calls your probe.ps1 makes.
class Mcp
{
    string url, sid;
    int nextId = 10;
    public volatile bool Ok;
    public string LastError = "";
    public string LastRaw = "";

    public Mcp(int port) { url = "http://127.0.0.1:" + port + "/mcp"; }

    static string Unwrap(string text)
    {
        string tt = text.TrimStart();
        if (!tt.StartsWith("data:", StringComparison.Ordinal) && !tt.StartsWith("event:", StringComparison.Ordinal) && !tt.StartsWith("id:", StringComparison.Ordinal))
            return text;
        string best = null;
        foreach (string line in text.Split('\n'))
        {
            string t = line.Trim();
            if (!t.StartsWith("data:", StringComparison.Ordinal)) continue;
            t = t.Substring(5).Trim();
            if (t.Length == 0) continue;
            if (best == null || t.IndexOf("\"result\"", StringComparison.Ordinal) >= 0 || t.IndexOf("\"error\"", StringComparison.Ordinal) >= 0) best = t;
        }
        return best != null ? best : text;
    }

    string Send(string json, bool readSid)
    {
        System.Net.HttpWebRequest rq = (System.Net.HttpWebRequest)System.Net.WebRequest.Create(url);
        rq.Method = "POST";
        rq.ContentType = "application/json";
        rq.Accept = "application/json, text/event-stream";
        rq.Proxy = null;
        rq.Timeout = 30000;
        rq.ReadWriteTimeout = 30000;
        rq.ServicePoint.Expect100Continue = false;
        rq.ServicePoint.ConnectionLimit = 16; // default is 2: one slow walk request used to block polling and turning
        if (sid != null) rq.Headers["Mcp-Session-Id"] = sid;
        byte[] b = new UTF8Encoding(false).GetBytes(json);
        rq.ContentLength = b.Length;
        using (Stream os = rq.GetRequestStream()) os.Write(b, 0, b.Length);
        using (System.Net.HttpWebResponse rs = (System.Net.HttpWebResponse)rq.GetResponse())
        {
            if (readSid)
            {
                string h = rs.Headers["Mcp-Session-Id"];
                if (!string.IsNullOrEmpty(h)) sid = h;
            }
            using (StreamReader sr = new StreamReader(rs.GetResponseStream(), Encoding.UTF8))
                return Unwrap(sr.ReadToEnd());
        }
    }

    public bool Init()
    {
        sid = null;
        Ok = false;
        try
        {
            Send("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-03-26\",\"capabilities\":{},\"clientInfo\":{\"name\":\"aerioncraft\",\"version\":\"1\"}}}", true);
            try { Send("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}", false); } catch { }
            Ok = true;
        }
        catch (Exception ex) { LastError = ex.Message; }
        return Ok;
    }

    // Returns the tool's "data" object, or null on failure (LastError says why).
    public Dictionary<string, object> Call(string tool, string args)
    {
        try
        {
            string body = "{\"jsonrpc\":\"2.0\",\"id\":" + Interlocked.Increment(ref nextId) +
                ",\"method\":\"tools/call\",\"params\":{\"name\":\"" + tool + "\",\"arguments\":" + (args != null ? args : "{}") + "}}";
            string raw = Send(body, false);
            LastRaw = raw;
            Dictionary<string, object> root = JsonReader.Parse(raw) as Dictionary<string, object>;
            if (root == null) return null;
            Dictionary<string, object> err = G.D(G.Get(root, "error"));
            if (err != null) { LastError = G.Str(G.Get(err, "message")) ?? "error"; return null; }
            Dictionary<string, object> res = G.D(G.Get(root, "result"));
            if (res == null) return null;
            List<object> content = G.L(G.Get(res, "content"));
            if (content == null) return res;
            foreach (object item in content)
            {
                string text = G.Str(G.Get(G.D(item), "text"));
                if (text == null) continue;
                Dictionary<string, object> d = JsonReader.Parse(text) as Dictionary<string, object>;
                if (d == null) continue;
                object succ = G.Get(d, "success");
                if (succ is bool && !(bool)succ)
                {
                    LastError = G.Str(G.Get(d, "error")) ?? G.Str(G.Get(d, "message")) ?? "failed";
                    return null;
                }
                Dictionary<string, object> data = G.D(G.Get(d, "data"));
                return data != null ? data : d;
            }
            return res;
        }
        catch (System.Net.WebException ex)
        {
            LastError = ex.Message;
            System.Net.HttpWebResponse r = ex.Response as System.Net.HttpWebResponse;
            if (r == null || (int)r.StatusCode == 404 || (int)r.StatusCode == 400) Ok = false;
            return null;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return null;
        }
    }
}

class Ent { public string Type, Name; public double X, Y, Z; }
class Slot { public string Type; public int Count; }

class Scan
{
    public int Cx, Cz, R;
    public int[,] Top;
    public string[,] Name;
}

// Shared between the polling thread (writes whole objects) and the UI (reads under lock).
class GameState
{
    public bool Valid;
    public string User = "";
    public string Status = "Not connected";
    public double X, Y, Z, Yaw, Pitch, Health;
    public int Hotbar;
    public int Radius = 12;
    public List<Ent> Ents = new List<Ent>();
    public Dictionary<int, Slot> Slots = new Dictionary<int, Slot>();
    public Scan Map;
}

static class MapUtil
{
    public static string F(double v) { return v.ToString("0.###", CultureInfo.InvariantCulture); }

    public static double Lum(Color c) { return 0.299 * c.R + 0.587 * c.G + 0.114 * c.B; }

    public static string Pretty(string type)
    {
        return Regex.Replace(type, "(?<=[a-z0-9])(?=[A-Z])", " ");
    }

    public static string Abbrev(string type)
    {
        string[] w = Pretty(type).Split(' ');
        StringBuilder sb = new StringBuilder();
        foreach (string x in w)
            if (x.Length > 0 && sb.Length < 3) sb.Append(char.ToUpperInvariant(x[0]));
        return sb.ToString();
    }

    static int Clamp255(double v) { return v < 0 ? 0 : (v > 255 ? 255 : (int)v); }

    public static Color Shade(Color c, double dy)
    {
        if (dy > 8) dy = 8;
        if (dy < -8) dy = -8;
        double f = 1.0 + dy * 0.035;
        return Color.FromArgb(Clamp255(c.R * f), Clamp255(c.G * f), Clamp255(c.B * f));
    }

    // Works for both block names and item names.
    public static Color ColorFor(string name)
    {
        string n = name.ToLowerInvariant();
        if (n.Contains("netherite")) return Color.FromArgb(78, 66, 82);
        if (n.Contains("diamond")) return Color.FromArgb(70, 205, 200);
        if (n.Contains("gold")) return Color.FromArgb(232, 192, 56);
        if (n.Contains("lava")) return Color.FromArgb(230, 110, 30);
        if (n.Contains("water")) return Color.FromArgb(52, 96, 200);
        if (n.Contains("leather")) return Color.FromArgb(150, 84, 52);
        if (n.Contains("disc")) return Color.FromArgb(52, 52, 60);
        if (n.Contains("sculk")) return Color.FromArgb(18, 74, 86);
        if (n.Contains("snow")) return Color.FromArgb(240, 244, 248);
        if (n.Contains("glass")) return Color.FromArgb(170, 210, 222);
        if (n.Contains("leaves")) return Color.FromArgb(50, 110, 40);
        if (n.Contains("grass") || n.Contains("fern") || n.Contains("moss")) return Color.FromArgb(96, 150, 60);
        if (n.Contains("sand")) return Color.FromArgb(218, 206, 150);
        if (n.Contains("dirt") || n.Contains("podzol") || n.Contains("mud") || n.Contains("farmland")) return Color.FromArgb(121, 85, 58);
        if (n.Contains("log") || n.Contains("wood") || n.Contains("plank") || n.Contains("stem") || n.Contains("boat") || n.Contains("trapdoor") || n.Contains("stick")) return Color.FromArgb(146, 110, 64);
        if (n.Contains("brick")) return Color.FromArgb(150, 84, 72);
        if (n.Contains("netherrack")) return Color.FromArgb(112, 42, 42);
        if (n.Contains("obsidian")) return Color.FromArgb(30, 20, 52);
        if (n.Contains("bedrock")) return Color.FromArgb(54, 54, 54);
        if (n.Contains("gravel")) return Color.FromArgb(132, 128, 124);
        if (n.Contains("clay")) return Color.FromArgb(160, 166, 182);
        if (n.Contains("ice")) return Color.FromArgb(160, 200, 245);
        if (n.Contains("iron") || n.Contains("chain")) return Color.FromArgb(196, 196, 202);
        if (n.Contains("stone") || n.Contains("cobble") || n.Contains("deepslate") || n.Contains("andesite") || n.Contains("diorite") || n.Contains("granite") || n.Contains("tuff")) return Color.FromArgb(125, 125, 130);
        int h = 7;
        foreach (char ch in n) h = h * 31 + ch;
        return Color.FromArgb(80 + (h & 127), 80 + ((h >> 7) & 127), 80 + ((h >> 14) & 127));
    }

    static bool GetPos(Dictionary<string, object> d, out double x, out double y, out double z)
    {
        x = 0; y = 0; z = 0;
        Dictionary<string, object> src = d;
        if (!(G.Get(d, "x") is double))
        {
            src = null;
            string[] keys = new string[] { "position", "pos", "location", "coordinates", "coords" };
            foreach (string k in keys)
            {
                Dictionary<string, object> sub = G.D(G.Get(d, k));
                if (sub != null) { src = sub; break; }
            }
            if (src == null) return false;
        }
        object ox = G.Get(src, "x"), oy = G.Get(src, "y"), oz = G.Get(src, "z");
        if (!(ox is double) || !(oz is double)) return false;
        x = (double)ox;
        z = (double)oz;
        y = (oy is double) ? (double)oy : 0;
        return true;
    }

    static List<object> FindBlockList(object node, int depth)
    {
        if (depth > 4) return null;
        Dictionary<string, object> d = node as Dictionary<string, object>;
        if (d == null) return null;
        foreach (KeyValuePair<string, object> kv in d)
        {
            List<object> l = kv.Value as List<object>;
            if (l != null && l.Count > 0)
            {
                Dictionary<string, object> first = l[0] as Dictionary<string, object>;
                double a, b, c;
                if (first != null && GetPos(first, out a, out b, out c)) return l;
            }
        }
        foreach (KeyValuePair<string, object> kv in d)
        {
            List<object> r = FindBlockList(kv.Value, depth + 1);
            if (r != null) return r;
        }
        return null;
    }

    static string BlockName(Dictionary<string, object> d)
    {
        string[] keys = new string[] { "type", "material", "block", "blockType", "blockName", "name", "id" };
        foreach (string k in keys)
        {
            string s = G.Str(G.Get(d, k));
            if (s != null) return s;
        }
        return null;
    }

    // Turns an mcc_block_scan result into a top-down height/name grid around the player.
    public static Scan ParseScan(Dictionary<string, object> data, double px, double py, double pz, int R)
    {
        List<object> list = FindBlockList(data, 0);
        if (list == null) return null;
        Scan sc = new Scan();
        sc.R = R;
        sc.Cx = (int)Math.Floor(px);
        sc.Cz = (int)Math.Floor(pz);
        int n = 2 * R + 1;
        sc.Top = new int[n, n];
        sc.Name = new string[n, n];
        for (int a = 0; a < n; a++)
            for (int b = 0; b < n; b++)
                sc.Top[a, b] = int.MinValue;
        double maxY = py + 2.5;
        foreach (object o in list)
        {
            Dictionary<string, object> d = o as Dictionary<string, object>;
            if (d == null) continue;
            double x, y, z;
            if (!GetPos(d, out x, out y, out z)) continue;
            if (y > maxY) continue;
            string name = BlockName(d);
            if (name == null) continue;
            string low = name.ToLowerInvariant();
            if (low.Contains("air")) continue;
            int ix = (int)Math.Floor(x) - (sc.Cx - R);
            int iz = (int)Math.Floor(z) - (sc.Cz - R);
            if (ix < 0 || iz < 0 || ix >= n || iz >= n) continue;
            int iy = (int)Math.Floor(y);
            if (iy > sc.Top[ix, iz])
            {
                sc.Top[ix, iz] = iy;
                sc.Name[ix, iz] = name;
            }
        }
        return sc;
    }
}

// Top-down minimap. North is up; the arrow shows the direction you face.
class MiniMap : Control
{
    public GameState St;
    public Theme Th;
    public event Action<double, double> WalkRequested;

    public MiniMap()
    {
        SetStyle(ControlStyles.Selectable | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        TabStop = true;
    }

    protected override bool IsInputKey(Keys keyData)
    {
        Keys k = keyData & Keys.KeyCode;
        if (k == Keys.Left || k == Keys.Right || k == Keys.Up || k == Keys.Down) return true;
        return base.IsInputKey(keyData);
    }

    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        Focus();
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left || St == null || WalkRequested == null) return;
        double px, pz;
        int r;
        bool valid;
        lock (St) { px = St.X; pz = St.Z; r = St.Radius; valid = St.Valid; }
        if (!valid) return;
        double sc = Math.Min(Width, Height) / (double)(2 * r + 1);
        WalkRequested(px + (e.X - Width / 2.0) / sc, pz + (e.Y - Height / 2.0) / sc);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (St == null) return;
        lock (St)
        {
            int r = St.Radius + (e.Delta > 0 ? -2 : 2);
            if (r < 6) r = 6;
            if (r > 18) r = 18;
            St.Radius = r;
        }
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        Theme th = Th;
        Color bg = th != null ? th.LogBg : Color.Black;
        Color fg = th != null ? th.Text : Color.White;
        Color dim = th != null ? th.Dim : Color.Gray;
        Color acc = th != null ? th.Accent : Color.LimeGreen;
        g.Clear(bg);
        if (St == null) return;

        double px, py, pz, yaw;
        int R;
        bool valid;
        Scan map;
        List<Ent> ents;
        string status;
        lock (St)
        {
            valid = St.Valid; px = St.X; py = St.Y; pz = St.Z; yaw = St.Yaw;
            R = St.Radius; map = St.Map; ents = St.Ents; status = St.Status;
        }

        using (Pen border = new Pen(Focused ? acc : dim, Focused ? 2f : 1f))
        {
            if (!valid)
            {
                using (SolidBrush tb = new SolidBrush(dim))
                using (StringFormat sf = new StringFormat())
                {
                    sf.Alignment = StringAlignment.Center;
                    sf.LineAlignment = StringAlignment.Center;
                    g.DrawString(status, Font, tb, new RectangleF(12, 12, Width - 24, Height - 24), sf);
                }
                g.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
                return;
            }

            int n = 2 * R + 1;
            float sc = Math.Min(Width, Height) / (float)n;
            float cx = Width / 2f, cy = Height / 2f;

            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.None;
            if (map != null)
            {
                int m = map.R * 2 + 1;
                for (int ix = 0; ix < m; ix++)
                {
                    for (int iz = 0; iz < m; iz++)
                    {
                        string nm = map.Name[ix, iz];
                        if (nm == null) continue;
                        double wx = map.Cx - map.R + ix, wz = map.Cz - map.R + iz;
                        float sx = (float)((wx - px) * sc + cx), sy = (float)((wz - pz) * sc + cy);
                        if (sx > Width || sy > Height || sx + sc < 0 || sy + sc < 0) continue;
                        Color c = MapUtil.Shade(MapUtil.ColorFor(nm), map.Top[ix, iz] - py);
                        using (SolidBrush b = new SolidBrush(c)) g.FillRectangle(b, sx, sy, sc + 1f, sc + 1f);
                    }
                }
            }

            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using (Font small = new Font("Segoe UI", 7f))
            {
                foreach (Ent en in ents)
                {
                    float ex = (float)((en.X - px) * sc + cx), ey = (float)((en.Z - pz) * sc + cy);
                    if (ex < 0 || ey < 0 || ex > Width || ey > Height) continue;
                    Color c;
                    float rad;
                    if (en.Type == "Player") { c = Color.White; rad = 3.5f; }
                    else if (en.Type == "Item") { c = Color.Gold; rad = 2f; }
                    else if (en.Type == "Arrow" || en.Type == "ExperienceOrb") continue;
                    else { c = Color.FromArgb(235, 90, 90); rad = 3f; }
                    using (SolidBrush b = new SolidBrush(c)) g.FillEllipse(b, ex - rad, ey - rad, rad * 2, rad * 2);
                    if (en.Type == "Player")
                    {
                        using (Pen p = new Pen(acc, 1f)) g.DrawEllipse(p, ex - rad, ey - rad, rad * 2, rad * 2);
                        if (en.Name != null)
                            using (SolidBrush tb = new SolidBrush(fg)) g.DrawString(en.Name, small, tb, ex + 5, ey - 6);
                    }
                }
            }

            // you: arrow pointing the way you face (Minecraft yaw 0 = south, 90 = west)
            double yr = yaw * Math.PI / 180.0;
            float fx = (float)(-Math.Sin(yr)), fz = (float)Math.Cos(yr);
            float qx = -fz, qz = fx;
            PointF[] tri = new PointF[] {
                new PointF(cx + fx * 9f, cy + fz * 9f),
                new PointF(cx - fx * 6f + qx * 5.5f, cy - fz * 6f + qz * 5.5f),
                new PointF(cx - fx * 3f, cy - fz * 3f),
                new PointF(cx - fx * 6f - qx * 5.5f, cy - fz * 6f - qz * 5.5f)
            };
            using (SolidBrush b = new SolidBrush(acc)) g.FillPolygon(b, tri);
            using (Pen p = new Pen(bg, 1.2f)) g.DrawPolygon(p, tri);

            using (SolidBrush tb = new SolidBrush(dim))
            using (Font nf = new Font("Segoe UI", 8f, FontStyle.Bold))
                g.DrawString("N", nf, tb, cx - 5, 2);
            if (map == null)
                using (SolidBrush tb = new SolidBrush(dim))
                    g.DrawString("scanning blocks...", Font, tb, 8, Height - 22);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.None;
            g.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
        }
    }
}

// Armor, main inventory, hotbar and offhand of inventory 0 (the player inventory).
// Item icons from a resource pack (a .zip pack, or the vanilla client .jar, which has the same layout).
static class ItemTex
{
    static readonly object gate = new object();
    static ZipArchive zip;
    static string root; // folder pack
    static Dictionary<string, Bitmap> cache = new Dictionary<string, Bitmap>();
    public static string Active = "";

    public static string AutoDetect()
    {
        try
        {
            string vers = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft", "versions");
            if (!Directory.Exists(vers)) return "";
            string best = ""; DateTime bt = DateTime.MinValue;
            foreach (string d in Directory.GetDirectories(vers))
            {
                string jar = Path.Combine(d, Path.GetFileName(d) + ".jar");
                if (File.Exists(jar) && File.GetLastWriteTime(jar) > bt) { bt = File.GetLastWriteTime(jar); best = jar; }
            }
            return best;
        }
        catch { return ""; }
    }

    public static void SetPack(string path)
    {
        lock (gate)
        {
            foreach (Bitmap b in cache.Values) if (b != null) b.Dispose();
            cache.Clear();
            if (zip != null) { zip.Dispose(); zip = null; }
            root = null; Active = "";
            if (string.IsNullOrEmpty(path)) path = AutoDetect();
            if (string.IsNullOrEmpty(path)) return;
            try
            {
                if (Directory.Exists(path)) { root = path; Active = path; }
                else if (File.Exists(path))
                {
                    zip = new ZipArchive(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite), ZipArchiveMode.Read);
                    Active = path;
                }
            }
            catch { zip = null; root = null; Active = ""; }
        }
    }

    static string Snake(string type)
    {
        return Regex.Replace(type, "(?<=[a-z0-9])(?=[A-Z])", "_").ToLowerInvariant();
    }

    static Bitmap Load(string rel)
    {
        try
        {
            string full = "assets/minecraft/textures/" + rel + ".png";
            Stream st = null;
            if (zip != null) { ZipArchiveEntry en = zip.GetEntry(full); if (en != null) st = en.Open(); }
            else if (root != null) { string f = Path.Combine(root, full.Replace('/', Path.DirectorySeparatorChar)); if (File.Exists(f)) st = File.OpenRead(f); }
            if (st == null) return null;
            using (st)
            using (Bitmap raw = new Bitmap(st))
            {
                int w = raw.Width, h = Math.Min(raw.Height, raw.Width); // animated strips: first frame
                return raw.Clone(new Rectangle(0, 0, w, h), System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            }
        }
        catch { return null; }
    }

    public static Bitmap Get(string type)
    {
        lock (gate)
        {
            if (zip == null && root == null) return null;
            Bitmap bm;
            if (cache.TryGetValue(type, out bm)) return bm;
            string n = Snake(type);
            string[] tries = { "item/" + n, "block/" + n, "block/" + n + "_front", "block/" + n + "_side", "block/" + n + "_top" };
            foreach (string t in tries) { bm = Load(t); if (bm != null) break; }
            cache[type] = bm;
            return bm;
        }
    }
}

class InvView : Control
{
    public GameState St;
    public Theme Th;
    public event Action<int, MouseButtons, bool> SlotClicked;

    Font fName = new Font("Segoe UI", 7.5f, FontStyle.Bold);
    Font fCount = new Font("Segoe UI", 7f, FontStyle.Bold);
    ToolTip tip = new ToolTip();
    int hover = -1;
    static readonly int[] AllSlots = BuildSlots();

    static int[] BuildSlots()
    {
        List<int> l = new List<int>();
        for (int s = 5; s <= 8; s++) l.Add(s);
        l.Add(45);
        for (int s = 9; s <= 44; s++) l.Add(s);
        return l.ToArray();
    }

    public InvView()
    {
        SetStyle(ControlStyles.Selectable | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        TabStop = true;
    }

    protected override bool IsInputKey(Keys keyData)
    {
        Keys k = keyData & Keys.KeyCode;
        if (k == Keys.Left || k == Keys.Right || k == Keys.Up || k == Keys.Down) return true;
        return base.IsInputKey(keyData);
    }

    int Cell { get { return Math.Max(12, Width / 9); } }

    Rectangle RectOf(int slot)
    {
        int c = Cell, col, y;
        if (slot >= 5 && slot <= 8) { col = slot - 5; y = 0; }
        else if (slot == 45) { col = 8; y = 0; }
        else if (slot >= 9 && slot <= 35) { col = (slot - 9) % 9; y = ((slot - 9) / 9 + 1) * c; }
        else if (slot >= 36 && slot <= 44) { col = slot - 36; y = 4 * c + 6; }
        else return Rectangle.Empty;
        return new Rectangle(col * c, y, c - 2, c - 2);
    }

    int Hit(Point p)
    {
        foreach (int s in AllSlots)
            if (RectOf(s).Contains(p)) return s;
        return -1;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        Focus();
        base.OnMouseDown(e);
        int s = Hit(e.Location);
        if (s >= 0 && SlotClicked != null)
            SlotClicked(s, e.Button, (ModifierKeys & Keys.Shift) == Keys.Shift);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int s = Hit(e.Location);
        if (s == hover) return;
        hover = s;
        string text = "";
        if (s >= 0 && St != null)
        {
            Slot it = null;
            lock (St) { St.Slots.TryGetValue(s, out it); }
            if (it != null) text = MapUtil.Pretty(it.Type) + (it.Count > 1 ? "  x" + it.Count : "");
        }
        tip.SetToolTip(this, text);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        Theme th = Th;
        Color field = th != null ? th.Field : Color.DimGray;
        Color dim = th != null ? th.Dim : Color.Gray;
        Color acc = th != null ? th.Accent : Color.LimeGreen;
        g.Clear(th != null ? th.Panel : Color.Black);
        if (St == null) return;

        Dictionary<int, Slot> slots;
        int hot;
        lock (St) { slots = St.Slots; hot = St.Hotbar; }

        using (StringFormat center = new StringFormat())
        using (StringFormat corner = new StringFormat())
        using (Pen edge = new Pen(Color.FromArgb(90, dim), 1f))
        using (Pen sel = new Pen(acc, 2f))
        {
            center.Alignment = StringAlignment.Center;
            center.LineAlignment = StringAlignment.Center;
            corner.Alignment = StringAlignment.Far;
            corner.LineAlignment = StringAlignment.Far;
            foreach (int s in AllSlots)
            {
                Rectangle r = RectOf(s);
                using (SolidBrush b = new SolidBrush(field)) g.FillRectangle(b, r);
                Slot it;
                if (slots.TryGetValue(s, out it))
                {
                    Rectangle inner = Rectangle.Inflate(r, -3, -3);
                    Bitmap tex = ItemTex.Get(it.Type);
                    if (tex != null)
                    {
                        InterpolationMode oi = g.InterpolationMode; PixelOffsetMode op = g.PixelOffsetMode;
                        g.InterpolationMode = InterpolationMode.NearestNeighbor;
                        g.PixelOffsetMode = PixelOffsetMode.Half;
                        g.DrawImage(tex, Rectangle.Inflate(r, -2, -2));
                        g.InterpolationMode = oi; g.PixelOffsetMode = op;
                    }
                    else
                    {
                        Color ic = MapUtil.ColorFor(it.Type);
                        using (SolidBrush b = new SolidBrush(ic)) g.FillRectangle(b, inner);
                        Color txt = MapUtil.Lum(ic) > 150 ? Color.FromArgb(20, 20, 20) : Color.White;
                        using (SolidBrush tb = new SolidBrush(txt))
                            g.DrawString(MapUtil.Abbrev(it.Type), fName, tb, inner, center);
                    }
                    if (it.Count > 1)
                    {
                        string ct = it.Count.ToString();
                        RectangleF cr = new RectangleF(r.X, r.Y, r.Width - 1, r.Height - 1);
                        RectangleF cs = new RectangleF(r.X + 1, r.Y + 1, r.Width - 1, r.Height - 1);
                        g.DrawString(ct, fCount, Brushes.Black, cs, corner);
                        g.DrawString(ct, fCount, Brushes.White, cr, corner);
                    }
                }
                g.DrawRectangle(edge, r);
                if (s == 36 + hot) g.DrawRectangle(sel, r.X, r.Y, r.Width, r.Height);
            }
        }
    }
}
