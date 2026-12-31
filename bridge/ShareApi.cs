using System.Security.Cryptography;
using System.Text.Json;

namespace OtzariaBridge;

/// <summary>
/// "שיתוף חידושים" (1.0.23), החיבור ל-Windows: פעולות ל"אברך" (דרך Server, על 127.0.0.1 ובמפתח הצימוד כמו כל פעולה), אחסון מוצפן (DPAPI) וחלונית.
/// ההעברה עצמה, המאזין והפרוטוקול: ShareNode. כבוי עד שהמשתמש מפעיל, ומושהה כשהמחשב נעול.
/// </summary>
public static class ShareApi
{
    private sealed class Host : IShareHost
    {
        private static readonly byte[] Salt = System.Text.Encoding.UTF8.GetBytes("avrech-share");
        private static string PathOf(string n) => Path.Combine(Config.Dir, "share", n);
        public byte[] Load(string n)
        {
            try { return File.Exists(PathOf(n)) ? ProtectedData.Unprotect(File.ReadAllBytes(PathOf(n)), Salt, DataProtectionScope.CurrentUser) : null; }
            catch (Exception ex) when (ex is IOException or CryptographicException or UnauthorizedAccessException) { Config.Log("share load: " + ex.GetType().Name); return null; }
        }
        public void Save(string n, byte[] data)
        {
            try { Directory.CreateDirectory(Path.GetDirectoryName(PathOf(n))!); string t = PathOf(n) + ".tmp"; File.WriteAllBytes(t, ProtectedData.Protect(data, Salt, DataProtectionScope.CurrentUser)); File.Move(t, PathOf(n), true); }
            catch (Exception ex) when (ex is IOException or CryptographicException or UnauthorizedAccessException) { Config.Log("share save: " + ex.GetType().Name); }
        }
        public void Remove(string n) { try { File.Delete(PathOf(n)); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
        // בלי שמות, בלי תוכן ובלי כתובות
        public void Log(string s) => Config.Log(s);
        public bool Paused => Kiosk.IsActive;
        public bool Offline => OfflineMode.IsOn();
        public string InboxDir => Path.Combine(WebAsset.DownloadsFolder(), Lang.T("אברך - קבצים מחברים", "Avrech - files from friends"));
        public void Arrived(ShareMsg m, string who) => _wake.Set();
        public void PairAsked(string name, string code) => ShareForm.Pair(name, code);
        public void PairEnded(bool ok, string name) { ShareForm.EndPair(); if (ok) Tray.Notify(Program.AppName, Lang.T("חובר: ", "Connected: ") + name, ToolTipIcon.Info); }
    }
    internal static readonly ShareNode Node = new(new Host(), relay: new ZakshRelay());
    private static readonly AutoResetEvent _wake = new(false); private static Thread _loop;

    private static void NotLocked() { if (Kiosk.IsActive) throw new BridgeException("locked", "המחשב נעול. הפעולה אינה זמינה בזמן נעילה", 423); }
    private static void Route(string p, Func<JsonElement, object> f) => Server.Route(p, b =>
    {
        NotLocked();
        try { return f(b); }
        catch (KeyNotFoundException) { throw BridgeException.NotFound("לא נמצא"); }
        catch (InvalidOperationException ex) when (ex.Message is "off" or "busy") { throw new BridgeException(ex.Message, ex.Message == "off" ? "השיתוף כבוי" : "חיבור אחר באמצע", 409); }
    });

    public static void Register()
    {
        Route("/share/status", _ => Node.Status());
        Route("/share/msgs", _ => new { items = Node.Messages() });
        Route("/share/set", b => { Set(b); return Node.Status(); });
        Route("/share/pair/start", b => { Node.PairStart(b.Req("key")); return new { started = true }; });
        Route("/share/pair/answer", b => { ShareForm.EndPair(); return new { done = Node.PairAnswer(b.Bool("ok")) }; });
        Route("/share/invite", b => { if (b.Bool("end")) { Node.InviteEnd(); return Node.Status(); } string code = b.Str("code", ""); if (code.Length == 0) return new { code = Node.InviteMake() }; try { Node.InviteJoin(code); } catch (ArgumentException) { throw new BridgeException("code", "הקוד צריך להיות בן 10 תווים"); } return new { started = true }; });
        Route("/share/pics", _ => new { me = Node.Read(s => s.Img), friends = Node.Pictures() });
        Route("/share/friend", b => { Friend(b); return Node.Status(); });
        Route("/share/group", b => { Group(b); return Node.Status(); });
        Route("/share/send", b => new { id = Node.Send(b.Req("with"), Text(b)).Id });
        Route("/share/chidush", b => { byte[] d; try { d = Convert.FromBase64String(b.Req("data")); } catch (FormatException) { throw BridgeException.BadRequest("data"); } return new { id = Node.SendChidush(b.Req("with"), b.Str("title", ""), b.Str("name", "") + ".chidush", d, Refs(b)).Id }; });
        Route("/share/take", b => new { data = Node.Chidush(b.Req("id")) is { } d ? Convert.ToBase64String(d) : throw new KeyNotFoundException() });
        Route("/share/answer", b => { Node.Answer(b.Req("id"), b.Bool("ok")); return new { done = true }; });
        Route("/share/close", b => { Node.Close(b.Req("id"), b.Str("best", "")); return new { done = true }; });
        Route("/share/read", b => { Node.MarkRead(b.Req("with")); return new { done = true }; });
        Route("/share/forget", b => { Node.Forget(b.Req("with"), false); return new { done = true }; });
        Route("/share/folder", b => { string id = b.Str("id", ""), p = Node.Read(s => s.Msgs.FirstOrDefault(m => m.Id == id && !m.Out && m.File is { State: "got" })?.File.Path) ?? ""; Reveal(p); return new { opened = true }; });
        Server.Route("/share/file", async b => { NotLocked(); return await PickAndSend(b.Req("with")); });
    }

    private static void Set(JsonElement b)
    {
        string was = Node.Read(s => s.Img + "|" + s.Kol); Change(b); if (Node.Read(s => s.Img + "|" + s.Kol) != was) Node.Announce();
    }
    private static void Change(JsonElement b) => Node.Change(s =>
    {
        if (b.Has("img")) s.Img = ShareNode.Image(b.Str("img", "")); if (b.BoolOpt("net") is { } net) s.Net = net;
        if (b.Has("name")) s.Name = ShareNode.Clean(b.Str("name", ""), 40); if (b.Has("kol")) s.Kol = ShareNode.Clean(b.Str("kol", ""), 60);
        if (b.BoolOpt("on") is { } on) { if (on && s.Name.Length == 0) throw BridgeException.BadRequest("חסר שם"); s.On = on; if (!on) s.VisibleUntil = 0; }
        // גלוי למי שאינו חבר: תמיד לזמן קצוב, עד שעה
        if (b.Has("visible")) { long m = Math.Clamp(b.Long("visible", 0), 0, 60); s.VisibleUntil = m == 0 ? 0 : DateTimeOffset.UtcNow.ToUnixTimeSeconds() + m * 60; }
        if (b.BoolOpt("bt") is { } bt) s.Bt = bt; if (b.BoolOpt("popup") is { } pp) s.Popup = pp; if (b.BoolOpt("seder") is { } sd) s.InSeder = sd;
        ShareBt.Apply(s.On && s.Bt);
    });
    private static void Friend(JsonElement b)
    {
        string id = b.Req("id"); if (b.Bool("remove")) { Node.Forget(id, true); return; }
        Node.Change(s => { var f = s.Friends.FirstOrDefault(x => x.Id == id) ?? throw new KeyNotFoundException(); if (b.BoolOpt("block") is { } bl) f.Blocked = bl; if (ShareNode.Clean(b.Str("name", ""), 40) is { Length: > 0 } n) f.Name = n; });
    }
    private static void Group(JsonElement b)
    {
        string id = b.Str("id", ""), name = ShareNode.Clean(b.Str("name", ""), 60); if (b.Bool("remove")) { Node.Forget(id, true); return; }
        var ids = b.StrArray("ids"); Node.Change(s =>
        {
            var ok = ids.Where(i => s.Friends.Any(f => f.Id == i)).Distinct().Take(60).ToList(); if (name.Length == 0 || ok.Count == 0) throw BridgeException.BadRequest("חסר שם או חבר"); var g = s.Groups.FirstOrDefault(x => x.Id == id);
            if (g == null) { if (s.Groups.Count >= 60) throw BridgeException.BadRequest("יותר מדי חבורות"); s.Groups.Add(g = new ShareGroup { Id = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant() }); }
            // מי שבחבורה ואינו חבר שלי נשאר בה: ההודעות אליו עוברות דרך מי שמחובר אליו
            g.Name = name; g.Ids = g.Ids.Where(i => s.Friends.All(f => f.Id != i)).Concat(ok).Distinct().ToList();
        });
    }
    private static List<ShareRef> Refs(JsonElement b) => b.TryGetProperty("refs", out var r) && r.ValueKind == JsonValueKind.Array ? r.EnumerateArray().Take(40).Select(ShareNode.RefOf).Where(x => x != null).ToList() : new();
    private static ShareMsg Text(JsonElement b)
    {
        string k = b.Str("kind", "text"), re = b.Str("re", ""), t = ShareNode.Clean(b.Req("text"), ShareNode.MaxText, true); if (k is not ("text" or "q" or "a") || t.Length == 0) throw BridgeException.BadRequest("הודעה לא תקינה");
        return new ShareMsg { Kind = k, Text = t, Re = ShareNode.IsId(re) ? re : "", Quote = ShareNode.Clean(b.Str("quote", ""), 600, true), Refs = Refs(b) };
    }

    // הקובץ נבחר בחלון של Windows, ולכן תוסף אינו יכול לשלוח קובץ שהמשתמש לא בחר בעצמו
    private static async Task<object> PickAndSend(string with)
    {
        var pick = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Tray.Invoke(() =>
        {
            try
            {
                using var top = new Form { TopMost = true, ShowInTaskbar = false, Opacity = 0, StartPosition = FormStartPosition.CenterScreen }; top.Show(); top.Activate();
                using var d = new OpenFileDialog { Title = Lang.T("איזה קובץ לשלוח", "Which file to send"), Filter = Lang.T("כל הקבצים", "All files") + "|*.*" }; pick.TrySetResult(d.ShowDialog(top) == DialogResult.OK ? d.FileName : "");
            }
            catch (Exception ex) { Config.Log("share pick: " + ex.GetType().Name); pick.TrySetResult(""); }
        });
        string f; try { f = await pick.Task.WaitAsync(TimeSpan.FromSeconds(110)); } catch (TimeoutException) { return new { canceled = true }; } if (f.Length == 0) return new { canceled = true };
        try { return new { id = (await Node.SendFile(with, f)).Id }; }
        catch (NotSupportedException) { throw new BridgeException("type", "קובץ מהסוג הזה אי אפשר לשלוח, כי הוא מפעיל תוכנה"); }
        catch (ArgumentException) { throw new BridgeException("size", "הקובץ ריק או גדול מדי"); }
        catch (KeyNotFoundException) { throw BridgeException.NotFound("החבר לא נמצא"); }
    }
    // פותח את התיקייה ומסמן את הקובץ. הקובץ עצמו לא נפתח
    private static void Reveal(string p)
    {
        if (p.Length == 0 || !File.Exists(p)) throw new KeyNotFoundException(); var i = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")) { UseShellExecute = false }; i.Arguments = "/select,\"" + p + "\""; System.Diagnostics.Process.Start(i)?.Dispose();
    }

    // ------------------------------------------------------------ חלונית
    public static void Start()
    {
        try { Node.Start(); if (Node.Read(s => s.On && s.Bt)) ShareBt.Apply(true); } catch (Exception ex) { Config.Log("share start: " + ex.GetType().Name); }
        if (_loop != null) return; _loop = new Thread(Loop) { IsBackground = true, Name = "share" }; _loop.Start();
    }
    /// <summary>מה להציג: הודעה אחת, וכמה עוד מחכות. בזמן הסדרים מחכים, אלא אם נבחר אחרת</summary>
    internal static (ShareMsg M, string Who, int More)? Next(ShareState s, bool inSeder)
    {
        if (!s.On || !s.Popup || inSeder && !s.InSeder) return null; var l = s.Msgs.Where(m => !m.Out && !m.Shown && !m.Read && m.Kind is not ("close" or "no" or "got" or "me") && s.Friends.Any(f => f.Id == m.Peer && !f.Blocked)).ToList();
        return l.Count == 0 ? null : (l[^1], s.Friends.First(f => f.Id == l[^1].Peer).Name, l.Count - 1);
    }
    private static void Loop()
    {
        while (true)
        {
            _wake.WaitOne(10000);
            try
            {
                if (ShareForm.IsOpen || !Node.Read(s => s.On && s.Popup && s.Msgs.Any(m => !m.Out && !m.Shown && !m.Read)) || AskForm.IsOpen || AskPopup.Busy()) continue;
                if (Node.Read(s => Next(s, PhoneWatch.InQuiet())) is not { } n) continue;
                Node.Change(s => { foreach (var m in s.Msgs) if (!m.Out) m.Shown = true; }); ShareForm.Message(n.M, n.Who, n.More);
            }
            catch (Exception ex) { Config.Log("share popup: " + ex.GetType().Name); }
        }
    }
}

/// <summary>חלונית קטנה מעל כל התוכנות: מי שלח, שורה ראשונה, ו"לקבל" או "לענות". גם אישור חיבור עם קוד. לא לוקחת את המיקוד עד שלוחצים</summary>
internal sealed class ShareForm : Form
{
    private static ShareForm _f; private static volatile bool _open; private bool _pair, _active;
    public static bool IsOpen => _open;
    private readonly System.Windows.Forms.Timer _t = new() { Interval = 30000 };
    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams { get { var p = base.CreateParams; if (!_active) p.ExStyle |= 0x08000000; p.ExStyle |= 0x00000080 | 0x00000008; p.ClassStyle |= 0x20000; return p; } }

    internal static string Line(ShareMsg m) => m.Kind switch
    {
        "chidush" => Lang.T("חידוש: ", "Chidush: ") + m.Text,
        "file" => Lang.T("קובץ: ", "File: ") + m.File.Name + " (" + Size(m.File.Size) + ")",
        _ => (m.Kind == "q" ? Lang.T("שאלה: ", "Question: ") : "") + (m.Text.Split('\n')[0] is { Length: > 140 } t ? t[..140] + "…" : m.Text.Split('\n')[0]),
    };
    internal static string Size(long b) => b < 1024 * 1024 ? Math.Max(1, b / 1024) + " KB" : (b / 1048576.0).ToString("0.#") + " MB";

    private ShareForm(string title, string text, string big, params (string T, bool Main, Action<ShareForm> A)[] buttons)
    {
        FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true; StartPosition = FormStartPosition.Manual; AutoScaleMode = AutoScaleMode.None; DoubleBuffered = true; BackColor = UiStyle.Page;
        RightToLeft = Lang.En ? RightToLeft.No : RightToLeft.Yes; AccessibleName = Text = title; _ = Handle; float k = DeviceDpi / 96f; int S(double v) => (int)Math.Round(v * k); int W = S(380), pad = S(16), y = S(12);
        Font F(float px, FontStyle st = FontStyle.Regular) => new("Segoe UI", px * k, st, GraphicsUnit.Pixel); void Put(Control c, int l, int t, int w, int h) { c.SetBounds(Lang.En ? l : W - l - w, t, w, h); Controls.Add(c); }
        Label L(string t, Font f, Color c, ContentAlignment a = ContentAlignment.MiddleLeft) => new() { Text = t, Font = f, ForeColor = c, UseMnemonic = false, TextAlign = a, BackColor = Color.Transparent, AutoEllipsis = true };
        Put(L(title, F(16, FontStyle.Bold), Color.FromArgb(58, 48, 32)), pad, y, W - pad * 2 - S(30), S(28));
        var x = L("✕", F(14), UiStyle.GoldText, ContentAlignment.MiddleCenter); x.Cursor = Cursors.Hand; x.AccessibleName = Lang.T("סגירה", "Close"); x.Click += (_, _) => Close(); Put(x, W - S(36), S(10), S(26), S(26)); y += S(34);
        if (big != null) { Put(L(big, F(30, FontStyle.Bold), UiStyle.GoldText, ContentAlignment.MiddleCenter), pad, y, W - pad * 2, S(44)); y += S(50); }
        var b = L(text, F(14.5f), Color.FromArgb(58, 48, 32), ContentAlignment.TopLeft); int h = Math.Clamp(TextRenderer.MeasureText(text, b.Font, new Size(W - pad * 2, 0), TextFormatFlags.WordBreak).Height + S(6), S(24), S(96)); Put(b, pad, y, W - pad * 2, h); y += h + S(10);
        _box = new TextBox { Font = F(14.5f), Visible = false, MaxLength = 2000, AccessibleName = Lang.T("התשובה", "The reply") }; Put(_box, pad, y, W - pad * 2, S(30));
        int gap = S(8), n = Math.Max(1, buttons.Length), bw = (W - pad * 2 - gap * (n - 1)) / n;
        for (int i = 0; i < buttons.Length; i++)
        {
            var q = buttons[i]; var u = new Button { Text = q.T, Font = F(14), FlatStyle = FlatStyle.Flat, TabStop = true, Cursor = Cursors.Hand, UseMnemonic = false, BackColor = q.Main ? UiStyle.Gold : Color.White, ForeColor = q.Main ? Color.White : UiStyle.GoldText };
            u.FlatAppearance.BorderColor = q.Main ? UiStyle.Gold : UiStyle.Line; u.Click += (_, _) => q.A(this); Put(u, pad + i * (bw + gap), y, bw, S(36)); _btns.Add(u);
        }
        ClientSize = new Size(W, y + S(52)); Paint += (_, e) => { using var p = new Pen(UiStyle.Gold); e.Graphics.DrawRectangle(p, 0, 0, Width - 1, Height - 1); };
        _t.Tick += (_, _) => Close(); FormClosed += (_, _) => { _t.Dispose(); if (_f == this) { _f = null; _open = false; } };
    }
    private readonly TextBox _box; private readonly List<Button> _btns = new();

    // ״לענות״: רק מכאן החלונית מקבלת מקלדת
    private void Reply(ShareMsg m)
    {
        if (_box.Visible) { string t = _box.Text.Trim(); if (t.Length > 0) try { ShareApi.Node.Send(m.Group.Length > 0 ? m.Group : m.Peer, new ShareMsg { Kind = m.Kind == "q" ? "a" : "text", Text = ShareNode.Clean(t, 2000), Re = m.Id }); } catch (KeyNotFoundException) { } Close(); return; }
        _t.Stop(); int d = _box.Height + 10; foreach (var b in _btns) b.Top += d; Height += d; _box.Visible = true; _btns[0].Text = Lang.T("שליחה", "Send"); AcceptButton = _btns[0]; _active = true; UpdateStyles(); Activate(); _box.Focus();
    }
    private static void Open(Func<ShareForm> make, int ms, bool pair)
    {
        _open = true;
        Tray.Invoke(() =>
        {
            try
            {
                if (_f is { IsDisposed: false }) { if (_f._pair && !pair) return; _f.Close(); }
                _open = true; _f = make(); _f._pair = pair; var a = (Screen.PrimaryScreen ?? Screen.AllScreens[0]).WorkingArea; int g = (int)(20 * _f.DeviceDpi / 96f);
                _f.Location = new Point(Lang.En ? a.Right - _f.Width - g : a.Left + g, a.Bottom - _f.Height - g); _f.Show(); _f._t.Interval = ms; _f._t.Start();
            }
            catch (Exception ex) { _open = false; Config.Log("share form: " + ex.GetType().Name); }
        });
    }
    public static void Message(ShareMsg m, string who, int more)
    {
        string text = Line(m) + (more > 0 ? "\n" + (more == 1 ? Lang.T("ועוד הודעה אחת", "and one more") : Lang.T("ועוד " + more + " הודעות", "and " + more + " more")) : ""), later = Lang.T("אחר כך", "Later");
        Open(() => m.File != null
            ? new ShareForm(who, text, null, (Lang.T("לקבל", "Accept"), true, f => { f.Close(); Safe(() => ShareApi.Node.Answer(m.Id, true)); }), (Lang.T("לא", "No"), false, f => { f.Close(); Safe(() => ShareApi.Node.Answer(m.Id, false)); }), (later, false, f => f.Close()))
            : new ShareForm(who, text, null, (Lang.T("לענות", "Reply"), true, f => f.Reply(m)), (later, false, f => f.Close())), 30000, false);
    }
    private static void Safe(Action a) { try { a(); } catch (KeyNotFoundException) { } }
    public static void Pair(string name, string code)
    {
        void Say(ShareForm f, bool ok) { f.Close(); ShareApi.Node.PairAnswer(ok); }
        Open(() => new ShareForm(name + Lang.T(" רוצה להתחבר אליך", " wants to connect"), Lang.T("אותו מספר מופיע עכשיו גם במסך שלו? אם לא, לוחצים ״לא״.", "Does his screen show the same number? If not, click No."), code, (Lang.T("כן, אותו מספר", "Yes, the same"), true, f => Say(f, true)), (Lang.T("לא", "No"), false, f => Say(f, false))), 110000, true);
    }
    public static void EndPair() => Tray.Invoke(() => { if (_f is { IsDisposed: false, _pair: true }) _f.Close(); });
}
