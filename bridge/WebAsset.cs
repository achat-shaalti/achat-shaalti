using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OtzariaBridge;

/// <summary>
/// הקישור הישיר לקובץ ההתקנה האחרון של תוכנה שעובדת עם "אברך" (1.0.21), כדי שלחיצה אחת תוריד את הקובץ ולא תפתח דף.
/// רשימה סגורה: התוסף שולח מזהה, ומקבל כתובת של אותו ריפו בלבד. הגשר אינו מוריד ואינו מריץ: ההורדה בדפדפן.
/// </summary>
public static class WebAsset
{
    public static readonly Dictionary<string, (string Repo, string Name)> Known = new()
    {
        ["achat"] = ("achat-shaalti/achat-shaalti", @"^OtzariaBridge-Setup-[\d.]+\.exe$"),
        ["kolscribe"] = ("CESHLOMO/live-transcribe", @"^KolScribe-Setup\.exe$"),
        ["chavruta"] = ("yeuda-zaksh/chavruta", @"(?i)\.(exe|msi)$"),
        ["phonepc"] = ("Xnet2/kosher-phone-pc", @"^KosherPhonePC\.exe$"),
        ["phonepc10"] = ("Xnet2/kosher-phone-pc-win10", @"(?i)\.(exe|msi|zip)$"),
        ["maps"] = ("yossi8765/MapsOffline", @"(?i)_x64-setup\.exe$"),
    };
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(12) };
    private static readonly Dictionary<string, (object Data, DateTime At)> Cache = new();

    /// <summary>קבצים בכתובת קבועה: נתוני זמני התפילות, והתוסף עצמו מהחנות</summary>
    public static readonly Dictionary<string, (string Url, string Name)> Fixed = new()
    {
        ["minyanim"] = ("https://github.com/yossi8765/MapsOffline/releases/download/data-latest/minyanim.mapsdata", "minyanim.mapsdata"),
        ["avrech"] = ("https://otzaria.org/api/plugins/6b2a1d67e9e3c241d56ad703/download", "אברך.otzplugin"),
        ["katvan"] = ("https://otzaria.org/api/plugins/6b21891582d3c9caf0e4162f/download", "כתבן.otzplugin"),
        ["lishkod"] = ("https://otzaria.org/api/plugins/6acd7058b9775d9e1a5ce96d/download", "לשקוד.otzplugin"),
    };

    public static void Register() { Server.Route("/web/asset", Get); Server.Route("/web/download", Download); }

    // ---------- הורדה לתיקיית ההורדות, בלי דפדפן (1.0.22) ----------

    private const long MaxBytes = 1_500_000_000; private const int MaxInline = 12_000_000;
    private static readonly HttpClient Big = new() { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly SemaphoreSlim OneDownload = new(1, 1);

    /// <summary>שרתים שאליהם מותר להפנות באמצע ההורדה</summary>
    public static bool AllowedHost(Uri u) => u is { Scheme: "https", IsDefaultPort: true } && (u.Host is "github.com" or "otzaria.org" || u.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase) || u.Host.EndsWith(".otzaria.org", StringComparison.OrdinalIgnoreCase));

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid id, uint flags, IntPtr token, out IntPtr path);
    public static string DownloadsFolder()
    {
        IntPtr p = IntPtr.Zero;
        try { if (SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, IntPtr.Zero, out p) == 0) return System.Runtime.InteropServices.Marshal.PtrToStringUni(p); }
        finally { System.Runtime.InteropServices.Marshal.FreeCoTaskMem(p); }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }
    /// <summary>
    /// תוסף כלשהו מהחנות של אוצריא ("store:" ומזהה), או קובץ של שחרור "אברך" ("avrech-gh:" ותגית/קובץ). הכתובת נבנית כאן, ולא מתקבלת מהתוסף
    /// </summary>
    public static (string Url, string Name)? Direct(string id, string name)
    {
        var m = Regex.Match(id, @"^store:([0-9a-f]{24})\z");
        if (m.Success)
        {
            string n = new string((name ?? "").Where(c => !char.IsControl(c) && !Path.GetInvalidFileNameChars().Contains(c)).Take(60).ToArray()).Trim(' ', '.');
            return ("https://otzaria.org/api/plugins/" + m.Groups[1].Value + "/download", (n.Length > 0 ? n : "plugin-" + m.Groups[1].Value[..8]) + ".otzplugin");
        }
        m = Regex.Match(id, @"^avrech-gh:(kollel-latest|kollel-v\d{1,3}\.\d{1,4}\.\d{1,4})/(kollel(?:-standalone)?(?:-\d{1,3}\.\d{1,4}\.\d{1,4})?\.(?:otzplugin|html))\z");
        return m.Success ? ("https://github.com/Hadabadra/Prayer-pointA/releases/download/" + m.Groups[1].Value + "/" + m.Groups[2].Value, m.Groups[2].Value) : null;
    }

    /// <summary>שם שעוד לא תפוס: "קובץ (2).exe"</summary>
    public static string FreeName(string folder, string name)
    {
        string f = Path.Combine(folder, name); for (int i = 2; File.Exists(f); i++) f = Path.Combine(folder, Path.GetFileNameWithoutExtension(name) + " (" + i + ")" + Path.GetExtension(name)); return f;
    }

    /// <summary>
    /// מוריד קובץ מהרשימה הסגורה לתיקיית ההורדות. לא פותח ולא מריץ אותו, ומשאיר עליו את הסימון של Windows שהוא מהאינטרנט.
    /// הורדה ארוכה ממשיכה ברקע (running), ובסופה מופיעה הודעה. inline: מוחזר גם התוכן, לקובץ נתונים קטן שהתוסף קורא
    /// </summary>
    private static async Task<object> Download(JsonElement b)
    {
        if (Kiosk.IsActive) throw new BridgeException("locked", "המחשב נעול. הפעולה אינה זמינה בזמן נעילה", 423);
        string id = b.Req("id"), url, name;
        if (Fixed.TryGetValue(id, out var x)) (url, name) = x;
        else if (Direct(id, b.Str("name")) is { } y) (url, name) = y;
        else { var a = JsonSerializer.SerializeToElement(await Get(b)); url = a.Str("url"); name = string.Concat((a.Str("name") ?? "").Split(Path.GetInvalidFileNameChars())); }
        if (!await OneDownload.WaitAsync(0)) throw new BridgeException("busy", "הורדה אחרת עוד לא הסתיימה", 409);
        var job = Task.Run(async () => { try { return await Fetch(url, name); } finally { OneDownload.Release(); } });
        if (await Task.WhenAny(job, Task.Delay(TimeSpan.FromSeconds(90))) != job)
        {
            _ = job.ContinueWith(t => Tray.Notify(Program.AppName, t.IsCompletedSuccessfully ? Lang.T("הקובץ ירד לתיקיית ההורדות: ", "Downloaded: ") + Path.GetFileName(t.Result) : Lang.T("ההורדה לא הושלמה: ", "The download failed: ") + name, ToolTipIcon.Info), TaskScheduler.Default);
            return new { running = true, name };
        }
        string file = await job; long size = new FileInfo(file).Length;
        return new { running = false, name = Path.GetFileName(file), size, data = b.Bool("inline") && Fixed.ContainsKey(id) && size <= MaxInline ? Convert.ToBase64String(await File.ReadAllBytesAsync(file)) : "" };
    }

    private static async Task<string> Fetch(string url, string name)
    {
        string folder = DownloadsFolder(), tmp = Path.Combine(folder, name + "." + Guid.NewGuid().ToString("N")[..6] + ".part");
        try
        {
            Directory.CreateDirectory(folder);
            using var q = new HttpRequestMessage(HttpMethod.Get, url); q.Headers.UserAgent.Add(new ProductInfoHeaderValue("achat-shaalti", Program.Version));
            using var head = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            using var r = await Big.SendAsync(q, HttpCompletionOption.ResponseHeadersRead, head.Token);
            if (!AllowedHost(r.RequestMessage?.RequestUri)) throw new BridgeException("blocked", "הקישור הפנה לאתר אחר, ולכן ההורדה נעצרה", 502);
            if (!r.IsSuccessStatusCode) throw new BridgeException("blocked", "האתר לא מסר את הקובץ (" + (int)r.StatusCode + "). במחשב עם סינון ייתכן שהוא חסום", 502);
            // דף חסימה של סינון במקום הקובץ
            if (r.Content.Headers.ContentType?.MediaType == "text/html") throw new BridgeException("blocked", "במקום הקובץ התקבל דף אינטרנט. ייתכן שהאתר חסום במחשב הזה", 502);
            await using (var src = await r.Content.ReadAsStreamAsync()) await using (var dst = File.Create(tmp))
            {
                var buf = new byte[81920]; long total = 0;
                while (true)
                {
                    using var idle = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                    int n = await src.ReadAsync(buf, idle.Token); if (n == 0) break; if ((total += n) > MaxBytes) throw new BridgeException("too_big", "הקובץ גדול מדי", 502);
                    await dst.WriteAsync(buf.AsMemory(0, n));
                }
                if (total == 0 || r.Content.Headers.ContentLength is long want && want != total) throw new IOException("short");
            }
            string f = FreeName(folder, name); File.Move(tmp, f);
            try { File.WriteAllText(f + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=" + url + "\r\n"); } catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException) { }
            return f;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or UnauthorizedAccessException) { Config.Log("download: " + ex.GetType().Name); throw new BridgeException("network", "ההורדה לא הושלמה. בודקים את החיבור לאינטרנט ומנסים שוב", 502); }
        finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { } }
    }

    /// <summary>הקובץ מתוך תשובת GitHub: הראשון ששמו מתאים, ורק בכתובת ההורדה של אותו ריפו</summary>
    public static (string Url, string Name, long Size, string Tag)? Pick(JsonElement release, string repo, string pattern)
    {
        if (release.ValueKind != JsonValueKind.Object || !release.TryGetProperty("assets", out var a) || a.ValueKind != JsonValueKind.Array) return null;
        foreach (var x in a.EnumerateArray())
        {
            string n = x.Str("name", "") ?? "", u = x.Str("browser_download_url", "") ?? "";
            if (Regex.IsMatch(n, pattern) && u.StartsWith("https://github.com/" + repo + "/releases/download/", StringComparison.OrdinalIgnoreCase)) return (u, n, x.Long("size", 0), release.Str("tag_name", "") ?? "");
        }
        return null;
    }

    private static async Task<object> Get(JsonElement b)
    {
        string id = b.Req("id"); if (!Known.TryGetValue(id, out var k)) throw BridgeException.BadRequest("תוכנה לא מוכרת");
        lock (Cache) if (Cache.TryGetValue(id, out var c) && DateTime.UtcNow - c.At < TimeSpan.FromHours(1)) return c.Data;
        JsonDocument d;
        try
        {
            using var q = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/" + k.Repo + "/releases/latest");
            q.Headers.UserAgent.Add(new ProductInfoHeaderValue("achat-shaalti", Program.Version)); q.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            using var r = await Http.SendAsync(q);
            if (!r.IsSuccessStatusCode) throw new BridgeException("blocked", "GitHub לא ענה כרגיל (" + (int)r.StatusCode + "). במחשב עם סינון ייתכן שהוא חסום", 502);
            d = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException) { throw new BridgeException("network", "אין חיבור ל־GitHub", 502); }
        using (d)
        {
            var p = Pick(d.RootElement, k.Repo, k.Name) ?? throw new BridgeException("no_file", "לא נמצא קובץ בגרסה האחרונה", 502);
            object o = new { url = p.Url, name = p.Name, size = p.Size, tag = p.Tag };
            lock (Cache) Cache[id] = (o, DateTime.UtcNow);
            return o;
        }
    }
}
