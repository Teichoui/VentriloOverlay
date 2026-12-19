namespace VentriloOverlay;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        if (args.Contains("--selftest") || args.Contains("--dump"))
            AttachToParentConsole();

        if (args.Contains("--selftest"))
        {
            bool passed = SelfTest();
            Console.WriteLine(passed ? "selftest passed" : "selftest failed");
            Environment.Exit(passed ? 0 : 1);
            return;
        }

        if (args.Contains("--dump"))
        {
            var dir = Path.Combine(Path.GetTempPath(), "vent-overlay-debug");
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            using var watch = new VentWatch { DumpDirectory = dir };
            watch.Start();
            var dots = Path.Combine(dir, "chat.txt");
            var err = Path.Combine(dir, "dump-error.txt");
            for (int i = 0; i < 160 && !File.Exists(dots) && !File.Exists(err); i++)
                Thread.Sleep(100);
            Console.WriteLine(watch.Snapshot.Phase + " " + watch.Snapshot.Detail);
            Console.WriteLine(dir);
            return;
        }

        using var mutex = new Mutex(true, "Local\\VentriloOverlay.Single", out bool created);
        if (!created) return;

        ApplicationConfiguration.Initialize();
        Application.Run(new OverlayForm());
    }

    static bool SelfTest()
    {
        const int w = 240;
        const int h = 360;
        var pixels = new byte[w * h * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 18;
            pixels[i + 1] = 20;
            pixels[i + 2] = 24;
            pixels[i + 3] = 255;
        }

        void Dot(int cx, int cy, byte b, byte g, byte r)
        {
            for (int y = cy - 6; y <= cy + 6; y++)
            for (int x = cx - 6; x <= cx + 6; x++)
            {
                int dx = x - cx;
                int dy = y - cy;
                if (dx * dx + dy * dy > 28) continue;
                int p = (y * w + x) * 4;
                pixels[p] = b;
                pixels[p + 1] = g;
                pixels[p + 2] = r;
                pixels[p + 3] = 255;
            }
        }

        // Idle dots down the list, one person talking, and a lone green dot up in the tab strip.
        Dot(30, 40, 40, 210, 40);
        for (int i = 0; i < 6; i++) Dot(48, 140 + i * 26, 120, 120, 120);
        Dot(48, 140 + 2 * 26, 50, 210, 40);

        var speaking = SpeakerScan.FindSpeakingDots(pixels, w, h, w * 4, 200);
        bool ok = speaking.Count == 1 && Math.Abs(speaking[0].Y - (140 + 52)) <= 3;
        if (!ok)
            Console.Error.WriteLine("selftest dots: " + string.Join(", ", speaking.Select(d => $"{d.X},{d.Y}")));

        if (!ChannelGapExcluded())
        {
            Console.Error.WriteLine("selftest channel: a speaker 48px away was treated as the same channel");
            ok = false;
        }
        if (!ChannelMateIncluded())
        {
            Console.Error.WriteLine("selftest channel: a speaker one row away was dropped");
            ok = false;
        }
        if (!TallWindowKeepsVisibleChannel())
        {
            Console.Error.WriteLine("selftest clip: a visible channel in a tall window was marked clipped");
            ok = false;
        }

        string snapped = SpeakerScan.SnapToKnown("Art3r", ["Arter", "Alix", "Barnabas"]);
        if (!string.Equals(snapped, "Arter", StringComparison.Ordinal))
        {
            Console.Error.WriteLine("selftest snap: " + snapped);
            ok = false;
        }
        return ok;
    }

    static void AttachToParentConsole()
    {
        AttachConsole(-1);
        var stdout = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
        var stderr = new StreamWriter(Console.OpenStandardError()) { AutoFlush = true };
        Console.SetOut(stdout);
        Console.SetError(stderr);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern bool AttachConsole(int processId);

    static bool ChannelGapExcluded()
    {
        var pixels = ChannelFrame(speakerY: 248);
        return SpeakerScan.TryCurrentChannelSpeakers(pixels, 320, 360, 320 * 4, 280, out var speakers) && speakers.Count == 0;
    }

    static bool ChannelMateIncluded()
    {
        var pixels = ChannelFrame(speakerY: 231);
        return SpeakerScan.TryCurrentChannelSpeakers(pixels, 320, 360, 320 * 4, 280, out var speakers)
            && speakers.Count == 1
            && Math.Abs(speakers[0].Y - 231) <= 3;
    }

    static bool TallWindowKeepsVisibleChannel()
    {
        const int w = 320;
        const int h = 1600;
        var pixels = new byte[w * h * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 18;
            pixels[i + 1] = 20;
            pixels[i + 2] = 24;
            pixels[i + 3] = 255;
        }

        void Dot(int cx, int cy)
        {
            for (int y = cy - 6; y <= cy + 6; y++)
            for (int x = cx - 6; x <= cx + 6; x++)
            {
                int dx = x - cx;
                int dy = y - cy;
                if (dx * dx + dy * dy > 28) continue;
                int p = (y * w + x) * 4;
                pixels[p] = 120;
                pixels[p + 1] = 120;
                pixels[p + 2] = 120;
                pixels[p + 3] = 255;
            }
        }

        Dot(60, 140);
        Dot(60, 171);
        for (int y = 133; y <= 147; y++)
        for (int x = 140; x <= 168; x++)
        {
            int p = (y * w + x) * 4;
            pixels[p] = 222;
            pixels[p + 1] = 161;
            pixels[p + 2] = 78;
            pixels[p + 3] = 255;
        }

        var roster = SpeakerScan.ReadRoster(pixels, w, h, w * 4, 280);
        return roster.FoundMe && !roster.Clipped;
    }

    static byte[] ChannelFrame(int speakerY)
    {
        const int w = 320;
        const int h = 360;
        var pixels = new byte[w * h * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 18;
            pixels[i + 1] = 20;
            pixels[i + 2] = 24;
            pixels[i + 3] = 255;
        }

        void Dot(int cx, int cy, byte b, byte g, byte r)
        {
            for (int y = cy - 6; y <= cy + 6; y++)
            for (int x = cx - 6; x <= cx + 6; x++)
            {
                int dx = x - cx;
                int dy = y - cy;
                if (dx * dx + dy * dy > 28) continue;
                int p = (y * w + x) * 4;
                pixels[p] = b;
                pixels[p + 1] = g;
                pixels[p + 2] = r;
                pixels[p + 3] = 255;
            }
        }

        Dot(60, 200, 120, 120, 120);
        Dot(60, speakerY, 50, 210, 40);
        for (int y = 193; y <= 207; y++)
        for (int x = 140; x <= 168; x++)
        {
            int p = (y * w + x) * 4;
            pixels[p] = 222;
            pixels[p + 1] = 161;
            pixels[p + 2] = 78;
            pixels[p + 3] = 255;
        }
        return pixels;
    }
}

sealed class OverlayForm : Form
{
    readonly Font _nameFont = new("Segoe UI", 13f, FontStyle.Bold, GraphicsUnit.Point);
    readonly Font _statusFont = new("Segoe UI", 9.5f, FontStyle.Regular, GraphicsUnit.Point);
    readonly VentWatch _watch = new();
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 80 };
    readonly ContextMenuStrip _menu = new();
    readonly NotifyIcon _tray = new();
    Icon? _trayIcon;
    WatchSnap _shown = new(WatchPhase.NotRunning, "Looking for Ventrilo...", [], []);
    bool _clickThrough;
    bool _hideWhenQuiet;
    bool _drag;
    Point _dragCursor;
    Point _dragOrigin;
    int _pulse;

    const int HotkeyId = 1;

    public OverlayForm()
    {
        Text = "Ventrilo overlay";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.FromArgb(22, 26, 32);
        ForeColor = Color.White;
        Font = new Font("Segoe UI", 12f, FontStyle.Bold, GraphicsUnit.Point);
        Padding = new Padding(12, 10, 12, 10);
        MinimumSize = new Size(180, 36);
        DoubleBuffered = true;
        LoadSettings();
        BuildMenu();
        _timer.Tick += (_, _) => RefreshFromWatch();
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            const int WS_EX_NOACTIVATE = 0x08000000;
            const int WS_EX_TOPMOST = 0x00000008;
            const int WS_EX_TOOLWINDOW = 0x00000080;
            const int WS_EX_LAYERED = 0x00080000;
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_LAYERED;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        SetLayeredWindowAttributes(Handle, 0, 255, 0x2);
        if (!RegisterHotKey(Handle, HotkeyId, 0x0002 | 0x0004, 0x56)) // Ctrl+Shift+V
            _tray.Text = "Ventrilo overlay (hotkey unavailable)";
        if (_clickThrough) SetClickThrough(true);
        _watch.Start();
        _timer.Start();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _timer.Stop();
        UnregisterHotKey(Handle, HotkeyId);
        SaveSettings();
        _tray.Visible = false;
        _tray.Dispose();
        _trayIcon?.Dispose();
        _watch.Dispose();
        _nameFont.Dispose();
        _statusFont.Dispose();
        base.OnFormClosed(e);
    }

    protected override void WndProc(ref Message m)
    {
        const int WM_HOTKEY = 0x0312;
        if (m.Msg == WM_HOTKEY && m.WParam == HotkeyId)
        {
            SetClickThrough(!_clickThrough);
            return;
        }
        base.WndProc(ref m);
    }

    void BuildMenu()
    {
        var click = new ToolStripMenuItem("Let clicks pass through") { CheckOnClick = true, Checked = _clickThrough };
        click.CheckedChanged += (_, _) => SetClickThrough(click.Checked);
        var hide = new ToolStripMenuItem("Hide when nobody is talking") { CheckOnClick = true, Checked = _hideWhenQuiet };
        hide.CheckedChanged += (_, _) =>
        {
            _hideWhenQuiet = hide.Checked;
            SaveSettings();
            ApplySnap(_shown);
        };
        var reset = new ToolStripMenuItem("Reset position");
        reset.Click += (_, _) =>
        {
            var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
            Location = new Point(area.Left + 48, area.Top + 48);
            SaveSettings();
        };
        var exit = new ToolStripMenuItem("Exit");
        exit.Click += (_, _) => Close();
        _menu.Items.Add(click);
        _menu.Items.Add(hide);
        _menu.Items.Add(reset);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(exit);
        ContextMenuStrip = _menu;

        _trayIcon = MakeTrayIcon();
        _tray.Icon = _trayIcon;
        _tray.Text = "Ventrilo overlay";
        _tray.ContextMenuStrip = _menu;
        _tray.Visible = true;
        _tray.MouseUp += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                _menu.Show(Cursor.Position);
        };
    }

    static Icon MakeTrayIcon()
    {
        using var bmp = new Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var brush = new SolidBrush(Color.FromArgb(70, 220, 120));
            g.FillEllipse(brush, 2, 2, 28, 28);
        }
        IntPtr handle = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(handle);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        ApplySnap(_shown);
    }

    void RefreshFromWatch()
    {
        _pulse = (_pulse + 1) % 20;
        var snap = _watch.Snapshot;
        bool sameNames = snap.Names.SequenceEqual(_shown.Names);
        bool sameNotices = snap.Notices.SequenceEqual(_shown.Notices);
        if (snap.Phase == _shown.Phase && snap.Detail == _shown.Detail && sameNames && sameNotices)
        {
            if (snap.Names.Length > 0) Invalidate();
            return;
        }
        _shown = snap;
        ApplySnap(snap);
    }

    void ApplySnap(WatchSnap snap)
    {
        var notices = snap.Notices ?? [];
        bool quiet = snap.Names.Length == 0 && notices.Length == 0 && string.IsNullOrWhiteSpace(snap.Detail);
        if (_hideWhenQuiet && snap.Phase == WatchPhase.Watching && quiet)
        {
            if (Visible) Hide();
            return;
        }
        if (!Visible) Show();

        int width = Px(220);
        int height;
        int nameRow = Math.Max(Px(28), _nameFont.Height + Px(8));
        int noticeRow = Math.Max(Px(22), _statusFont.Height + Px(6));
        if (quiet)
        {
            var text = !string.IsNullOrWhiteSpace(snap.Detail)
                ? snap.Detail
                : snap.Phase == WatchPhase.Watching ? "No one talking" : snap.Detail;
            width = Math.Clamp(TextRenderer.MeasureText(text, _statusFont).Width + Px(36), Px(200), Px(520));
            height = Math.Max(Px(40), _statusFont.Height + Px(16));
        }
        else
        {
            foreach (var name in snap.Names)
                width = Math.Max(width, TextRenderer.MeasureText(name, _nameFont).Width + Px(52));
            foreach (var notice in notices)
                width = Math.Max(width, TextRenderer.MeasureText(notice, _statusFont).Width + Px(28));
            width = Math.Clamp(width, Px(200), Px(520));
            height = Px(12) + snap.Names.Length * nameRow + notices.Length * noticeRow;
            if (snap.Names.Length == 0 && !string.IsNullOrWhiteSpace(snap.Detail))
                height += noticeRow;
        }

        if (Width != width || Height != height)
            Size = new Size(width, height);
        ApplyRegion();
        Invalidate();
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        ApplyRegion();
    }

    void ApplyRegion()
    {
        if (Width < 2 || Height < 2) return;
        var old = Region;
        using var path = Rounded(new Rectangle(0, 0, Width, Height), Px(10));
        Region = new Region(path);
        old?.Dispose();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.Clear(Color.FromArgb(22, 26, 32));
        using var border = new Pen(Color.FromArgb(70, 78, 92));
        using var path = Rounded(new Rectangle(0, 0, Width - 1, Height - 1), 10);
        g.DrawPath(border, path);

        var names = _shown.Names ?? [];
        var notices = _shown.Notices ?? [];
        if (names.Length == 0 && notices.Length == 0)
        {
            string text = !string.IsNullOrWhiteSpace(_shown.Detail)
                ? _shown.Detail
                : _shown.Phase == WatchPhase.Watching ? "No one talking" : "Waiting for Ventrilo";
            var color = _shown.Phase == WatchPhase.Watching && string.IsNullOrWhiteSpace(_shown.Detail)
                ? Color.FromArgb(150, 158, 172)
                : Color.FromArgb(232, 176, 96);
            TextRenderer.DrawText(g, text, _statusFont, new Rectangle(Px(12), 0, Width - Px(20), Height), color,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            return;
        }

        int y = Px(8);
        int nameRow = Math.Max(Px(28), _nameFont.Height + Px(8));
        int noticeRow = Math.Max(Px(22), _statusFont.Height + Px(6));
        if (names.Length == 0 && !string.IsNullOrWhiteSpace(_shown.Detail))
        {
            TextRenderer.DrawText(g, _shown.Detail, _statusFont, new Rectangle(Px(12), y, Width - Px(20), noticeRow), Color.FromArgb(232, 176, 96),
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            y += noticeRow;
        }

        int alpha = 180 + (int)(60 * Math.Sin(_pulse / 20.0 * Math.PI * 2));
        using var dot = new SolidBrush(Color.FromArgb(alpha, 70, 220, 120));
        int dotSize = Px(12);
        for (int i = 0; i < names.Length; i++)
        {
            g.FillEllipse(dot, Px(12), y + (nameRow - dotSize) / 2, dotSize, dotSize);
            TextRenderer.DrawText(g, names[i], _nameFont, new Rectangle(Px(32), y, Width - Px(42), nameRow), Color.White,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            y += nameRow;
        }

        foreach (var notice in notices)
        {
            TextRenderer.DrawText(g, notice, _statusFont, new Rectangle(Px(12), y, Width - Px(20), noticeRow), Color.FromArgb(150, 196, 255),
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            y += noticeRow;
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && !_clickThrough)
        {
            _drag = true;
            _dragCursor = Cursor.Position;
            _dragOrigin = Location;
            Capture = true;
        }
        base.OnMouseDown(e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_drag)
        {
            var now = Cursor.Position;
            Location = new Point(
                _dragOrigin.X + now.X - _dragCursor.X,
                _dragOrigin.Y + now.Y - _dragCursor.Y);
        }
        base.OnMouseMove(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left)
            EndDrag();
        base.OnMouseUp(e);
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        if (!Capture)
            EndDrag();
        base.OnMouseCaptureChanged(e);
    }

    void EndDrag()
    {
        if (!_drag) return;
        _drag = false;
        Capture = false;
        SaveSettings();
    }

    void SetClickThrough(bool on)
    {
        _clickThrough = on;
        if (IsHandleCreated)
        {
            const int GWL_EXSTYLE = -20;
            const int WS_EX_TRANSPARENT = 0x20;
            const int WS_EX_LAYERED = 0x00080000;
            var ex = GetWindowLongPtr(Handle, GWL_EXSTYLE);
            long value = ex.ToInt64() | WS_EX_LAYERED;
            value = on ? value | WS_EX_TRANSPARENT : value & ~WS_EX_TRANSPARENT;
            SetWindowLongPtr(Handle, GWL_EXSTYLE, new IntPtr(value));
            SetLayeredWindowAttributes(Handle, 0, 255, 0x2);
        }
        if (_menu.Items[0] is ToolStripMenuItem item && item.Checked != on)
            item.Checked = on;
        SaveSettings();
    }

    void LoadSettings()
    {
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        Location = new Point(area.Left + 48, area.Top + 48);
        Size = new Size(220, 40);
        try
        {
            var path = SettingsPath();
            if (!File.Exists(path)) return;
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            int x = root.GetProperty("x").GetInt32();
            int y = root.GetProperty("y").GetInt32();
            var saved = new Point(x, y);
            Location = OnScreen(saved) ? saved : Location;
            if (root.TryGetProperty("clickThrough", out var click)) _clickThrough = click.GetBoolean();
            if (root.TryGetProperty("hideWhenQuiet", out var hide)) _hideWhenQuiet = hide.GetBoolean();
        }
        catch
        {
            // A bad settings file just means the default corner.
        }
    }

    void SaveSettings()
    {
        try
        {
            var path = SettingsPath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var json = System.Text.Json.JsonSerializer.Serialize(new
            {
                x = Location.X,
                y = Location.Y,
                clickThrough = _clickThrough,
                hideWhenQuiet = _hideWhenQuiet
            });
            File.WriteAllText(path, json);
        }
        catch
        {
            // Position is remembered when the folder is writable.
        }
    }

    static bool OnScreen(Point location)
    {
        var probe = new Rectangle(location, new Size(40, 20));
        return Screen.AllScreens.Any(screen => screen.WorkingArea.IntersectsWith(probe));
    }

    int Px(int value) => (int)Math.Round(value * DeviceDpi / 96.0);

    static string SettingsPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VentriloOverlay", "settings.json");

    static System.Drawing.Drawing2D.GraphicsPath Rounded(Rectangle bounds, int radius)
    {
        int d = radius * 2;
        var path = new System.Drawing.Drawing2D.GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint colorKey, byte alpha, uint flags);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr handle);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
}
