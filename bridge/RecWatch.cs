using System.Text;
using System.Text.Json;

namespace OtzariaBridge;

/// <summary>
/// סוף ההקלטה גם בלי "אברך" (1.0.21): שיחה שנגמרה, או אוצריא שנסגרה באמצע. ההקלטה נעצרת ונשמרת, ו"קול סופר" מקבל עצירה.
/// עד 1.0.20 העצירה הייתה תלויה בדף של התוסף, ולכן דף שנסגר השאיר הקלטה ותמלול פועלים.
/// </summary>
public static class RecWatch
{
    private static readonly object Gate = new();
    private static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(8) };
    private static bool _call, _ks; private static DateTime _seen = DateTime.MinValue; private static Thread _loop;
    public sealed record Ended(string File, string Name, int Seconds, bool Silent, string By, DateTime At);
    private static Ended _last;

    /// <summary>כל פנייה של התוסף להקלטה: סימן שהוא חי</summary>
    public static void Touch() => _seen = DateTime.UtcNow;
    public static void Begin(bool call) { lock (Gate) { _call = call; _last = null; Touch(); Run(); } }
    /// <summary>התוסף הפעיל ב"קול סופר" האזנה חיה, והיא באחריותו</summary>
    public static void Ks(bool on) { lock (Gate) { _ks = on; Touch(); if (on) Run(); } }
    public static object Last { get { lock (Gate) return _last == null ? null : new { file = _last.File, name = _last.Name, seconds = _last.Seconds, silent = _last.Silent, by = _last.By }; } }

    private static void Run() { if (_loop != null) return; _loop = new Thread(Loop) { IsBackground = true, Name = "rec-watch" }; _loop.Start(); }

    /// <summary>עצירה. אם הגשר כבר עצר בעצמו, מוחזרת אותה הקלטה, פעם אחת</summary>
    public static object Stop(string by)
    {
        string file = Recorder.Current;
        if (file.Length == 0)
        {
            Ended l; lock (Gate) { l = _last; _last = null; }
            return l == null || DateTime.UtcNow - l.At > TimeSpan.FromHours(12) ? new { stopped = false, file = "", name = "", seconds = 0, silent = false } : new { stopped = true, file = l.File, name = l.Name, seconds = l.Seconds, silent = l.Silent };
        }
        var (sec, silent) = Recorder.StopInfo(); string name = Path.GetFileName(file);
        lock (Gate) _last = by.Length > 0 ? new(file, name, sec, silent, by, DateTime.UtcNow) : null;
        return new { stopped = true, file, name, seconds = sec, silent };
    }

    private static void Loop()
    {
        int gone = 0; bool talked = false;
        while (true)
        {
            Thread.Sleep(1000);
            bool rec = Recorder.Current.Length > 0, ks, call;
            lock (Gate) { ks = _ks; call = _call; if (!rec && !ks) { _loop = null; return; } }
            try
            {
                if (rec && call)
                {
                    if (PhoneLine.State().Call.Length > 0) { talked = true; gone = 0; }
                    // כמה שניות, כדי שהתוסף יעצור קודם בעצמו
                    else if (talked && ++gone >= 6) { Stop("call_end"); Diag.Add("rec", "call_end"); Tray.Notify(Program.AppName, Lang.T("השיחה הסתיימה, וההקלטה נשמרה", "The call ended and the recording was saved"), ToolTipIcon.Info); rec = false; }
                }
                if (ks && (!rec || (DateTime.UtcNow - _seen).TotalSeconds > 90)) { KsStop().GetAwaiter().GetResult(); lock (Gate) _ks = false; Diag.Add("rec", "ks_stop"); }
            }
            catch (Exception ex) { Config.Log("rec-watch: " + ex.GetType().Name + " " + ex.Message); }
        }
    }

    /// <summary>עצירת ההאזנה החיה ב"קול סופר", באותה פקודה שהתוסף שולח</summary>
    public static async Task KsStop()
    {
        try
        {
            using var q = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1:47321/api/plugin/command") { Content = new StringContent("{\"action\":\"live-stop\"}", Encoding.UTF8, "application/json") };
            q.Headers.Add("X-HLT-Client", "otzaria-plugin");
            using var r = await Http.SendAsync(q);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { } // "קול סופר" סגורה: אין מה לעצור
    }
}
