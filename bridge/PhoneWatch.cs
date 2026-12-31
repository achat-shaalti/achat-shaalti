using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OtzariaBridge;

/// <summary>
/// הטלפון ברקע, גם כשאוצריא סגורה (1.0.21): חיבור לטלפון, חלונית קטנה מעל כל התוכנות בזמן שיחה, והעברה לשקט בשעות הלימוד.
/// "אברך" מוסר את ההגדרות פעם אחת (/phone/watch/set), והגשר ממשיך לפיהן. התזכורות אינן כאן: אוצריא מתזמנת אותן ב-Windows עצמו.
/// השמות של אנשי הקשר נשמרים מוצפנים בחשבון המשתמש (DPAPI), ורק כדי להציג מי מתקשר.
/// </summary>
public static class PhoneWatch
{
    private const string KSet = "phone.watch.json", KMode = "phone.watch.mode";
    public sealed record Settings(bool On, string Popup, long[][] Quiet, string[] Loud, string Mode, string Phone, long[][] Silent);
    private static readonly object Gate = new();
    private static Settings _s = new(false, "always", Array.Empty<long[]>(), Array.Empty<string>(), "", "", Array.Empty<long[]>());
    private static Dictionary<string, string> _names = new();
    private static Thread _loop;
    private static DateTime _alive = DateTime.MinValue;
    private static string NamesFile => Path.Combine(Config.Dir, "phone-names.dat");

    public static void Register()
    {
        Server.Route("/phone/watch/set", b => { NotLocked(); Set(b); return Status(); });
        Server.Route("/phone/watch/status", _ => Status());
        Server.Route("/phone/watch/names", b => { NotLocked(); SetNames(b); return new { count = _names.Count }; });
        // התוסף חי ומטפל בעצמו בהעברה לשקט
        Server.Route("/phone/watch/alive", _ => { _alive = DateTime.UtcNow; return new { ok = true }; });
        Server.Route("/phone/watch/show", _ => { NotLocked(); CallForm.Reveal(); return new { ok = true }; });
    }
    private static void NotLocked() { if (Kiosk.IsActive) throw new BridgeException("locked", "המחשב נעול. הפעולה אינה זמינה בזמן נעילה", 423); }
    private static object Status() { lock (Gate) return new { on = _s.On, popup = _s.Popup, mode = _s.Mode, names = _names.Count, released = PhoneLineApi.Released }; }

    /// <summary>הגדרות תקינות בלבד. חלונות זמן: [מ, עד] בדקות מ-1970</summary>
    public static Settings Parse(JsonElement b)
    {
        static long[][] W(JsonElement b, string k)
        {
            var l = new List<long[]>();
            if (b.TryGetProperty(k, out var a) && a.ValueKind == JsonValueKind.Array)
                foreach (var x in a.EnumerateArray().Take(200))
                    if (x.ValueKind == JsonValueKind.Array && x.GetArrayLength() == 2 && x[0].ValueKind == JsonValueKind.Number && x[1].ValueKind == JsonValueKind.Number && x[0].TryGetInt64(out long f) && x[1].TryGetInt64(out long t) && t > f && t - f <= 1440) l.Add(new[] { f, t });
            return l.ToArray();
        }
        string p = b.Str("popup", "always"), m = b.Str("mode", ""), id = b.Str("phone", "") ?? "";
        return new(b.Bool("on"), p is "quiet" or "no" ? p : "always", W(b, "quiet"), b.StrArray("loud").Select(Num).Where(n => n.Length > 2).Take(500).ToArray(),
            m is "silent" or "vibrate" ? m : "", System.Text.RegularExpressions.Regex.IsMatch(id, @"^[0-9A-F]{12}\z") ? id : "", W(b, "silent"));
    }
    public static bool In(long[][] w, DateTime utc) { long n = (long)(utc - DateTime.UnixEpoch).TotalMinutes; return w.Any(x => n >= x[0] && n < x[1]); }
    public static string Num(string s) { s = new string((s ?? "").Where(c => char.IsAsciiDigit(c) || c == '+').ToArray()); return s.StartsWith("+972") ? "0" + s[4..] : s.StartsWith("00972") ? "0" + s[5..] : s; }

    private static void Set(JsonElement b)
    {
        var s = Parse(b);
        lock (Gate) { _s = s; Config.Set(KSet, JsonSerializer.Serialize(s)); Config.Save(); }
        Run();
    }

    private static void SetNames(JsonElement b)
    {
        var d = new Dictionary<string, string>();
        if (b.TryGetProperty("list", out var a) && a.ValueKind == JsonValueKind.Array)
            foreach (var x in a.EnumerateArray().Take(20000))
                if (x.ValueKind == JsonValueKind.Array && x.GetArrayLength() == 2 && x[0].ValueKind == JsonValueKind.String && x[1].ValueKind == JsonValueKind.String && Num(x[1].GetString()) is { Length: > 2 } n)
                { string name = new string(x[0].GetString().Where(c => !char.IsControl(c)).Take(80).ToArray()); d.TryAdd(n, name); }
        lock (Gate) _names = d;
        try
        {
            if (d.Count == 0) { File.Delete(NamesFile); return; }
            File.WriteAllBytes(NamesFile + ".tmp", ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(d), null, DataProtectionScope.CurrentUser)); File.Move(NamesFile + ".tmp", NamesFile, true);
        }
        catch (Exception ex) when (ex is IOException or CryptographicException or UnauthorizedAccessException) { Config.Log("phone names: " + ex.GetType().Name); }
    }
    public static string NameOf(string number) { lock (Gate) return _names.TryGetValue(Num(number), out var n) ? n : ""; }

    public static void Start()
    {
        try { lock (Gate) _s = JsonSerializer.Deserialize<Settings>(Config.Get(KSet, "")) ?? _s; } catch (Exception ex) when (ex is JsonException or NotSupportedException) { }
        try { if (File.Exists(NamesFile)) lock (Gate) _names = JsonSerializer.Deserialize<Dictionary<string, string>>(ProtectedData.Unprotect(File.ReadAllBytes(NamesFile), null, DataProtectionScope.CurrentUser)) ?? new(); }
        catch (Exception ex) when (ex is IOException or CryptographicException or JsonException) { Config.Log("phone names: " + ex.GetType().Name); }
        Run();
    }

    private static bool Wanted { get { lock (Gate) return _s.On || _s.Mode.Length > 0 || Config.Get(KMode, "").Length > 0; } }
    private static void Run()
    {
        lock (Gate)
        {
            if (_loop != null || !(_s.On || _s.Mode.Length > 0 || Config.Get(KMode, "").Length > 0)) return;
            _loop = new Thread(Loop) { IsBackground = true, Name = "phone-watch" }; _loop.Start();
        }
    }

    private static void Loop()
    {
        int n = 0;
        while (true)
        {
            lock (Gate) if (!Wanted) { _loop = null; CallForm.Update(null, false); return; }
            try { Tick(n++).GetAwaiter().GetResult(); } catch (Exception ex) { Config.Log("phone-watch: " + ex.GetType().Name + " " + ex.Message); }
            Thread.Sleep(1000);
        }
    }

    private static async Task Tick(int n)
    {
        Settings s; lock (Gate) s = _s;
        var c = PhoneLine.State();
        if (s.On && !c.Connected && n % 10 == 0) await PhoneLineApi.AutoConnect();
        bool quiet = s.Popup == "quiet" && In(s.Quiet, DateTime.UtcNow) && !s.Loud.Contains(Num(c.Number));
        bool show = s.On && s.Popup != "no" && c.Call.Length > 0 && !Kiosk.IsActive && !(c.Call == "Incoming" && quiet) && !OtzariaInFront();
        CallForm.Update(c, show);
        if (n % 20 == 0) await Profile(s);
    }

    /// <summary>שקט או רטט בשעות הלימוד. כשאוצריא פתוחה "אברך" עושה זאת בעצמו (alive), והגשר רק זוכר מה המצב</summary>
    private static async Task Profile(Settings s)
    {
        if ((DateTime.UtcNow - _alive).TotalSeconds < 150) return;
        if (StudyApi.Quiet(DateTime.Now, Config.Get("kiosk.zmanimDiaspora", false))) return;
        string want = s.Mode.Length > 0 && In(s.Silent, DateTime.UtcNow) ? s.Mode : "", cur = Config.Get(KMode, "");
        if (want == cur) return;
        Config.Set(KMode, want); Config.Save();
        bool ok = await AvrechApi.TryProfile(want.Length > 0 ? want : "normal", s.Phone);
        if (!ok) Tray.Notify(Program.AppName, want.Length > 0 ? Lang.T("מתחיל הלימוד. כדאי להעביר את הטלפון לשקט", "Study time starts. Consider silencing the phone") : Lang.T("הסדר הסתיים. אפשר להחזיר את הטלפון לצלצול", "The session ended. You can turn the ringer back on"), ToolTipIcon.Info);
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    /// <summary>אוצריא בחזית: שם מוצגת החלונית של "אברך" עצמו</summary>
    private static bool OtzariaInFront()
    {
        try { GetWindowThreadProcessId(GetForegroundWindow(), out uint pid); if (pid == 0) return false; using var p = Process.GetProcessById((int)pid); return p.ProcessName.Equals("otzaria", StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return false; }
    }
}

/// <summary>החלונית: מעל כל התוכנות, בלי לקחת את המיקוד מהתוכנה שעובדים בה. נגררת, מתכווצת לשורה אחת, וזוכרת את המקום</summary>
internal sealed class CallForm : Form
{
    private static CallForm _f;
    private static string _hidden = ""; // השיחה שהמשתמש הסתיר
    private readonly Label _who = new() { AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
    private readonly Label _state = new() { AutoSize = false, Dock = DockStyle.Bottom, Height = 22, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Color.DimGray };
    private readonly FlowLayoutPanel _btns = new() { Dock = DockStyle.Bottom, Height = 78, WrapContents = true, Padding = new Padding(6, 2, 6, 4) };
    private readonly Panel _head = new() { Dock = DockStyle.Fill, Padding = new Padding(12, 4, 8, 0) };
    private readonly Button _small = Btn("", 30), _close = Btn("✕", 30);
    private string _key = "";
    private Point _drag;
    private static bool Mini { get => Config.Get("phone.popup.mini", false); set { Config.Set("phone.popup.mini", value); Config.Save(); } }

    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams { get { var p = base.CreateParams; p.ExStyle |= 0x08000000 | 0x00000080 | 0x00000008; return p; } } // NOACTIVATE, TOOLWINDOW, TOPMOST

    private static Button Btn(string t, int w = 0) { var b = new Button { Text = t, FlatStyle = FlatStyle.Flat, BackColor = Color.White, ForeColor = UiStyle.GoldText, Height = 32, Margin = new Padding(2), TabStop = false, AutoSize = w == 0, Padding = new Padding(w == 0 ? 4 : 0, 0, w == 0 ? 4 : 0, 0) }; if (w > 0) b.Width = w; b.FlatAppearance.BorderColor = UiStyle.Line; return b; }

    private CallForm()
    {
        FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true; StartPosition = FormStartPosition.Manual; AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 9.5f); _who.Font = new Font("Segoe UI", 12f, FontStyle.Bold); BackColor = UiStyle.Page;
        RightToLeft = Lang.En ? RightToLeft.No : RightToLeft.Yes; _who.UseMnemonic = false;
        AccessibleName = Text = Lang.T("שיחה", "Call");
        var top = new FlowLayoutPanel { Dock = Lang.En ? DockStyle.Right : DockStyle.Left, Width = 74, FlowDirection = FlowDirection.LeftToRight, WrapContents = false };
        _close.AccessibleName = Lang.T("הסתרה. השיחה נמשכת", "Hide. The call goes on"); _small.AccessibleName = Lang.T("הקטנה או הגדלה", "Shrink or expand");
        _small.Click += (_, _) => { Mini = !Mini; _key = ""; Fit(); }; _close.Click += (_, _) => { _hidden = Id(PhoneLine.State()); Hide(); };
        top.Controls.AddRange(new Control[] { _close, _small }); _head.Controls.Add(_who); _head.Controls.Add(_state); _head.Controls.Add(top);
        Controls.Add(_head); Controls.Add(_btns);
        foreach (Control c in new Control[] { _head, _who, _state })
        {
            c.MouseDown += (_, e) => _drag = e.Location;
            c.MouseMove += (_, e) => { if (e.Button == MouseButtons.Left) Location = new Point(Location.X + e.X - _drag.X, Location.Y + e.Y - _drag.Y); };
            c.MouseUp += (_, _) => { Config.Set("phone.popup.x", Left); Config.Set("phone.popup.y", Top); Config.Save(); };
        }
        Paint += (_, e) => e.Graphics.DrawRectangle(new Pen(UiStyle.Gold), 0, 0, Width - 1, Height - 1);
        Padding = new Padding(1);
    }

    private void Fit()
    {
        _small.Text = Mini ? "▢" : "–"; _btns.Visible = !Mini; float k = DeviceDpi / 96f;
        Size = new Size((int)(330 * k), (int)((Mini ? 54 : 140) * k));
        var a = (Screen.PrimaryScreen ?? Screen.AllScreens[0]).WorkingArea;
        var p = new Point(Config.Get("phone.popup.x", a.Right - Width - 16), Config.Get("phone.popup.y", a.Bottom - Height - 16));
        // מסך שנותק: חוזרים למסך הראשי
        if (!Screen.AllScreens.Any(s => s.WorkingArea.Contains(new Rectangle(p, new Size(60, 30))))) p = new Point(a.Right - Width - 16, a.Bottom - Height - 16);
        Location = p;
    }

    private static string Id(PhoneLine.Snapshot c) => c.Number + "|" + c.Direction;
    public static void Reveal() { _hidden = ""; }

    /// <summary>נקרא כל שנייה. null = אין שיחה</summary>
    public static void Update(PhoneLine.Snapshot c, bool show)
    {
        if (c == null || c.Call.Length == 0) _hidden = "";
        if (_f == null && !show) return;
        Tray.Invoke(() =>
        {
            if (!show || _hidden == Id(c)) { if (_f is { Visible: true }) _f.Hide(); return; }
            if (_f == null || _f.IsDisposed) _f = new CallForm();
            _f.Draw(c); if (!_f.Visible) { _f.Fit(); _f.Show(); }
        });
    }

    private void Draw(PhoneLine.Snapshot c)
    {
        string name = PhoneWatch.NameOf(c.Number); bool auto = PhoneAuto.Handling;
        _who.Text = name.Length > 0 ? name : c.Number.Length > 0 ? c.Number : Lang.T("מספר חסוי", "Private number");
        _state.Text = auto ? Lang.T("״אחת שאלתי״ עונה עכשיו", "Achat Sha'alti is answering") : c.Call switch
        {
            "Incoming" => Lang.T("שיחה נכנסת", "Incoming call"), "Dialing" => Lang.T("מחייג", "Dialing"), "Held" => Lang.T("בהמתנה", "On hold"),
            _ => (c.Seconds / 60) + ":" + (c.Seconds % 60).ToString("00") + " · " + (c.OnPc ? Lang.T("הקול במחשב", "Sound on the computer") : Lang.T("הקול בטלפון", "Sound on the phone")) + (c.Muted ? " · " + Lang.T("מושתק", "Muted") : "") + (Recorder.Current.Length > 0 ? " · " + Lang.T("מקליט", "Recording") : ""),
        };
        string key = c.Call + c.Muted + c.OnPc + auto + Mini; if (key == _key) return; _key = key;
        _btns.SuspendLayout(); foreach (Control x in _btns.Controls.Cast<Control>().ToList()) x.Dispose(); _btns.Controls.Clear();
        void B(string he, string en, Action f, Color? fore = null) { var b = Btn(Lang.T(he, en)); if (fore != null) b.ForeColor = fore.Value; b.Click += (_, _) => f(); _btns.Controls.Add(b); }
        if (auto) B("לקחת את השיחה", "Take the call", PhoneAuto.Take);
        else if (c.Call == "Incoming") { B("מענה במחשב", "Answer here", () => { PhoneLine.Own(); Do("answer"); }); B("דחייה", "Decline", () => Do("end"), Color.Firebrick); }
        else
        {
            B("ניתוק", "Hang up", () => Do("end"), Color.Firebrick);
            if (c.Call is "Talking" or "Held")
            {
                B(c.Call == "Held" ? "חזרה לשיחה" : "המתנה", c.Call == "Held" ? "Resume" : "Hold", () => Do(c.Call == "Held" ? "resume held" : "park"));
                B(c.Muted ? "ביטול ההשתקה" : "השתקה", c.Muted ? "Unmute" : "Mute", () => Do(c.Muted ? "unmute" : "mute"));
                B(c.OnPc ? "קול לטלפון" : "קול למחשב", c.OnPc ? "Sound to phone" : "Sound here", () => Do(c.OnPc ? "tophone" : "topc"));
            }
        }
        B("לאברך", "Avrech", AppsApi.OpenAvrech);
        B("לאחת שאלתי", "Achat Sha'alti", () => { try { HomeFiles.Open(); } catch (Exception ex) { Config.Log("home open: " + ex.Message); } });
        _btns.ResumeLayout();
    }

    private static void Do(string cmd) => SafeTask.Run(async () =>
    {
        string r = await PhoneLine.Ask(cmd, cmd.Split(' ')[0], 15);
        if (r != "Succeeded") Tray.Notify(Program.AppName, Lang.T("הטלפון לא ביצע את הפעולה", "The phone did not do that"));
    }, "call-form");
}
