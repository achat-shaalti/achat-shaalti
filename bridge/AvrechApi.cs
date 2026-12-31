using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OtzariaBridge;

/// <summary>
/// פעולות לתוסף "אברך" 0.22.0 שאוצריא אינה מאפשרת לתוסף:
/// פתיחת מסך של אוצריא, זמני תפילות של בתי כנסת, העברת הטלפון לשקט או לרטט, והתקנת הכפתור "אברך" בוורד.
/// החוזה: docs/BRIDGE_API.md
/// </summary>
public static class AvrechApi
{
    private static DateTime _nextDialogAt = DateTime.MinValue;

    public static void Register()
    {
        Server.Route("/app/otzaria", OpenOtzaria);
        Server.Route("/web/minyan", Minyan);
        Server.Route("/phone/profile", Profile);
        Server.Route("/word/status", _ => new { word = WordInstalled(), installed = File.Exists(WordFile) });
        Server.Route("/word/install", InstallWord);
        Server.Route("/word/remove", _ => { try { File.Delete(WordFile); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new BridgeException("word_open", "וורד פתוח ומחזיק את הקובץ. סוגרים את וורד ומנסים שוב", 409); } return new { installed = false }; });
    }

    private static void NotLocked() { if (Kiosk.IsActive) throw new BridgeException("locked", "המחשב נעול על אוצריא. הפעולה אינה זמינה בזמן נעילה", 423); }

    // ------------------------------------------------------------ מסך של אוצריא
    private static readonly Regex Screen = new(@"^open/(calendar|gematria|notes|shamor_zachor|measurements|aramaic_dictionary|acronyms_dictionary|biographies|tikkun_korim|library|search|detection|history|bookmarks|tools|daily_page|reports|report|settings(/(design|text|library|tools|shortcuts|system|about))?)(\?q=[^&#\s]{1,600})?\z");

    /// <summary>רק מסכים מרשימה סגורה: לא התקנת תוסף ולא קישור אחר</summary>
    public static string OtzariaUri(string path) => path != null && Screen.IsMatch(path) ? "otzaria://" + path : null;

    private static object OpenOtzaria(JsonElement b)
    {
        string u = OtzariaUri(b.Req("path")) ?? throw BridgeException.BadRequest("מסך לא מוכר");
        try { Process.Start(new ProcessStartInfo(u) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) { Config.Log("otzaria screen: " + ex.GetType().Name); throw new BridgeException("open_failed", "אוצריא לא נפתחה", 409); }
        return new { opened = true };
    }

    // ------------------------------------------------------------ זמני תפילות: פרויקט זמני תפילות הארצי של נדרים פלוס
    // הכתובות ומבנה התשובות לפי MapsOffline מאת יוסי מחשבים (src-tauri/src/data/minyanim.rs). הקוד כאן נכתב מחדש
    private const string MinyanUrl = "https://www.matara.pro/nedarimplus/Zmanim/Manage.aspx";
    private static readonly HttpClient Http = new(new HttpClientHandler { AutomaticDecompression = System.Net.DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(12) };

    public sealed record Near(string Id, string Name, string Address, double Km, string Prayer, string Time, string Hall);
    public sealed record Row(string Prayer, string Time, string Days, string Hall, string Note);

    private static async Task<object> Minyan(JsonElement b)
    {
        string id = b.Str("id", "");
        if (id.Length > 0)
        {
            if (!Regex.IsMatch(id, @"^\d{1,12}$")) throw BridgeException.BadRequest("מזהה בית הכנסת אינו תקין");
            string t = await Fetch("Action=GetMosadMinyan&MosadId=" + id);
            var (rows, msg) = ParseTable(t);
            return new { source = "נדרים פלוס – פרויקט זמני תפילות הארצי", message = msg, minyanim = rows.Select(r => new { prayer = r.Prayer, time = r.Time, days = r.Days, hall = r.Hall, note = r.Note }) };
        }
        double lat = Num(b, "lat"), lng = Num(b, "lng"), km = Math.Clamp(Num(b, "km", 1), 0.1, 10);
        if (lat is < 29 or > 33.6 || lng is < 34 or > 36) throw new BridgeException("not_israel", "זמני התפילות קיימים רק למקומות בארץ ישראל");
        string n = await Fetch(FormattableString.Invariant($"Action=GetNearestMinyan&lat={lat:0.######}&lng={lng:0.######}&radius={km:0.###}"));
        return new { source = "נדרים פלוס – פרויקט זמני תפילות הארצי", minyanim = ParseNear(n, lat, lng).Take(600).Select(r => new { id = r.Id, name = r.Name, address = r.Address, km = r.Km, prayer = r.Prayer, time = r.Time, hall = r.Hall }) };
    }

    private static double Num(JsonElement b, string n, double? d = null)
    {
        if (b.ValueKind == JsonValueKind.Object && b.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double x) && double.IsFinite(x)) return x;
        return d ?? throw BridgeException.BadRequest("חסר " + n);
    }

    private static async Task<string> Fetch(string query)
    {
        try
        {
            using var r = await Http.GetAsync(MinyanUrl + "?" + query);
            if (!r.IsSuccessStatusCode) throw new BridgeException("blocked", "האתר של נדרים פלוס החזיר שגיאה " + (int)r.StatusCode + ". במחשב עם סינון ייתכן שהוא חסום", 502);
            string s = await r.Content.ReadAsStringAsync();
            if (s.Length > 8_000_000) throw new BridgeException("too_large", "התשובה גדולה מדי", 502);
            return s;
        }
        catch (TaskCanceledException) { throw new BridgeException("timeout", "האתר של נדרים פלוס לא ענה בזמן", 504); }
        catch (HttpRequestException ex) { Config.Log("minyan: " + ex.HttpRequestError); throw new BridgeException("network", "אין חיבור לאתר של נדרים פלוס", 502); }
    }

    /// <summary>שורות התשובה, או ריק: כשאין נתונים האתר מחזיר טקסט שאינו JSON</summary>
    private static List<JsonElement> Data(string body, out string message)
    {
        message = "";
        body = (body ?? "").TrimStart('\ufeff', ' ', '\r', '\n', '\t');
        if (!body.StartsWith('{')) return new();
        try
        {
            using var d = JsonDocument.Parse(body);
            message = S(d.RootElement, "Message");
            return d.RootElement.TryGetProperty("data", out var a) && a.ValueKind == JsonValueKind.Array ? a.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object).Select(x => x.Clone()).ToList() : new();
        }
        catch (JsonException) { return new(); }
    }

    private static string S(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? Regex.Replace(v.GetString().Replace("\u200f", "").Replace("\u200e", ""), @"\s+", " ").Trim() : "";
    private static string Time(string s) { var m = Regex.Match(s, @"^(\d{1,2})[:.](\d{2})$"); return m.Success && int.Parse(m.Groups[1].Value) <= 24 && int.Parse(m.Groups[2].Value) < 60 ? (int.Parse(m.Groups[1].Value) % 24).ToString("00") + ":" + m.Groups[2].Value : null; }
    // סימונים פנימיים שהאתר מוסיף לסוף השם
    private static string Name(string s) => Regex.Replace(s, @"(\s*-\s*(נ\. ?פ|נפ|מ\.ש\.ג\.ב|מ\.ה|א\.ח|אח לאח))+$", "").Trim(' ', '-');

    public static List<Near> ParseNear(string body, double lat, double lng)
    {
        var o = new List<Near>();
        foreach (var e in Data(body, out _))
        {
            string id = S(e, "M"), t = Time(S(e, "H")), p = S(e, "T"); var w = S(e, "W").Split('*');
            if (id.Length == 0 || t == null || p.Length == 0 || w.Length != 2 || !double.TryParse(w[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double a) || !double.TryParse(w[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double g)) continue;
            o.Add(new(id, Name(S(e, "L")), S(e, "A"), Math.Round(Dist(lat, lng, a, g), 2), p, t, S(e, "C")));
        }
        return o.OrderBy(x => x.Km).ThenBy(x => x.Time).ToList();
    }

    public static (List<Row> Rows, string Message) ParseTable(string body)
    {
        var o = new List<Row>();
        foreach (var e in Data(body, out _))
        {
            string t = Time(S(e, "H")), p = S(e, "T"), d = string.Concat("אבגדהוש".Where(c => S(e, "D").Contains(c)));
            if (t != null && p.Length > 0 && d.Length > 0) o.Add(new(p, t, d, S(e, "L"), S(e, "C")));
        }
        Data(body, out string m);
        return (o.OrderBy(x => x.Time).ToList(), m);
    }

    private static double Dist(double a1, double o1, double a2, double o2)
    {
        double r = Math.PI / 180, x = (o2 - o1) * r * Math.Cos((a1 + a2) / 2 * r), y = (a2 - a1) * r;
        return Math.Sqrt(x * x + y * y) * 6371;
    }

    // ------------------------------------------------------------ הטלפון: שקט, רטט או רגיל
    // Bluetooth אינו כולל פקודה כזאת בתקן השיחות. מנסים שתי דרכים, ואומרים בדיוק מה הצליח:
    //   1. פקודת AT+CALM (3GPP 27.007) בערוץ הנתונים של הטלפון: נתמכת בחלק מהטלפונים הפשוטים.
    //   2. ADB, בטלפון אנדרואיד מחובר עם "ניפוי באגים" מאושר.
    private static readonly Guid Dun = new("00001103-0000-1000-8000-00805f9b34fb"), Spp = new("00001101-0000-1000-8000-00805f9b34fb");

    public static string[] AtFor(string mode) => mode switch { "silent" => new[] { "AT+CVIB=0", "AT+CALM=1" }, "vibrate" => new[] { "AT+CVIB=1", "AT+CALM=1" }, "normal" => new[] { "AT+CALM=0" }, _ => null };

    private static async Task<object> Profile(JsonElement b)
    {
        string mode = b.Req("mode"), id = b.Str("id", ""); var at = AtFor(mode) ?? throw BridgeException.BadRequest("מצב לא מוכר");
        if (await By(mode, id, at) is string by) return new { done = true, by };
        throw new BridgeException("not_supported", "הטלפון הזה אינו מאפשר למחשב להעביר אותו לשקט", 409);
    }

    /// <summary>לפי הלו"ז, גם כשאוצריא סגורה (PhoneWatch)</summary>
    internal static async Task<bool> TryProfile(string mode, string id) => AtFor(mode) is { } at && await By(mode, id ?? "", at) != null;

    private static async Task<string> By(string mode, string id, string[] at)
    {
        if (Adb() is string adb && await ByAdb(adb, mode)) return "adb";
        if (id.Length == 12 && ulong.TryParse(id, NumberStyles.HexNumber, null, out ulong addr))
            foreach (var g in new[] { Dun, Spp })
                if (await Task.Run(() => ByAt(addr, g, at))) return "bluetooth";
        return null;
    }

    private static bool ByAt(ulong addr, Guid service, string[] cmds)
    {
        try
        {
            using var s = new Socket(BtEndPoint.Family, SocketType.Stream, (ProtocolType)3) { ReceiveTimeout = 4000, SendTimeout = 4000 };
            var c = s.BeginConnect(new BtEndPoint(addr, service), null, null);
            if (!c.AsyncWaitHandle.WaitOne(9000)) return false;
            s.EndConnect(c);
            if (!Say(s, "AT")) return false;
            bool last = false;
            foreach (string x in cmds) last = Say(s, x);
            return last;
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException) { Config.Log("phone profile: " + (ex as SocketException)?.SocketErrorCode); return false; }
    }

    private static bool Say(Socket s, string cmd)
    {
        s.Send(Encoding.ASCII.GetBytes(cmd + "\r"));
        var sb = new StringBuilder(); var buf = new byte[256]; var t = Stopwatch.StartNew();
        while (t.ElapsedMilliseconds < 4000 && sb.Length < 2000)
        {
            int n = s.Receive(buf); if (n <= 0) return false;
            sb.Append(Encoding.ASCII.GetString(buf, 0, n));
            if (Regex.IsMatch(sb.ToString(), @"(^|[\r\n])OK[\r\n]")) return true;
            if (sb.ToString().Contains("ERROR")) return false;
        }
        return false;
    }

    // רק מהמקום שבו ההתקנה הרשמית שמה אותו, ולא מ-PATH
    private static string Adb()
    {
        string f = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk", "platform-tools", "adb.exe");
        return File.Exists(f) ? f : null;
    }

    private static async Task<bool> ByAdb(string adb, string mode)
    {
        var (_, list) = await Run(adb, "devices");
        if (list.Split('\n').Count(l => Regex.IsMatch(l, @"\tdevice\s*$")) != 1) return false;
        string want = mode == "normal" ? "NORMAL" : mode == "vibrate" ? "VIBRATE" : "SILENT";
        var (code, o) = await Run(adb, "shell", "cmd", "audio", "set-ringer-mode", want);
        return code == 0 && !Regex.IsMatch(o, "unknown|error|exception|usage|can't find", RegexOptions.IgnoreCase);
    }

    private static async Task<(int, string)> Run(string exe, params string[] args)
    {
        var si = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in args) si.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(si); var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
            using var ct = new CancellationTokenSource(8000);
            try { await p.WaitForExitAsync(ct.Token); } catch (OperationCanceledException) { p.Kill(); return (-1, ""); }
            return (p.ExitCode, await o + await e);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return (-1, ""); }
    }

    // ------------------------------------------------------------ הכפתור "אברך" בוורד
    // תבנית שמוטמעת בגשר, בתיקיית ההפעלה של וורד. הגשר אינו מקבל קובץ מהתוסף, ואינו משנה את הגדרות האבטחה של וורד
    private static string WordFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Microsoft", "Word", "STARTUP", "avrech.dotm");
    private static bool WordInstalled() { try { using var k = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey("Word.Application"); return k != null; } catch { return false; } }

    private static async Task<object> InstallWord(JsonElement _)
    {
        NotLocked();
        if (!WordInstalled()) throw new BridgeException("no_word", "וורד אינו מותקן במחשב הזה", 409);
        if (DateTime.UtcNow < _nextDialogAt) throw new BridgeException("too_many", "בקשות תכופות מדי. נסו שוב בעוד רגע", 429);
        _nextDialogAt = DateTime.UtcNow.AddSeconds(5);
        bool ok = await PairDialog.AskAsync("אברך", false, Lang.T("כפתור ״אברך״ בוורד", "An \"Avrech\" button in Word"),
            Lang.T("התוסף \"אברך\" מבקש להוסיף לוורד כפתור שפותח אותו, בלשונית \"בית\".\n\nנוסף קובץ אחד לתיקיית ההפעלה של וורד. אפשר להסיר אותו בכל עת.", "The \"Avrech\" plugin asks to add a button to Word's Home tab that opens it.\n\nOne file is added to Word's startup folder. You can remove it at any time."));
        if (!ok) throw BridgeException.Forbidden("הבקשה נדחתה במחשב");
        using var r = typeof(AvrechApi).Assembly.GetManifestResourceStream("avrech.dotm") ?? throw new BridgeException("missing", "הקובץ חסר בהתקנה הזאת", 500);
        try { Directory.CreateDirectory(Path.GetDirectoryName(WordFile)); using var f = File.Create(WordFile); await r.CopyToAsync(f); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new BridgeException("word_open", "הקובץ לא נשמר. סוגרים את וורד ומנסים שוב", 409); }
        return new { installed = true, restart = Process.GetProcessesByName("WINWORD").Length > 0 };
    }
}
