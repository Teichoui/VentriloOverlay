using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using WinRT;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace VentriloOverlay;

enum WatchPhase { NotRunning, Minimized, NoCapture, Watching }

readonly record struct WatchSnap(WatchPhase Phase, string Detail, string[] Names, string[] Notices);

sealed class VentWatch : IDisposable
{
    readonly object _gate = new();
    readonly object _d3dGate = new();
    WatchSnap _snap = new(WatchPhase.NotRunning, "Looking for Ventrilo…", [], []);
    readonly List<Notice> _notices = [];
    HashSet<string> _channelNames = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, int> _channelMiss = new(StringComparer.OrdinalIgnoreCase);
    string _channelSig = "";
    bool _channelReady;
    int _failStreak;
    string _channelTitle = "";
    string _pendingTitle = "";
    int _titleHits;
    int _partialTries;
    int _channelScanWidth;
    readonly Dictionary<string, int> _nameHash = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<int> _startupUnread = [];
    DateTime _nextChat = DateTime.MinValue;
    DateTime _nextChannelScan = DateTime.MinValue;
    string _forcedChatSig = "";
    DateTime _splitAt = DateTime.MinValue;
    int _split;
    int _splitFrame;
    IntPtr _splitHwnd;
    byte[] _frame = [];
    string _selfName = "";
    Thread? _thread;
    volatile bool _stop;
    OcrEngine? _ocr;
    List<string> _known = [];
    DateTime _knownAt = DateTime.MinValue;
    readonly List<Track> _tracks = [];

    ID3D11Device? _device;
    ID3D11DeviceContext? _context;
    IDirect3DDevice? _winrtDevice;
    GraphicsCaptureItem? _item;
    Direct3D11CaptureFramePool? _pool;
    GraphicsCaptureSession? _session;
    IntPtr _hwnd;
    SizeInt32 _size;
    int _blackFrames;

    public WatchSnap Snapshot
    {
        get { lock (_gate) return _snap; }
    }

    public string? DumpDirectory { get; set; }

    public void Start()
    {
        _ocr = OcrEngine.TryCreateFromUserProfileLanguages() ?? OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language("en-US"));
        _thread = new Thread(Loop) { IsBackground = true, Name = "Ventrilo watch" };
        _thread.Start();
    }

    public void Dispose()
    {
        _stop = true;
        bool stopped = _thread == null || _thread.Join(400);
        lock (_d3dGate)
        {
            TearDownCapture();
            if (stopped) ReleaseDevice();
        }
    }

    void Loop()
    {
        try
        {
            while (!_stop)
            {
                try
                {
                    Tick();
                }
                catch (Exception ex)
                {
                    _failStreak++;
                    if (_failStreak == 1 || _failStreak % 25 == 0)
                    {
                        try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "vent-overlay-error.txt"), ex.ToString()); } catch { }
                    }
                    Set(WatchPhase.NoCapture, ex.Message, []);
                    lock (_d3dGate)
                    {
                        TearDownCapture();
                        ReleaseDevice();
                    }
                    Thread.Sleep(Math.Min(2000, 200 * _failStreak));
                    continue;
                }
                _failStreak = 0;
                Thread.Sleep(120);
            }
        }
        finally
        {
            lock (_d3dGate)
            {
                TearDownCapture();
                ReleaseDevice();
            }
        }
    }

    void Tick()
    {
        var procs = Process.GetProcessesByName("Ventrilo");
        IntPtr hwnd = IntPtr.Zero;
        try
        {
            var proc = procs.FirstOrDefault(p => p.MainWindowHandle != IntPtr.Zero) ?? procs.FirstOrDefault();
            if (proc != null) hwnd = proc.MainWindowHandle;
        }
        finally
        {
            foreach (var proc in procs) proc.Dispose();
        }
        if (hwnd == IntPtr.Zero && procs.Length == 0)
        {
            lock (_d3dGate) TearDownCapture();
            ResetRoster();
            Set(WatchPhase.NotRunning, "Open Ventrilo and connect", []);
            return;
        }
        if (hwnd == IntPtr.Zero || IsIconic(hwnd))
        {
            lock (_d3dGate) TearDownCapture();
            ResetRoster();
            Set(WatchPhase.Minimized, "Restore Ventrilo. It can sit behind the game.", []);
            return;
        }

        EnsureKnownNames();
        byte[]? pixels = null;
        int width = 0, height = 0, stride = 0, scanWidth = 0;
        lock (_d3dGate)
        {
            if (_stop) return;
            EnsureCapture(hwnd);
            if (_pool == null) return;
            using var frame = _pool.TryGetNextFrame();
            if (frame == null) return;
            var content = frame.ContentSize;
            if (content.Width < 40 || content.Height < 40)
            {
                Set(WatchPhase.NoCapture, "Ventrilo window is too small to read", []);
                return;
            }
            if (content.Width != _size.Width || content.Height != _size.Height)
            {
                _size = content;
                _pool.Recreate(_winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, _size);
                return;
            }
            CopyFrame(frame.Surface, content.Width, content.Height, out pixels, out stride);
            width = content.Width;
            height = content.Height;
            scanWidth = ScanWidth(hwnd, width);
        }

        if (pixels == null) return;
        if (DumpDirectory != null)
        {
            var dumpDir = DumpDirectory;
            DumpDirectory = null;
            try
            {
                WriteDump(dumpDir, pixels, width, height, stride, scanWidth);
                bool foundMe = SpeakerScan.TryCurrentChannelSpeakers(pixels, width, height, stride, scanWidth, out var found);
                var nameLines = found.Select(d => $"{d.X},{d.Y} [{ReadName(pixels, width, stride, d, scanWidth)}]");
                File.WriteAllLines(Path.Combine(dumpDir, "names.txt"), new[] { foundMe ? "found me" : "you badge not found" }.Concat(nameLines));
                var chat = ReadChat(pixels, width, height, stride, scanWidth);
                File.WriteAllLines(Path.Combine(dumpDir, "chat.txt"), chat.Select(hit => $"{hit.Key}  {hit.When:yyyy-MM-dd HH:mm}"));
            }
            catch (Exception ex)
            {
                File.WriteAllText(Path.Combine(dumpDir, "dump-error.txt"), ex.ToString());
            }
        }
        if (IsMostlyBlack(pixels, width, height, stride))
        {
            _blackFrames++;
            if (_blackFrames >= 8)
                Set(WatchPhase.NoCapture, "Click Ventrilo once so its window keeps drawing.", []);
            return;
        }
        _blackFrames = 0;

        int dpi = (int)GetDpiForWindow(hwnd);
        var roster = SpeakerScan.ReadRoster(pixels, width, height, stride, scanWidth, dpi);
        if (roster.FoundMe)
        {
            var sig = ChannelSignature(pixels, width, stride, scanWidth, roster);
            if (sig != _forcedChatSig)
            {
                _forcedChatSig = sig;
                _nextChat = DateTime.MinValue;
            }
        }
        else
            _tracks.Clear();

        WatchChat(pixels, width, height, stride, scanWidth);
        if (roster.FoundMe)
            WatchChannel(pixels, width, stride, scanWidth, roster);

        if (!roster.FoundMe)
        {
            Set(WatchPhase.Watching, "Scroll the list until your name is visible.", []);
            return;
        }

        var speakers = roster.People
            .Where(p => p.Speaking && p.Y >= roster.ChannelTop && p.Y <= roster.ChannelBottom)
            .ToList();
        var names = UpdateTracks(pixels, width, stride, scanWidth, speakers);
        Set(WatchPhase.Watching, "", names);
    }

    string ChannelSignature(byte[] pixels, int width, int stride, int scanWidth, SpeakerScan.Roster roster)
    {
        var members = ChannelMembers(roster);
        return string.Join('|', members.Select(p => $"{p.Y}:{HashRow(pixels, width, stride, p, scanWidth)}"));
    }

    static List<SpeakerScan.Dot> ChannelMembers(SpeakerScan.Roster roster) =>
        roster.People
            .Where(p => p.Y >= roster.ChannelTop && p.Y <= roster.ChannelBottom && Math.Abs(p.Y - roster.MyY) > 16)
            .ToList();

    void WatchChannel(byte[] pixels, int width, int stride, int scanWidth, SpeakerScan.Roster roster)
    {
        var members = ChannelMembers(roster);
        var sig = ChannelSignature(pixels, width, stride, scanWidth, roster);
        if (!_channelReady && DateTime.UtcNow < _nextChannelScan)
            return;
        if (roster.Clipped && DateTime.UtcNow < _nextChannelScan)
            return;
        if (_channelReady && sig == _channelSig && DateTime.UtcNow < _nextChannelScan)
            return;
        if (roster.Clipped)
        {
            _nextChannelScan = DateTime.UtcNow.AddSeconds(2);
            return;
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var currentHashes = new HashSet<int>();
        var unreadHashes = new HashSet<int>();
        int unread = 0;
        foreach (var dot in members)
        {
            int hash = HashRow(pixels, width, stride, dot, scanWidth);
            currentHashes.Add(hash);
            var name = NameOf(pixels, width, stride, scanWidth, dot);
            if (name.Length < 1)
            {
                unread++;
                unreadHashes.Add(hash);
                continue;
            }
            if (IsSelf(name)) continue;
            names.Add(name);
            _nameHash[name] = hash;
        }

        if (!_channelReady && unread > 0 && _partialTries < 5)
        {
            _partialTries++;
            _nextChannelScan = DateTime.UtcNow.AddSeconds(Math.Min(5, 0.4 * Math.Pow(2, _partialTries - 1)));
            return;
        }
        if (!_channelReady && unread > 0)
        {
            foreach (int hash in unreadHashes) _startupUnread.Add(hash);
        }

        string title = TitleKey(ReadChannelTitle(pixels, width, stride, scanWidth, roster));
        bool moved = false;
        if (_channelReady && title.Length >= 2 && _channelTitle.Length >= 2 && !title.Equals(_channelTitle, StringComparison.OrdinalIgnoreCase))
        {
            if (title.Equals(_pendingTitle, StringComparison.OrdinalIgnoreCase)) _titleHits++;
            else { _pendingTitle = title; _titleHits = 1; }
            moved = _titleHits >= 2;
        }
        else if (title.Length >= 2)
        {
            _pendingTitle = "";
            _titleHits = 0;
        }

        if (_channelReady && title.Length >= 2 && _channelTitle.Length >= 2 && !title.Equals(_channelTitle, StringComparison.OrdinalIgnoreCase) && !moved)
        {
            _nextChannelScan = DateTime.UtcNow.AddSeconds(0.4);
            return;
        }
        if (moved && unread > 0)
        {
            _nextChannelScan = DateTime.UtcNow.AddSeconds(0.4);
            return;
        }
        if (unread == 0)
            _startupUnread.RemoveWhere(hash => !currentHashes.Contains(hash));

        bool geometryChanged = _channelScanWidth > 0 && _channelScanWidth != scanWidth;
        bool noOverlap = _channelNames.Count > 0 && names.Count > 0 && !names.Any(_channelNames.Contains);
        bool quiet = (moved || noOverlap) && unread == 0;
        bool sameChannel = title.Length >= 2 && _channelTitle.Length >= 2 && title.Equals(_channelTitle, StringComparison.OrdinalIgnoreCase);
        int unexplainedUnread = 0;
        foreach (int hash in unreadHashes)
        {
            bool known = false;
            foreach (var member in _channelNames)
            {
                if (_nameHash.TryGetValue(member, out int saved) && saved == hash)
                {
                    known = true;
                    break;
                }
            }
            if (!known) unexplainedUnread++;
        }

        if (_channelReady && !quiet)
        {
            foreach (var name in names)
            {
                _channelMiss.Remove(name);
                if (_channelNames.Contains(name)) continue;
                if (_nameHash.TryGetValue(name, out int hash) && _startupUnread.Remove(hash)) continue;
                if (Recent(name, "joined")) continue;
                AddNotice($"{name} joined your channel", name, "joined");
            }
            foreach (var name in _channelNames.ToList())
            {
                if (names.Contains(name)) continue;
                if (_nameHash.TryGetValue(name, out int oldHash) && currentHashes.Contains(oldHash))
                {
                    _channelMiss.Remove(name);
                    continue;
                }
                if ((sameChannel ? unexplainedUnread > 0 : unread > 0) || geometryChanged)
                {
                    _channelMiss.Remove(name);
                    continue;
                }
                int misses = _channelMiss.TryGetValue(name, out int seen) ? seen + 1 : 1;
                _channelMiss[name] = misses;
                if (misses < 2) continue;
                _channelMiss.Remove(name);
                _channelNames.Remove(name);
                _nameHash.Remove(name);
                if (Recent(name, "left")) continue;
                AddNotice($"{name} left your channel", name, "left");
            }
        }

        if ((quiet && unread == 0) || !_channelReady)
        {
            _channelNames = names;
            _channelMiss.Clear();
            if (quiet) _startupUnread.Clear();
        }
        else
        {
            foreach (var name in names) _channelNames.Add(name);
        }
        if (title.Length >= 2 && (_channelTitle.Length == 0 || moved || title.Equals(_channelTitle, StringComparison.OrdinalIgnoreCase)))
            _channelTitle = title;
        foreach (var stale in _nameHash.Keys.Where(name => !_channelNames.Contains(name)).ToList())
            _nameHash.Remove(stale);
        _channelScanWidth = scanWidth;
        if (unread == 0) _partialTries = 0;
        _channelSig = sig;
        _channelReady = true;
        _nextChannelScan = DateTime.UtcNow.AddSeconds(unread > 0 ? Math.Min(5, 0.8 * Math.Max(1, _partialTries)) : 2);
    }

    void WatchChat(byte[] pixels, int width, int height, int stride, int scanWidth)
    {
        if (DateTime.UtcNow < _nextChat) return;
        _nextChat = DateTime.UtcNow.AddSeconds(1.2);
        var hits = ReadChat(pixels, width, height, stride, scanWidth);
        if (hits.Count == 0) return;

        var now = DateTime.Now;
        var recent = new List<Notice>();
        foreach (var hit in hits)
        {
            if (hit.When is not DateTime when) continue;
            if (when > now.AddMinutes(1) || when < now.AddMinutes(-5)) continue;
            var name = SpeakerScan.SnapToKnown(hit.Name, _known);
            if (name.Length < 2 || IsSelf(name)) continue;
            string verb = hit.Joined ? "joined the server" : "left the server";
            var until = when.AddMinutes(5);
            if (until < now.AddSeconds(12)) until = now.AddSeconds(12);
            recent.Add(new Notice($"{hit.Label}  {name} {verb}", until.ToUniversalTime(), when.ToUniversalTime(), true, name, hit.Joined ? "joined" : "left", DateTime.UtcNow, hit.Key));
        }

        foreach (var notice in recent.GroupBy(n => n.Key, StringComparer.OrdinalIgnoreCase).Select(g => g.Last()))
        {
            if (_notices.Any(n => n.FromChat && (n.Key.Equals(notice.Key, StringComparison.OrdinalIgnoreCase) || n.Text.Equals(notice.Text, StringComparison.OrdinalIgnoreCase))))
                continue;
            _notices.RemoveAll(n => !n.FromChat && n.Name.Equals(notice.Name, StringComparison.OrdinalIgnoreCase) && n.Verb == notice.Verb);
            _notices.Add(notice);
        }
        TrimNotices();
    }

    List<ChatHit> ReadChat(byte[] pixels, int width, int height, int stride, int scanWidth)
    {
        int x0 = Math.Clamp(scanWidth + 8, 0, width - 20);
        int x1 = width - 12;
        int y0 = Math.Clamp(96, 0, height - 40);
        int y1 = height - 72;
        if (x1 - x0 < 40 || y1 - y0 < 40 || _ocr == null) return [];

        int w = x1 - x0;
        int h = y1 - y0;
        using var ink = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        var bits = ink.LockBits(new Rectangle(0, 0, w, h), System.Drawing.Imaging.ImageLockMode.WriteOnly, ink.PixelFormat);
        try
        {
            unsafe
            {
                byte* dst = (byte*)bits.Scan0;
                for (int y = 0; y < h; y++)
                {
                    int src = (y0 + y) * stride + x0 * 4;
                    byte* row = dst + y * bits.Stride;
                    for (int x = 0; x < w; x++)
                    {
                        byte b = pixels[src + x * 4];
                        byte g = pixels[src + x * 4 + 1];
                        byte r = pixels[src + x * 4 + 2];
                        int lum = (r * 3 + g * 6 + b) / 10;
                        byte inked = lum > 110 ? (byte)0 : (byte)255;
                        row[x * 4] = inked;
                        row[x * 4 + 1] = inked;
                        row[x * 4 + 2] = inked;
                        row[x * 4 + 3] = 255;
                    }
                }
            }
        }
        finally
        {
            ink.UnlockBits(bits);
        }

        string[] lines;
        try
        {
            lines = RecognizeRows(ink).GetAwaiter().GetResult();
        }
        catch
        {
            return [];
        }

        int todayAt = -1;
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].Trim().Equals("Today", StringComparison.OrdinalIgnoreCase))
                todayAt = i;
        }

        var now = DateTime.Now;
        var hits = new List<ChatHit>();
        for (int i = 0; i < lines.Length; i++)
        {
            var match = ChatLine.Match(lines[i].Trim());
            if (!match.Success) continue;
            var recognized = SpeakerScan.Clean(match.Groups["name"].Value);
            var name = SpeakerScan.SnapToKnown(recognized, _known);
            if (name.Length < 2) continue;
            bool joined = match.Groups["verb"].Value.Equals("joined", StringComparison.OrdinalIgnoreCase);
            var clock = match.Groups["time"].Value;
            DateTime? when = null;
            string label = "";
            if (TryChatTime(clock, todayAt >= 0, i > todayAt, now, out var parsed, out label))
                when = parsed;
            var key = $"{clock}|{(joined ? "in" : "out")}|{recognized}";
            hits.Add(new ChatHit(key, name, joined, when, label));
        }
        return hits;
    }

    static bool TryChatTime(string clock, bool sawToday, bool afterToday, DateTime now, out DateTime when, out string label)
    {
        when = default;
        label = "";
        var text = clock.Trim().Replace('.', ':');
        if (text.Length == 0) return false;
        if (!DateTime.TryParse(text, CultureInfo.GetCultureInfo("en-US"), DateTimeStyles.NoCurrentDateDefault, out var parsed))
            return false;
        label = parsed.ToString("h:mm tt", CultureInfo.GetCultureInfo("en-US"));
        var day = now.Date;
        if (sawToday)
            day = afterToday ? now.Date : now.Date.AddDays(-1);
        else if (parsed.TimeOfDay > now.TimeOfDay.Add(TimeSpan.FromMinutes(2)))
            day = now.Date.AddDays(-1);
        when = day + parsed.TimeOfDay;
        return true;
    }

    bool Recent(string name, string verb) =>
        _notices.Any(n =>
            n.FromChat &&
            n.Observed > DateTime.UtcNow.AddSeconds(-6) &&
            n.Verb == verb &&
            n.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    static string TitleKey(string title) => new(title.Where(char.IsLetterOrDigit).ToArray());

    string ReadChannelTitle(byte[] pixels, int width, int stride, int scanWidth, SpeakerScan.Roster roster)
    {
        int x = roster.People.Length == 0 ? 40 : roster.People.Min(p => p.X);
        var dot = new SpeakerScan.Dot(Math.Max(0, x - 16), Math.Max(16, roster.ChannelTop - 22), 11, 11, false);
        return ReadName(pixels, width, stride, dot, scanWidth);
    }

    string NameOf(byte[] pixels, int width, int stride, int scanWidth, SpeakerScan.Dot dot)
    {
        var raw = ReadName(pixels, width, stride, dot, scanWidth);
        var name = SpeakerScan.SnapToKnown(raw, _known);
        if (name.Equals("You", StringComparison.OrdinalIgnoreCase)) return "";
        return name;
    }

    bool IsSelf(string name) =>
        _selfName.Length > 0 && name.Equals(_selfName, StringComparison.OrdinalIgnoreCase);

    void AddNotice(string text, string name, string verb)
    {
        if (_notices.Any(n => !n.FromChat && n.Text.Equals(text, StringComparison.OrdinalIgnoreCase)))
            return;
        _notices.Add(new Notice(text, DateTime.UtcNow.AddSeconds(45), DateTime.UtcNow, false, name, verb, DateTime.UtcNow, text));
        TrimNotices();
    }

    void TrimNotices()
    {
        var now = DateTime.UtcNow;
        _notices.RemoveAll(n => n.Until <= now);
        var channel = _notices.Where(n => !n.FromChat).OrderBy(n => n.At).ToList();
        while (channel.Count > 4)
        {
            _notices.Remove(channel[0]);
            channel.RemoveAt(0);
        }
        var chat = _notices.Where(n => n.FromChat).OrderByDescending(n => n.At).Skip(4).ToList();
        foreach (var old in chat) _notices.Remove(old);
    }

    string[] CurrentNotices()
    {
        TrimNotices();
        return _notices
            .OrderBy(n => n.FromChat)
            .ThenByDescending(n => n.At)
            .Select(n => n.Text)
            .ToArray();
    }

    void ResetRoster()
    {
        _channelNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _channelMiss.Clear();
        _nameHash.Clear();
        _startupUnread.Clear();
        _channelSig = "";
        _channelReady = false;
        _channelTitle = "";
        _pendingTitle = "";
        _titleHits = 0;
        _partialTries = 0;
        _channelScanWidth = 0;
    }

    void Set(WatchPhase phase, string detail, string[] names)
    {
        var notices = CurrentNotices();
        lock (_gate) _snap = new WatchSnap(phase, detail, names, notices);
    }

    string[] UpdateTracks(byte[] pixels, int width, int stride, int scanWidth, List<SpeakerScan.Dot> speakers)
    {
        foreach (var track in _tracks) track.Matched = false;
        foreach (var dot in speakers.OrderBy(d => d.Y))
        {
            var track = _tracks.FirstOrDefault(t => !t.Matched && Math.Abs(t.Y - dot.Y) <= 22);
            if (track == null)
            {
                track = new Track { Y = dot.Y };
                _tracks.Add(track);
            }
            track.Matched = true;
            track.Y = dot.Y;
            track.Seen++;
            track.Missing = 0;
            var cropHash = HashRow(pixels, width, stride, dot, scanWidth);
            if (track.Name.Length > 0 && track.Hash != cropHash)
            {
                track.Name = "";
                track.Seen = 1;
            }
            if (track.Name.Length == 0 || track.Hash != cropHash)
            {
                var raw = ReadName(pixels, width, stride, dot, scanWidth);
                var snapped = SpeakerScan.SnapToKnown(raw, _known);
                if (snapped.Length >= 2 && snapped.Any(char.IsLetter))
                {
                    track.Name = snapped;
                    track.Hash = cropHash;
                }
                else
                {
                    track.Name = "";
                }
            }
        }

        foreach (var track in _tracks)
        {
            if (!track.Matched) track.Missing++;
        }
        _tracks.RemoveAll(t => t.Missing >= 3);

        return _tracks
            .Where(t => t.Seen >= 2 && t.Missing == 0 && t.Name.Length > 0)
            .OrderBy(t => t.Y)
            .Select(t => t.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    string ReadName(byte[] pixels, int width, int stride, SpeakerScan.Dot dot, int scanWidth)
    {
        if (_ocr == null) return "";
        int height = stride == 0 ? 0 : pixels.Length / stride;
        int x0 = Math.Clamp(dot.X + dot.Width, 0, Math.Max(0, width - 2));
        if (x0 + 8 > width || height < 8) return "";
        int x1 = Math.Clamp(Math.Min(scanWidth, x0 + 280), x0 + 8, width);
        int y0 = Math.Clamp(dot.Y - 16, 0, Math.Max(0, height - 8));
        int y1 = Math.Clamp(dot.Y + 16, y0 + 8, height);
        int w = x1 - x0;
        int h = y1 - y0;
        if (w < 8 || h < 8) return "";

        using var ink = new Bitmap(w * 2, h * 2, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        var inkBits = ink.LockBits(new Rectangle(0, 0, ink.Width, ink.Height), System.Drawing.Imaging.ImageLockMode.WriteOnly, ink.PixelFormat);
        try
        {
            unsafe
            {
                byte* dst = (byte*)inkBits.Scan0;
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        int p = (y0 + y) * stride + (x0 + x) * 4;
                        byte b = pixels[p], gg = pixels[p + 1], r = pixels[p + 2];
                        int lum = (r * 3 + gg * 6 + b) / 10;
                        byte inked = lum > 120 ? (byte)0 : (byte)255;
                        for (int dy = 0; dy < 2; dy++)
                        {
                            byte* row = dst + (y * 2 + dy) * inkBits.Stride + x * 8;
                            for (int dx = 0; dx < 2; dx++)
                            {
                                row[dx * 4] = inked;
                                row[dx * 4 + 1] = inked;
                                row[dx * 4 + 2] = inked;
                                row[dx * 4 + 3] = 255;
                            }
                        }
                    }
                }
            }
        }
        finally
        {
            ink.UnlockBits(inkBits);
        }

        try
        {
            var text = Recognize(ink).GetAwaiter().GetResult();
            return SpeakerScan.Clean(text);
        }
        catch
        {
            return "";
        }
    }

    async Task<string> Recognize(Bitmap bmp)
    {
        var lines = await RecognizeLines(bmp);
        return string.Join(' ', lines);
    }

    async Task<string[]> RecognizeRows(Bitmap bmp)
    {
        using var soft = ToSoftwareBitmap(bmp);
        var result = await _ocr!.RecognizeAsync(soft);
        var words = new List<(double Y, double X, string Text)>();
        foreach (var line in result.Lines)
        {
            foreach (var word in line.Words)
                words.Add((word.BoundingRect.Y, word.BoundingRect.X, word.Text));
        }
        if (words.Count == 0)
            return result.Lines.Select(line => line.Text).Where(text => !string.IsNullOrWhiteSpace(text)).ToArray();

        words.Sort((a, b) => a.Y == b.Y ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));
        var rows = new List<List<(double Y, double X, string Text)>>();
        foreach (var word in words)
        {
            if (rows.Count == 0 || Math.Abs(word.Y - rows[^1][0].Y) > 14)
                rows.Add([]);
            rows[^1].Add(word);
        }
        return rows
            .Select(row => string.Join(' ', row.OrderBy(word => word.X).Select(word => word.Text)))
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .ToArray();
    }

    async Task<string[]> RecognizeLines(Bitmap bmp)
    {
        using var soft = ToSoftwareBitmap(bmp);
        var result = await _ocr!.RecognizeAsync(soft);
        return result.Lines.Select(line => line.Text).Where(text => !string.IsNullOrWhiteSpace(text)).ToArray();
    }

    static SoftwareBitmap ToSoftwareBitmap(Bitmap bmp)
    {
        var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
        var data = bmp.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            int packed = bmp.Width * 4;
            var bytes = new byte[packed * bmp.Height];
            for (int y = 0; y < bmp.Height; y++)
                Marshal.Copy(data.Scan0 + y * data.Stride, bytes, y * packed, packed);
            var writer = new DataWriter();
            writer.WriteBytes(bytes);
            var buffer = writer.DetachBuffer();
            writer.Dispose();
            return SoftwareBitmap.CreateCopyFromBuffer(buffer, BitmapPixelFormat.Bgra8, bmp.Width, bmp.Height, BitmapAlphaMode.Premultiplied);
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    static int HashRow(byte[] pixels, int width, int stride, SpeakerScan.Dot dot, int scanWidth)
    {
        int height = stride == 0 ? 0 : pixels.Length / stride;
        int x0 = Math.Clamp(dot.X + 8, 0, width - 1);
        int x1 = Math.Clamp(Math.Min(scanWidth, x0 + 180), x0, width);
        int y = Math.Clamp(dot.Y, 0, Math.Max(0, height - 1));
        int hash = 17;
        for (int dy = -6; dy <= 6; dy += 3)
        {
            int rowY = Math.Clamp(y + dy, 0, Math.Max(0, height - 1));
            for (int x = x0; x < x1; x += 2)
            {
                int p = rowY * stride + x * 4;
                hash = hash * 31 + pixels[p] + pixels[p + 1] * 3 + pixels[p + 2] * 5;
            }
        }
        return hash;
    }

    static bool IsMostlyBlack(byte[] pixels, int width, int height, int stride)
    {
        long sum = 0;
        int n = 0;
        for (int y = height / 5; y < height * 4 / 5; y += 12)
        {
            int row = y * stride;
            for (int x = width / 10; x < width * 9 / 10; x += 12)
            {
                int i = row + x * 4;
                sum += pixels[i] + pixels[i + 1] + pixels[i + 2];
                n++;
            }
        }
        return n == 0 || sum / n < 8;
    }

    void CopyFrame(global::Windows.Graphics.DirectX.Direct3D11.IDirect3DSurface surface, int width, int height, out byte[] pixels, out int stride)
    {
        var texture = GetTexture(surface);
        var desc = texture.Description;
        desc.Usage = ResourceUsage.Staging;
        desc.BindFlags = BindFlags.None;
        desc.CPUAccessFlags = CpuAccessFlags.Read;
        desc.MiscFlags = ResourceOptionFlags.None;
        desc.ArraySize = 1;
        desc.MipLevels = 1;
        desc.SampleDescription = new SampleDescription(1, 0);
        using var staging = _device!.CreateTexture2D(desc);
        _context!.CopyResource(staging, texture);
        texture.Dispose();
        var mapped = _context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            stride = width * 4;
            if (_frame.Length != stride * height) _frame = new byte[stride * height];
            pixels = _frame;
            unsafe
            {
                byte* src = (byte*)mapped.DataPointer;
                for (int y = 0; y < height; y++)
                    Marshal.Copy((IntPtr)(src + y * mapped.RowPitch), pixels, y * stride, stride);
            }
        }
        finally
        {
            _context.Unmap(staging, 0);
        }
    }

    static ID3D11Texture2D GetTexture(global::Windows.Graphics.DirectX.Direct3D11.IDirect3DSurface surface)
    {
        var unknown = ((IWinRTObject)surface).NativeObject.ThisPtr;
        var accessId = new Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
        int hr = Marshal.QueryInterface(unknown, ref accessId, out var accessPtr);
        Marshal.ThrowExceptionForHR(hr);
        try
        {
            var access = (IDirect3DDxgiInterfaceAccess)Marshal.GetObjectForIUnknown(accessPtr);
            var texId = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
            Marshal.ThrowExceptionForHR(access.GetInterface(ref texId, out var texPtr));
            return new ID3D11Texture2D(texPtr);
        }
        finally
        {
            Marshal.Release(accessPtr);
        }
    }

    void EnsureCapture(IntPtr hwnd)
    {
        if (_session != null && hwnd == _hwnd) return;
        TearDownCapture();
        _hwnd = hwnd;
        EnsureDevice();
        var windowId = new global::Windows.UI.WindowId { Value = (ulong)hwnd.ToInt64() };
        _item = GraphicsCaptureItem.TryCreateFromWindowId(windowId)
            ?? throw new InvalidOperationException("Windows could not capture the Ventrilo window.");
        _size = _item.Size;
        if (_size.Width <= 0 || _size.Height <= 0)
            _size = new SizeInt32(1280, 800);
        _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            _winrtDevice,
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            2,
            _size);
        _session = _pool.CreateCaptureSession(_item);
        _session.IsCursorCaptureEnabled = false;
        try { _session.IsBorderRequired = false; } catch { /* keep going even if the border cannot be hidden */ }
        _session.StartCapture();
        _blackFrames = 0;
    }

    void EnsureDevice()
    {
        if (_device != null && !_device.DeviceRemovedReason.Failure) return;
        if (_device != null) ReleaseDevice();
        var hr = D3D11.D3D11CreateDevice(
            null,
            DriverType.Hardware,
            DeviceCreationFlags.BgraSupport,
            new[] { FeatureLevel.Level_11_0 },
            out _device,
            out _,
            out _context);
        hr.CheckError();
        using var dxgi = _device!.QueryInterface<IDXGIDevice>();
        int result = CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out var punk);
        Marshal.ThrowExceptionForHR(result);
        _winrtDevice = WinRT.MarshalInterface<IDirect3DDevice>.FromAbi(punk);
    }

    void TearDownCapture()
    {
        _session?.Dispose();
        _session = null;
        _pool?.Dispose();
        _pool = null;
        _item = null;
        _hwnd = IntPtr.Zero;
    }

    void ReleaseDevice()
    {
        if (_winrtDevice is IDisposable winrt) winrt.Dispose();
        _winrtDevice = null;
        _context?.Dispose();
        _context = null;
        _device?.Dispose();
        _device = null;
    }

    int ScanWidth(IntPtr hwnd, int frameWidth)
    {
        if (hwnd == _splitHwnd && frameWidth == _splitFrame && DateTime.UtcNow < _splitAt && _split > 0)
            return _split;
        int split = ReadSplit(hwnd, frameWidth);
        _splitHwnd = hwnd;
        _splitFrame = frameWidth;
        _split = split;
        _splitAt = DateTime.UtcNow.AddSeconds(2);
        return split;
    }

    int ReadSplit(IntPtr hwnd, int frameWidth)
    {
        int split = 440;
        int savedWidth = 0;
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "com.ventrilo.client", "settings.json");
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var doc = System.Text.Json.JsonDocument.Parse(stream);
            var root = doc.RootElement;
            if (root.TryGetProperty("splitWide", out var splitProp)) split = splitProp.GetInt32();
            if (root.TryGetProperty("window", out var window) && window.TryGetProperty("width", out var widthProp))
                savedWidth = widthProp.GetInt32();
            if (GetWindowRect(hwnd, out var rect))
            {
                int actual = rect.Right - rect.Left;
                if (actual > 0 && actual < 1100 && root.TryGetProperty("splitNarrow", out var narrow))
                    split = narrow.GetInt32();
                if (savedWidth > 0 && actual > 0)
                    split = (int)Math.Round(split * (actual / (double)savedWidth));
            }
        }
        catch
        {
            split = (int)(frameWidth * 0.38);
        }
        return Math.Clamp(split, 120, frameWidth - 8);
    }

    void EnsureKnownNames()
    {
        if ((DateTime.UtcNow - _knownAt).TotalSeconds < 30 && _known.Count > 0) return;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "com.ventrilo.client");
            var settingsPath = Path.Combine(dir, "settings.json");
            if (File.Exists(settingsPath))
            {
                using var stream = new FileStream(settingsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var doc = System.Text.Json.JsonDocument.Parse(stream);
                if (doc.RootElement.TryGetProperty("userName", out var user) && user.GetString() is { Length: > 0 } self)
                {
                    names.Add(self);
                    _selfName = self;
                }
            }
            var recentPath = Path.Combine(dir, "recent_names.json");
            if (File.Exists(recentPath))
            {
                using var stream = new FileStream(recentPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var doc = System.Text.Json.JsonDocument.Parse(stream);
                foreach (var server in doc.RootElement.EnumerateObject())
                {
                    if (!server.Value.TryGetProperty("names", out var people)) continue;
                    foreach (var person in people.EnumerateObject())
                    {
                        if (person.Value.TryGetProperty("name", out var nameProp) && nameProp.GetString() is { Length: > 1 } name)
                            names.Add(name);
                    }
                }
            }
        }
        catch
        {
            // Names are only a hint for the reader. The overlay still shows the text it read.
        }
        _known = names.ToList();
        _knownAt = DateTime.UtcNow;
    }

    static void WriteDump(string dir, byte[] pixels, int width, int height, int stride, int scanWidth)
    {
        Directory.CreateDirectory(dir);
        using var bmp = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        var bits = bmp.LockBits(new Rectangle(0, 0, width, height), System.Drawing.Imaging.ImageLockMode.WriteOnly, bmp.PixelFormat);
        try
        {
            for (int y = 0; y < height; y++)
                Marshal.Copy(pixels, y * stride, bits.Scan0 + y * bits.Stride, width * 4);
        }
        finally { bmp.UnlockBits(bits); }
        bmp.Save(Path.Combine(dir, "frame.png"), System.Drawing.Imaging.ImageFormat.Png);

        var all = SpeakerScan.FindAllDots(pixels, width, height, stride, scanWidth);
        var speaking = SpeakerScan.FindSpeakingDots(pixels, width, height, stride, scanWidth);
        using var g = Graphics.FromImage(bmp);
        using var greenPen = new Pen(Color.Lime, 2);
        using var grayPen = new Pen(Color.Orange, 1);
        foreach (var dot in all)
        {
            var pen = dot.Speaking ? greenPen : grayPen;
            g.DrawRectangle(pen, dot.X - dot.Width, dot.Y - dot.Height, dot.Width * 2, dot.Height * 2);
        }
        bmp.Save(Path.Combine(dir, "marked.png"), System.Drawing.Imaging.ImageFormat.Png);
        var lines = all.Select(d => $"{(d.Speaking ? "SPEAK" : "idle"),-5} {d.X,4},{d.Y,4} {d.Width}x{d.Height}");
        File.WriteAllLines(Path.Combine(dir, "dots.txt"), new[] { $"frame {width}x{height} scan {scanWidth} dots {all.Count} speaking {speaking.Count}" }.Concat(lines));
    }

    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("d3d11.dll", ExactSpelling = true)]
    static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    struct RECT { public int Left, Top, Right, Bottom; }

    [ComImport]
    [Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDirect3DDxgiInterfaceAccess
    {
        [PreserveSig] int GetInterface(ref Guid iid, out IntPtr ppv);
    }

    readonly record struct Notice(string Text, DateTime Until, DateTime At, bool FromChat, string Name, string Verb, DateTime Observed, string Key);
    readonly record struct ChatHit(string Key, string Name, bool Joined, DateTime? When, string Label);
    static readonly System.Text.RegularExpressions.Regex ChatLine = new(
        @"^(?:(?<time>\d{1,2}[:.]\d{2}(?:\s*(?:AM|PM))?)\s+)?(?<name>.+?)\s*(?<verb>joined|left)\s+the\s+chat\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    sealed class Track
    {
        public int Y;
        public int Seen;
        public int Missing;
        public bool Matched;
        public int Hash;
        public string Name = "";
    }
}
