using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OtzariaBridge;

/// <summary>
/// התוספים של חד בדרא לחלון "אחת שאלתי" (Home) ולמתקין: מאיפה מביאים את הגרסה האחרונה.
/// שני מקורות: "src" = תיקיית התוסף בענף שממנו מפרסמים לחנות (המניפסט אומר מה הגרסה), "rel" = קובץ otzplugin בשחרורי GitHub.
/// WHY: עד 1.0.16 המתקין התקין את "אברך" ו"שומר מסך" מעותק שהוטמע בבנייה, והעותק התיישן.
/// </summary>
public static class HomeCatalog
{
    public sealed record Entry(string Id, string Name, string NameEn, string Repo, string Ref, string Dir, string Asset, bool NeedsOtzaria, string About);

    public static readonly Entry[] All =
    {
        new("com.chadbedera.fileexplorer", "סייר קבצים", "File Explorer", "achat-shaalti/achat-shaalti", "main", "file-explorer", null, false, "הקבצים והתיקיות שבמחשב"),
        new("com.chadbedera.systemsettings", "הגדרות מערכת", "System Settings", "achat-shaalti/achat-shaalti", "main", "system-settings", null, false, "הגדרות המחשב, והנעילה"),
        new("com.otzaria.kollel-tracker", "אברך", "Avrech", "Hadabadra/Prayer-pointA", "כולל", "src", null, false, "שמירת סדרים, בן עליה, יעדים ותכנון לימוד"),
        new("com.hadbedara.otzaria-screensaver", "שומר מסך", "Screensaver", "achat-shaalti/achat-shaalti", "screensaver", "screensaver/src", null, false, "שומר מסך ללימוד"),
        new("com.chadbedera.siach-rina", "ברכת המזון", "Grace after Meals", "Hadabadra/Prayer-pointA", "ברכת-המזון", "src", null, false, "סדר ברכת המזון, הלכות וברכון אישי"),
        new("com.shiachrina.kivuntefila", "כיוון תפילה", "Prayer Direction", "Hadabadra/Prayer-pointA", "כיוון-תפילה", "kivun-tefila", null, false, "הכיוון לתפילה מכל מקום"),
        new("milon-klei-kodesh", "לשון הקודש", "Leshon HaKodesh", "Hadabadra/KLI-MULON", null, null, @"^milon-klei-kodesh-(\d+\.\d+\.\d+)\.otzplugin$", true, "מילון לשון הקודש"),
        new("com.chadbedera.madaeihatanach", "עינים למקרא", "Einayim LaMikra", "Hadabadra/madaei-hatanach", null, null, @"^com\.chadbedera\.madaeihatanach-(\d+\.\d+\.\d+)\.otzplugin$", true, "אישים, מקומות ומפות בתנ״ך"),
        new("reading-mode-plugin", "מצב קריאה", "Reading Mode", "Hadabadra/Reading-mode", "main", "src", null, true, "קריאה נוחה של ספר"),
        new("com.chadbedera.pdfviewer", "צופה PDF+OCR", "PDF+OCR Viewer", "Hadabadra/pdf-viewer", "main", "", null, false, "קריאת PDF, תמונות ומסמכים, עם זיהוי טקסט"),
        new("com.chadbedera.pdfocrlibrary", "ספריית PDF+OCR", "PDF+OCR Library", "Hadabadra/pdf-ocr-library", "main", "", null, false, "קריאת PDF וזיהוי טקסט"),
    };

    public static Entry Find(string id) => All.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));

    private const long Max = 120L * 1024 * 1024;
    private static readonly HttpClient Http = Make();
    private static HttpClient Make()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("achat-shaalti/" + Program.Version);
        return c;
    }

    private static string Enc(string s) => string.Join("/", s.Split('/').Select(Uri.EscapeDataString));
    internal static string ManifestUrl(Entry e) => "https://raw.githubusercontent.com/" + e.Repo + "/refs/heads/" + Enc(e.Ref) + "/" + (e.Dir.Length > 0 ? Enc(e.Dir) + "/" : "") + "manifest.json";
    internal static string ZipUrl(Entry e) => "https://codeload.github.com/" + e.Repo + "/zip/refs/heads/" + Enc(e.Ref);

    public sealed record Latest(string Version, string Url);

    /// <summary>הקובץ עם הגרסה הגבוהה ביותר מתוך תשובת השחרורים של GitHub (פונקציה טהורה, לבדיקות)</summary>
    internal static Latest PickAsset(string releasesJson, string pattern)
    {
        Latest best = null; Version bv = null;
        using var d = JsonDocument.Parse(releasesJson);
        foreach (var r in d.RootElement.EnumerateArray())
        {
            if (r.TryGetProperty("draft", out var dr) && dr.GetBoolean() || r.TryGetProperty("prerelease", out var pr) && pr.GetBoolean()) continue;
            foreach (var a in r.GetProperty("assets").EnumerateArray())
            {
                var m = Regex.Match(a.GetProperty("name").GetString() ?? "", pattern);
                if (!m.Success || !Version.TryParse(m.Groups[1].Value, out var v) || bv != null && v <= bv) continue;
                bv = v; best = new Latest(m.Groups[1].Value, a.GetProperty("browser_download_url").GetString());
            }
        }
        return best;
    }

    public static async Task<Latest> CheckAsync(Entry e, CancellationToken ct = default)
    {
        if (e.Asset != null) return PickAsset(await Http.GetStringAsync("https://api.github.com/repos/" + e.Repo + "/releases?per_page=60", ct), e.Asset);
        using var d = JsonDocument.Parse(await Http.GetStringAsync(ManifestUrl(e), ct));
        return new Latest(d.RootElement.GetProperty("version").GetString(), ZipUrl(e));
    }

    /// <summary>מוריד את הגרסה האחרונה לקובץ otzplugin. מחזיר את הגרסה</summary>
    public static async Task<string> DownloadAsync(Entry e, string dest, CancellationToken ct = default)
    {
        var l = await CheckAsync(e, ct) ?? throw new InvalidOperationException("לא נמצאה גרסה של " + e.Name);
        string tmp = dest + ".part";
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        try
        {
            using (var res = await Http.GetAsync(l.Url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                res.EnsureSuccessStatusCode();
                if (res.Content.Headers.ContentLength > Max) throw new InvalidOperationException("הקובץ גדול מדי");
                using var s = await res.Content.ReadAsStreamAsync(ct);
                using var f = File.Create(tmp);
                var buf = new byte[81920]; long sum = 0; int n;
                while ((n = await s.ReadAsync(buf, ct)) > 0) { if ((sum += n) > Max) throw new InvalidOperationException("הקובץ גדול מדי"); await f.WriteAsync(buf.AsMemory(0, n), ct); }
            }
            if (e.Asset == null) { string p2 = tmp + "2"; Repack(tmp, e.Dir, p2); File.Move(p2, tmp, true); }
            var m = HomePackage.Read(tmp); // אימות: מניפסט תקין לפני שמחליפים קובץ קיים
            File.Move(tmp, dest, true);
            return m.Version;
        }
        finally { try { File.Delete(tmp); } catch { } }
    }

    /// <summary>מארכיון של ענף ב-GitHub (תיקיית שורש אחת) לקובץ תוסף: רק תיקיית התוסף, והמניפסט בשורש</summary>
    internal static void Repack(string branchZip, string dir, string dest)
    {
        using var src = ZipFile.OpenRead(branchZip);
        string root = src.Entries.FirstOrDefault()?.FullName.Split('/')[0] + "/" + (string.IsNullOrEmpty(dir) ? "" : dir.Trim('/') + "/");
        using var dst = ZipFile.Open(dest, ZipArchiveMode.Create);
        foreach (var x in src.Entries)
        {
            if (!x.FullName.StartsWith(root, StringComparison.Ordinal) || x.FullName.EndsWith("/")) continue;
            string n = x.FullName[root.Length..];
            if (n.Length == 0 || n.StartsWith(".git") || dir == "" && n.StartsWith("screenshots/")) continue;
            using var i = x.Open(); using var o = dst.CreateEntry(n, CompressionLevel.Optimal).Open();
            i.CopyTo(o);
        }
    }
}

/// <summary>קובץ תוסף (zip): קריאת המניפסט ופריסה בטוחה לתיקייה</summary>
public static class HomePackage
{
    public sealed record Manifest(string Id, string Name, string Version, string Description, string Author, string Entry, string Icon, string[] Permissions, string[] Hosts, JsonElement Raw);

    private static readonly Regex IdRx = new(@"^[A-Za-z0-9][A-Za-z0-9._-]{1,79}$");

    public static Manifest Read(string zip)
    {
        using var z = ZipFile.OpenRead(zip);
        var e = z.GetEntry("manifest.json") ?? throw new InvalidDataException("זה אינו קובץ תוסף: אין בו manifest.json");
        if (e.Length > 1024 * 1024) throw new InvalidDataException("המניפסט גדול מדי");
        using var r = new StreamReader(e.Open());
        return Parse(r.ReadToEnd());
    }

    public static Manifest Parse(string json)
    {
        using var d = JsonDocument.Parse(json.TrimStart('\uFEFF'));
        var j = d.RootElement.Clone();
        string S(string k) => j.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : "";
        string[] L(JsonElement o, string k) => o.ValueKind == JsonValueKind.Object && o.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()).ToArray() : Array.Empty<string>();
        string id = S("id"), entry = S("entrypoint");
        if (!IdRx.IsMatch(id) || id.Contains("..")) throw new InvalidDataException("מזהה התוסף אינו תקין");
        if (entry.Length == 0) entry = "index.html";
        if (!SafeName(entry)) throw new InvalidDataException("קובץ הפתיחה של התוסף אינו תקין");
        j.TryGetProperty("network", out var net);
        return new Manifest(id, S("name"), S("version"), S("description"), S("author"), entry, S("icon"), L(j, "permissions"), L(net, "allowlist"), j);
    }

    /// <summary>נתיב יחסי בתוך התוסף, בלי יציאה מהתיקייה (zip slip)</summary>
    internal static bool SafeName(string n) =>
        !string.IsNullOrEmpty(n) && !n.Contains(':') && !n.StartsWith('/') && !n.StartsWith('\\') && n.Split('/', '\\').All(p => p != ".." && p != ".") && n.All(c => c >= ' ');

    public static Manifest Extract(string zip, string root)
    {
        var m = Read(zip);
        string dir = Path.Combine(root, m.Id), tmp = dir + ".new";
        if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        Directory.CreateDirectory(tmp);
        string full = Path.GetFullPath(tmp) + Path.DirectorySeparatorChar;
        using (var z = ZipFile.OpenRead(zip))
        {
            long sum = 0; int count = 0;
            foreach (var e in z.Entries)
            {
                if (e.FullName.EndsWith("/")) continue;
                if (++count > 20000 || (sum += e.Length) > 800L * 1024 * 1024) throw new InvalidDataException("התוסף גדול מדי");
                if (!SafeName(e.FullName)) throw new InvalidDataException("שם קובץ לא תקין בתוך התוסף");
                string p = Path.GetFullPath(Path.Combine(tmp, e.FullName));
                if (!p.StartsWith(full, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("שם קובץ לא תקין בתוך התוסף");
                Directory.CreateDirectory(Path.GetDirectoryName(p)!);
                e.ExtractToFile(p, true);
            }
        }
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.Move(tmp, dir);
        return m;
    }
}
