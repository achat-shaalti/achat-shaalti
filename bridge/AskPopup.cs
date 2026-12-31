using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OtzariaBridge;

/// <summary>
/// שאלות חיזוק (1.0.22): כל כמה דקות נפתחת מעל כל התוכנות שאלה אחת שהמשתמש קבע ב"אברך", והוא עונה בלחיצה. פועל גם כשאוצריא סגורה.
/// "אברך" מוסר את השאלות ואת השעות, ואוסף את התשובות למעקב. הכול אישי, ולכן מוצפן בחשבון המשתמש (DPAPI), ואינו נרשם ביומן.
/// לא קופץ בשבת וביום טוב, באמצע שיחה, בהקלטה, במחשב נעול, בתוכנה במסך מלא, וכשאין מי שמשתמש במחשב.
/// </summary>
public static class AskPopup
{
    public sealed class Question { [JsonPropertyName("id")] public string Id { get; set; } = ""; [JsonPropertyName("t")] public string Text { get; set; } = ""; }
    public sealed class Answer { [JsonPropertyName("id")] public string Id { get; set; } = ""; [JsonPropertyName("q")] public string Q { get; set; } = ""; [JsonPropertyName("v")] public int V { get; set; } [JsonPropertyName("time")] public string Time { get; set; } = ""; }
    public sealed class Store
    {
        [JsonPropertyName("on")] public bool On { get; set; }
        [JsonPropertyName("every")] public int Every { get; set; } = 60;
        [JsonPropertyName("windows")] public long[][] Windows { get; set; } = Array.Empty<long[]>();
        [JsonPropertyName("list")] public List<Question> List { get; set; } = new();
        [JsonPropertyName("answers")] public List<Answer> Answers { get; set; } = new();
        [JsonPropertyName("last")] public long Last { get; set; }
        [JsonPropertyName("next")] public int Next { get; set; }
    }
    private static readonly object Gate = new();
    private static Store _s; private static Thread _loop;
    private static string FileName => Path.Combine(Config.Dir, "ask.dat");

    public static void Register()
    {
        Server.Route("/ask/status", _ => Status());
        Server.Route("/ask/set", b => { NotLocked(); Set(b); return Status(); });
        Server.Route("/ask/test", b => { NotLocked(); var q = Clean(b.Str("t"), 160); if (q.Length == 0) throw BridgeException.BadRequest("חסרה שאלה"); AskForm.Open(q, null); return new { shown = true }; });
        Server.Route("/ask/answers", _ => { NotLocked(); lock (Gate) return new { answers = Load().Answers.ToArray() }; });
        Server.Route("/ask/done", b => { NotLocked(); var ids = b.StrArray("ids").ToHashSet(); lock (Gate) { Load().Answers.RemoveAll(a => ids.Contains(a.Id)); Save(); } return Status(); });
    }
    private static void NotLocked() { if (Kiosk.IsActive) throw new BridgeException("locked", "המחשב נעול. הפעולה אינה זמינה בזמן נעילה", 423); }
    private static object Status() { lock (Gate) { var s = Load(); return new { on = s.On, every = s.Every, count = s.List.Count, answers = s.Answers.Count }; } }
    private static string Clean(string t, int max) => new string((t ?? "").Where(c => !char.IsControl(c)).Take(max).ToArray()).Trim();

    /// <summary>הגדרות תקינות בלבד. חלונות: [מ, עד] בדקות מ-1970, כמו ב-/phone/watch/set</summary>
    public static Store Parse(JsonElement b)
    {
        var s = new Store { On = b.Bool("on", false), Every = Math.Clamp((int)b.Long("every", 60), 5, 720) };
        var w = new List<long[]>();
        if (b.TryGetProperty("windows", out var a) && a.ValueKind == JsonValueKind.Array)
            foreach (var x in a.EnumerateArray().Take(300))
                if (x.ValueKind == JsonValueKind.Array && x.GetArrayLength() == 2 && x[0].ValueKind == JsonValueKind.Number && x[1].ValueKind == JsonValueKind.Number && x[0].TryGetInt64(out long f) && x[1].TryGetInt64(out long t) && t > f && t - f <= 1440) w.Add(new[] { f, t });
        s.Windows = w.ToArray();
        if (b.TryGetProperty("list", out var l) && l.ValueKind == JsonValueKind.Array)
            foreach (var x in l.EnumerateArray().Take(40))
                if (x.ValueKind == JsonValueKind.Object && System.Text.RegularExpressions.Regex.IsMatch(x.Str("id") ?? "", @"^[\w-]{1,40}\z") && Clean(x.Str("t"), 160) is { Length: > 0 } q) s.List.Add(new() { Id = x.Str("id"), Text = q });
        return s;
    }
    private static void Set(JsonElement b)
    {
        var n = Parse(b);
        lock (Gate)
        {
            var s = Load();
            // הפעלה מחדש או שינוי המרווח: סופרים מעכשיו, ולא קופצים מיד
            if (n.On && !s.On || n.Every != s.Every) s.Last = Now();
            s.On = n.On; s.Every = n.Every; s.Windows = n.Windows; s.List = n.List; Save();
        }
        Start();
    }

    private static Store Load()
    {
        if (_s != null) return _s;
        try { if (File.Exists(FileName)) return _s = JsonSerializer.Deserialize<Store>(ProtectedData.Unprotect(File.ReadAllBytes(FileName), null, DataProtectionScope.CurrentUser)) ?? new(); }
        catch (Exception ex) when (ex is IOException or CryptographicException or JsonException or UnauthorizedAccessException) { Config.Log("ask: " + ex.GetType().Name); }
        return _s = new();
    }
    private static void Save()
    {
        try { File.WriteAllBytes(FileName + ".tmp", ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(_s), null, DataProtectionScope.CurrentUser)); File.Move(FileName + ".tmp", FileName, true); }
        catch (Exception ex) when (ex is IOException or CryptographicException or UnauthorizedAccessException) { Config.Log("ask: " + ex.GetType().Name); }
    }
    private static long Now() => (long)(DateTime.UtcNow - DateTime.UnixEpoch).TotalMinutes;

    public static bool Due(Store s, long now) => s.On && s.List.Count > 0 && now - s.Last >= s.Every && s.Windows.Any(w => now >= w[0] && now < w[1]);

    public static void Start()
    {
        lock (Gate) { if (_loop != null || !Load().On) return; _loop = new Thread(Loop) { IsBackground = true, Name = "ask" }; _loop.Start(); }
    }
    private static void Loop()
    {
        while (true)
        {
            lock (Gate) if (!Load().On) { _loop = null; return; }
            try { Tick(); } catch (Exception ex) { Config.Log("ask: " + ex.GetType().Name); }
            Thread.Sleep(15000);
        }
    }
    private static void Tick()
    {
        Question q;
        lock (Gate)
        {
            var s = Load(); long now = Now();
            if (!Due(s, now) || AskForm.IsOpen || Busy()) return;
            q = s.List[s.Next % s.List.Count]; s.Next = (s.Next + 1) % s.List.Count; s.Last = now; Save();
        }
        AskForm.Open(q.Text, v => { lock (Gate) { var s = Load(); s.Answers.Add(new() { Id = Guid.NewGuid().ToString("N")[..12], Q = q.Id, V = v, Time = DateTime.Now.ToString("yyyy-MM-dd'T'HH:mm") }); if (s.Answers.Count > 2000) s.Answers.RemoveRange(0, s.Answers.Count - 2000); Save(); } });
    }

    [StructLayout(LayoutKind.Sequential)] private struct LastInput { public uint Size, Time; }
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LastInput l);
    [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int state);
    internal static bool Busy()
    {
        if (Kiosk.IsActive || PhoneLine.State().Call.Length > 0 || Recorder.Current.Length > 0 || StudyApi.Quiet(DateTime.Now, Config.Get("kiosk.zmanimDiaspora", false))) return true;
        var l = new LastInput { Size = 8 }; if (GetLastInputInfo(ref l) && unchecked((uint)Environment.TickCount - l.Time) > 180000) return true;
        // 2: מסך מלא, 3: משחק במסך מלא, 4: מצגת, 1: אין משתמש
        return SHQueryUserNotificationState(out int st) == 0 && st is >= 1 and <= 4;
    }
}

/// <summary>חלונית השאלה: באותו עיצוב של חלונית השיחה. לא לוקחת את המיקוד, ונסגרת מעצמה אחרי דקה וחצי</summary>
internal sealed class AskForm : Form
{
    private static AskForm _f; private static volatile bool _open;
    public static bool IsOpen => _open;
    /// <summary>התשובות, מהגבוהה לנמוכה: 4 עד 0</summary>
    public static readonly (string He, string En)[] Levels = { ("כן", "Yes"), ("קרוב", "Close"), ("ממוצע", "So-so"), ("פחות", "Less"), ("לא", "No") };
    private readonly System.Windows.Forms.Timer _t = new() { Interval = 90000 };
    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams { get { var p = base.CreateParams; p.ExStyle |= 0x08000000 | 0x00000080 | 0x00000008; p.ClassStyle |= 0x20000; return p; } }

    internal AskForm(string text, Action<int> done)
    {
        FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true; StartPosition = FormStartPosition.Manual; AutoScaleMode = AutoScaleMode.None; DoubleBuffered = true; BackColor = UiStyle.Page;
        RightToLeft = Lang.En ? RightToLeft.No : RightToLeft.Yes; AccessibleName = Text = text; _ = Handle;
        float k = DeviceDpi / 96f; int S(double v) => (int)Math.Round(v * k); int W = S(380), pad = S(16);
        Font F(float px, FontStyle st = FontStyle.Regular) => new("Segoe UI", px * k, st, GraphicsUnit.Pixel);
        void Put(Control c, int l, int t, int w, int h) { c.SetBounds(Lang.En ? l : W - l - w, t, w, h); Controls.Add(c); }
        var q = new Label { Text = text, Font = F(17, FontStyle.Bold), ForeColor = Color.FromArgb(58, 48, 32), UseMnemonic = false, TextAlign = ContentAlignment.MiddleLeft, BackColor = Color.Transparent };
        int h = Math.Clamp(TextRenderer.MeasureText(text, q.Font, new Size(W - pad * 2 - S(34), 0), TextFormatFlags.WordBreak).Height + S(6), S(30), S(130));
        Put(q, pad, S(14), W - pad * 2 - S(30), h);
        var x = new Label { Text = "✕", Font = F(14), ForeColor = UiStyle.GoldText, TextAlign = ContentAlignment.MiddleCenter, Cursor = Cursors.Hand, AccessibleName = Lang.T("לא עכשיו", "Not now"), BackColor = Color.Transparent };
        x.Click += (_, _) => Close(); Put(x, W - S(36), S(10), S(26), S(26));
        int y = S(14) + h + S(12), gap = S(6), bw = (W - pad * 2 - gap * 4) / 5;
        for (int i = 0; i < 5; i++)
        {
            int v = 4 - i; var b = new Button { Text = Lang.T(Levels[i].He, Levels[i].En), Font = F(13.5f), FlatStyle = FlatStyle.Flat, TabStop = false, Cursor = Cursors.Hand, BackColor = i == 0 ? UiStyle.Gold : Color.White, ForeColor = i == 0 ? Color.White : UiStyle.GoldText, UseMnemonic = false };
            b.FlatAppearance.BorderColor = i == 0 ? UiStyle.Gold : UiStyle.Line; b.Click += (_, _) => { Close(); done?.Invoke(v); }; Put(b, pad + i * (bw + gap), y, bw, S(36));
        }
        ClientSize = new Size(W, y + S(36) + S(16));
        Paint += (_, e) => { using var p = new Pen(UiStyle.Gold); e.Graphics.DrawRectangle(p, 0, 0, Width - 1, Height - 1); };
        _t.Tick += (_, _) => Close(); FormClosed += (_, _) => { _t.Dispose(); _open = false; };
    }

    public static void Open(string text, Action<int> done)
    {
        _open = true;
        Tray.Invoke(() =>
        {
            try
            {
                if (_f is { IsDisposed: false }) _f.Close();
                _open = true; _f = new AskForm(text, done); var a = (Screen.PrimaryScreen ?? Screen.AllScreens[0]).WorkingArea;
                _f.Location = new Point(a.Left + (a.Width - _f.Width) / 2, a.Top + (int)(24 * _f.DeviceDpi / 96f)); _f.Show(); _f._t.Start();
            }
            catch (Exception ex) { _open = false; Config.Log("ask form: " + ex.GetType().Name); }
        });
    }
}
