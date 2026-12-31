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
        ["phonepc"] = ("Xnet2/kosher-phone-pc", @"(?i)\.(exe|msi|zip)$"),
        ["phonepc10"] = ("Xnet2/kosher-phone-pc-win10", @"(?i)\.(exe|msi|zip)$"),
        ["maps"] = ("yossi8765/MapsOffline", @"(?i)(setup|\.msi$).*|.*_x64.*\.exe$"),
    };
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(12) };
    private static readonly Dictionary<string, (object Data, DateTime At)> Cache = new();

    public static void Register() => Server.Route("/web/asset", Get);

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
