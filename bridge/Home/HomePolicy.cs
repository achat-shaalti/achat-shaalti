using System.Text.Json;
using System.Text.Json.Nodes;

namespace OtzariaBridge;

/// <summary>
/// האתרים המותרים בחלון "אחת שאלתי": לוגיקה טהורה, בלי תלות ב-WebView. הרשימה נשמרת ב-config תחת home.sites (מחרוזת JSON),
/// ונכללת בחתימת ההגדרות (ConfigSeal.OptionalSealedKeys), ולכן עריכה ידנית של הקובץ אינה מוסיפה אתר כשרכיב ההקשחה מותקן.
/// </summary>
public static class HomePolicy
{
    public const string SitesKey = "home.sites";
    public sealed record Site(string Id, string Name, string Url, string[] Hosts);

    /// <summary>הצעות לאתרים תורניים. לא מתווספים לבד — רק בבחירה</summary>
    public static readonly Site[] Suggested =
    {
        new("barilan", "פרויקט השו״ת, בר־אילן", "https://www.responsa.co.il/", new[] { "responsa.co.il" }),
        new("hebrewbooks", "היברובוקס", "https://hebrewbooks.org/", new[] { "hebrewbooks.org" }),
        new("otzar", "אוצר החכמה", "https://www.otzar.org/", new[] { "otzar.org" }),
        new("dicta", "דיקטה", "https://dicta.org.il/", new[] { "dicta.org.il" }),
    };

    /// <summary>עמודי הורדה שעמוד הטלפון רשאי לפתוח בדפדפן של המחשב. רשימה סגורה</summary>
    public static readonly Dictionary<string, string> Downloads = new()
    {
        ["phonepc"] = "https://github.com/Xnet2/kosher-phone-pc/releases/latest",
        ["phonepc10"] = "https://github.com/Xnet2/kosher-phone-pc-win10/releases/latest",
    };

    public static string CleanHost(string h)
    {
        h = (h ?? "").Trim().TrimEnd('.').ToLowerInvariant();
        if (h.StartsWith("*.")) h = h[2..];
        if (h.Contains("://")) h = Uri.TryCreate(h, UriKind.Absolute, out var u) ? u.Host : "";
        h = h.Split('/')[0];
        return h.Contains('.') && Uri.CheckHostName(h) == UriHostNameType.Dns && !h.StartsWith("www.") ? h : h.StartsWith("www.") && h.Count(c => c == '.') > 1 ? h[4..] : "";
    }

    /// <summary>אתר תקין: https (או http מפורש), שם מארח רגיל, בלי שם משתמש בכתובת</summary>
    public static Site Normalize(string id, string name, string url, IEnumerable<string> hosts)
    {
        url = (url ?? "").Trim();
        if (!url.Contains("://")) url = "https://" + url;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http") || u.UserInfo.Length > 0) return null;
        string own = CleanHost(u.Host);
        if (own.Length == 0) return null;
        var hs = new[] { own }.Concat((hosts ?? Array.Empty<string>()).Select(CleanHost)).Where(h => h.Length > 0).Distinct().Take(30).ToArray();
        name = new string((name ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        return new Site(string.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString("N")[..10] : id, name.Length == 0 ? own : name.Length > 60 ? name[..60] : name, u.AbsoluteUri, hs);
    }

    public static bool HostIn(string host, IEnumerable<string> allowed) =>
        !string.IsNullOrEmpty(host) && allowed.Any(a => host.Equals(a, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + a, StringComparison.OrdinalIgnoreCase));

    /// <summary>האם מותר לנווט לכתובת מתוך האתר. http מותר רק באתר שהוגדר ב-http</summary>
    public static bool Allowed(Site s, string url)
    {
        if (s == null || !Uri.TryCreate(url, UriKind.Absolute, out var u) || u.UserInfo.Length > 0) return false;
        if (url is "about:blank" or "about:srcdoc") return true;
        if (u.Scheme != "https" && !(u.Scheme == "http" && s.Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))) return false;
        return HostIn(u.Host, s.Hosts);
    }

    public static Site[] Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<Site>();
        try
        {
            using var d = JsonDocument.Parse(json);
            return d.RootElement.EnumerateArray().Select(x => Normalize(Str(x, "id"), Str(x, "name"), Str(x, "url"),
                x.TryGetProperty("hosts", out var h) && h.ValueKind == JsonValueKind.Array ? h.EnumerateArray().Select(q => q.ToString()) : null)).Where(x => x != null).Take(60).ToArray();
        }
        catch { return Array.Empty<Site>(); }
        static string Str(JsonElement e, string k) => e.TryGetProperty(k, out var v) ? v.ToString() : "";
    }

    public static string Write(IEnumerable<Site> l) => new JsonArray(l.Select(s => (JsonNode)new JsonObject
    {
        ["id"] = s.Id, ["name"] = s.Name, ["url"] = s.Url, ["hosts"] = new JsonArray(s.Hosts.Select(h => (JsonNode)h).ToArray())
    }).ToArray()).ToJsonString();
}
