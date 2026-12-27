using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OtzariaBridge;

/// <summary>
/// הערת המחשב ממצב שינה וצלצול כשחובת לימוד לא הושלמה ("אברך"). התוסף שולח את כל הרשימה, וכל שליחה מחליפה את הקודמת:
/// חובה שהושלמה נעלמת מהרשימה, ולכן לא תצלצל. הרשימה נשמרת, וממשיכה גם אחרי הפעלה מחדש של הגשר.
/// גבול של Windows: שעון ההערה מעיר משינה וממצב שינה עמוקה. מחשב כבוי לגמרי אינו נדלק.
/// בשבת וביום טוב, ומחצות היום של הערב, אין הערה ואין צלצול (StudyApi.Quiet).
/// </summary>
public static class StudyWake
{
    public sealed record Item(DateTime At, string Text, int Seconds, int? Volume);
    private const string Key = "study.wake.json";
    public const int MaxItems = 20;
    private static readonly object Gate = new();
    private static List<Item> _items = new();
    private static IntPtr _timer = IntPtr.Zero;
    private static AutoResetEvent _changed = new(false);
    private static bool _supported = true;

    public static void Register()
    {
        Server.Route("/study/wake", Set);
        Server.Route("/study/wake/status", _ => Status());
    }

    public static void Start()
    {
        try { using var d = JsonDocument.Parse(Config.Get<string>(Key, null) ?? "[]"); lock (Gate) _items = Parse(d.RootElement, DateTime.Now, Diaspora); } catch (Exception ex) { Config.Log("wake load: " + ex.Message); }
        new Thread(Loop) { IsBackground = true, Name = "study-wake" }.Start();
    }

    private static bool Diaspora => Config.Get("kiosk.zmanimDiaspora", false);

    /// <summary>רשימה תקינה: עתידית, עד שבוע קדימה, לא בשבת ובחג, ממוינת, עד 20 פריטים</summary>
    public static List<Item> Parse(JsonElement a, DateTime now, bool diaspora)
    {
        var l = new List<Item>();
        if (a.ValueKind != JsonValueKind.Array) return l;
        foreach (var x in a.EnumerateArray())
        {
            if (x.ValueKind != JsonValueKind.Object || !DateTime.TryParse(x.Str("at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var at)) continue;
            if (at <= now || at > now.AddDays(7) || StudyApi.Quiet(at, diaspora)) continue;
            string t = new string((x.Str("text") ?? "").Where(c => !char.IsControl(c)).ToArray());
            l.Add(new Item(at, t.Length > 200 ? t[..200] : t, (int)Math.Clamp(x.Long("seconds", 20), 1, 30), x.Num("volume") is { } v ? (int)Math.Clamp(Math.Round(v), 0, 100) : null));
        }
        return l.OrderBy(i => i.At).Take(MaxItems).ToList();
    }

    private static object Set(JsonElement b)
    {
        if (!b.TryGetProperty("items", out var a) || a.ValueKind != JsonValueKind.Array) throw BridgeException.BadRequest("חסרה רשימה: items");
        var l = Parse(a, DateTime.Now, Diaspora);
        lock (Gate)
        {
            _items = l;
            Config.Set(Key, new JsonArray(l.Select(i => (JsonNode)new JsonObject { ["at"] = i.At.ToString("s"), ["text"] = i.Text, ["seconds"] = i.Seconds, ["volume"] = i.Volume }).ToArray()).ToJsonString());
            Config.Save();
        }
        _changed.Set();
        return Status();
    }

    private static object Status() { lock (Gate) return new { count = _items.Count, next = _items.Count > 0 ? _items[0].At.ToString("s") : "", supported = _supported }; }

    private static void Loop()
    {
        _timer = CreateWaitableTimerW(IntPtr.Zero, false, null);
        if (_timer == IntPtr.Zero) { Config.Log("wake: CreateWaitableTimer " + Marshal.GetLastWin32Error()); _supported = false; return; }
        var handles = new[] { _timer, _changed.SafeWaitHandle.DangerousGetHandle() };
        while (true)
        {
            try
            {
                DateTime? next; lock (Gate) next = _items.Count > 0 ? _items[0].At : null;
                if (next is { } n)
                {
                    long due = Math.Max(n.ToFileTimeUtc(), DateTime.Now.AddSeconds(1).ToFileTimeUtc());
                    if (SetWaitableTimer(_timer, ref due, 0, IntPtr.Zero, IntPtr.Zero, true)) _supported = Marshal.GetLastWin32Error() != 50; // ERROR_NOT_SUPPORTED: החומרה לא מעירה, הצלצול עדיין פועל במחשב ער
                    else Config.Log("wake: SetWaitableTimer " + Marshal.GetLastWin32Error());
                }
                else CancelWaitableTimer(_timer);
                uint r = WaitForMultipleObjects(2, handles, false, uint.MaxValue);
                if (r == uint.MaxValue) { Thread.Sleep(5000); continue; }
                if (r == 0) Fire();
            }
            catch (Exception ex) { Config.Log("wake: " + ex.Message); Thread.Sleep(5000); }
        }
    }

    private static void Fire()
    {
        Item it = null;
        lock (Gate) { var due = _items.Where(i => i.At <= DateTime.Now.AddSeconds(2)).ToList(); it = due.LastOrDefault(); _items = _items.Except(due).ToList(); }
        // מחשב שהיה כבוי בזמן שנקבע: לא מצלצלים באיחור של יותר מרבע שעה
        if (it == null || it.At < DateTime.Now.AddMinutes(-15) || StudyApi.Quiet(DateTime.Now, Diaspora)) return;
        Config.Log("wake: " + it.Text);
        SetThreadExecutionState(0x00000001 | 0x00000002); // להדליק את המסך; בלי ES_CONTINUOUS — המחשב יחזור לישון כרגיל
        Bell.Play(it.Seconds, it.Volume);
        Tray.Notify(Program.AppName, it.Text.Length > 0 ? it.Text : Lang.T("חובת הלימוד של היום לא הושלמה", "Today's study quota is not complete"));
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern IntPtr CreateWaitableTimerW(IntPtr attr, bool manual, string name);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetWaitableTimer(IntPtr h, ref long due, int period, IntPtr fn, IntPtr arg, bool resume);
    [DllImport("kernel32.dll")] private static extern bool CancelWaitableTimer(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForMultipleObjects(uint n, IntPtr[] h, bool all, uint ms);
    [DllImport("kernel32.dll")] private static extern uint SetThreadExecutionState(uint f);
}
