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
    /// <summary>שם, הקשר (״חברותא, סדר ב׳״), וההערה מהשיחה הקודמת. השניים האחרונים רשות</summary>
    public sealed record Person(string Name, string Sub = "", string Note = "");
    private static Dictionary<string, Person> _names = new();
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
        var d = Names(b);
        lock (Gate) _names = d;
        try
        {
            if (d.Count == 0) { File.Delete(NamesFile); return; }
            File.WriteAllBytes(NamesFile + ".tmp", ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(d), null, DataProtectionScope.CurrentUser)); File.Move(NamesFile + ".tmp", NamesFile, true);
        }
        catch (Exception ex) when (ex is IOException or CryptographicException or UnauthorizedAccessException) { Config.Log("phone names: " + ex.GetType().Name); }
    }
    /// <summary>[[שם, מספר, הקשר?, הערה?]]</summary>
    public static Dictionary<string, Person> Names(JsonElement b)
    {
        var d = new Dictionary<string, Person>();
        if (b.TryGetProperty("list", out var a) && a.ValueKind == JsonValueKind.Array)
            foreach (var x in a.EnumerateArray().Take(20000))
                if (x.ValueKind == JsonValueKind.Array && x.GetArrayLength() is >= 2 and <= 4 && x.EnumerateArray().All(v => v.ValueKind == JsonValueKind.String) && Num(x[1].GetString()) is { Length: > 2 } n)
                {
                    string T(int i, int max) => x.GetArrayLength() > i ? new string(x[i].GetString().Where(c => !char.IsControl(c)).Take(max).ToArray()) : "";
                    d.TryAdd(n, new(T(0, 80), T(2, 80), T(3, 160)));
                }
        return d;
    }
    public static Person Who(string number) { lock (Gate) return _names.TryGetValue(Num(number), out var n) ? n : new(""); }
    internal static long[][] QuietHours { get { lock (Gate) return _s.Quiet; } }
    internal static bool InQuiet() => In(QuietHours, DateTime.UtcNow);

    public static void Start()
    {
        try { lock (Gate) _s = JsonSerializer.Deserialize<Settings>(Config.Get(KSet, "")) ?? _s; } catch (Exception ex) when (ex is JsonException or NotSupportedException) { }
        try { if (File.Exists(NamesFile)) lock (Gate) _names = JsonSerializer.Deserialize<Dictionary<string, Person>>(ProtectedData.Unprotect(File.ReadAllBytes(NamesFile), null, DataProtectionScope.CurrentUser)) ?? new(); }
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
        if (n % 20 == 0) { PhoneInbox.Remind((long)(DateTime.UtcNow - DateTime.UnixEpoch).TotalMinutes); await Profile(s); }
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
