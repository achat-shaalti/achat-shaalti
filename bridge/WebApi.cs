using System.Net.Http;
using System.Text.Json;

namespace OtzariaBridge;

/// <summary>משיכת מידע ותמונות מהמכלול ומוויקיפדיה עבור התוספים — דרך הגשר, שיש לו גישה רגילה לרשת
/// (התוספים עצמם מוגבלים לרשימת אתרים, ובמחשבים מסוננים חלק מהבקשות שלהם נחסמות).
/// רק אתרים מרשימה סגורה; רק קריאה (GET); תשובה מוגבלת בגודל.
///
/// POST /web/wiki  { site: "hamichlol" | "wikipedia" (ברירת מחדל: hamichlol), kind: "summary" | "search" | "html" | "images", title?, q?, limit? }
///   summary → { title, extract, image, url }      — הפתיחה של הערך (טקסט נקי) ותמונה ראשית
///   search  → { results: [{ title, snippet }] }  — חיפוש ערכים
///   html    → { title, html, url }                — הערך כולו (HTML של MediaWiki)
///   images  → { images: [{ title, url, thumb, mime }] } — התמונות שבערך
/// POST /web/image { url, width? } → { mime, base64, size } — תמונה מ-upload.wikimedia.org / commons / המכלול (עד 8MB)
/// הרשאה: כמו שאר נקודות הגשר (כותרת X-Otzaria-Bridge, בלי Origin של אתר). לא נבדק עדיין על המכלול בפועל — לבדוק במחשב.</summary>
internal static class WebApi
{
    private static readonly HttpClient Http = Create();
    private static readonly Dictionary<string, (string Api, string Page)> Sites = new()
    {
        ["hamichlol"] = ("https://www.hamichlol.org.il/w/api.php", "https://www.hamichlol.org.il/"),
        ["wikipedia"] = ("https://he.wikipedia.org/w/api.php", "https://he.wikipedia.org/wiki/"),
    };
    private static readonly string[] ImageHosts = { "upload.wikimedia.org", "commons.wikimedia.org", "www.hamichlol.org.il", "hamichlol.org.il" };
    private const long MaxImage = 8L * 1024 * 1024;

    private static HttpClient Create()
    {
        var c = new HttpClient(new HttpClientHandler { AutomaticDecompression = System.Net.DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(30) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("OtzariaBridge/achat-shaalti (+https://github.com/achat-shaalti/achat-shaalti)");
        return c;
    }

    public static void Register()
    {
        Server.Route("/web/wiki", Wiki);
        Server.Route("/web/image", Image);
    }

    private static string Str(JsonElement b, string n, string d = "") =>
        b.ValueKind == JsonValueKind.Object && b.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : d;
    private static int Int(JsonElement b, string n, int d) =>
        b.ValueKind == JsonValueKind.Object && b.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : d;

    private static async Task<JsonElement> Api(string api, string query)
    {
        using var r = await Http.GetAsync(api + "?format=json&formatversion=2&redirects=1&" + query);
        if (!r.IsSuccessStatusCode) throw new BridgeException("upstream", "האתר החזיר שגיאה " + (int)r.StatusCode, 502);
        var s = await r.Content.ReadAsStringAsync();
        if (s.Length > 6_000_000) throw new BridgeException("too_large", "התשובה גדולה מדי", 502);
        return JsonDocument.Parse(s).RootElement.Clone();
    }

    private static async Task<object> Wiki(JsonElement b)
    {
        var site = Str(b, "site", "hamichlol");
        if (!Sites.TryGetValue(site, out var S)) throw new BridgeException("bad_site", "אתר לא מוכר — hamichlol או wikipedia");
        var kind = Str(b, "kind", "summary");
        var title = Str(b, "title").Trim();
        var enc = Uri.EscapeDataString(title);
        try
        {
            switch (kind)
            {
                case "search":
                {
                    var q = Str(b, "q", title).Trim(); if (q.Length == 0) throw new BridgeException("bad_request", "חסר q");
                    var j = await Api(S.Api, "action=query&list=search&srlimit=" + Math.Clamp(Int(b, "limit", 10), 1, 30) + "&srsearch=" + Uri.EscapeDataString(q));
                    var list = new List<object>();
                    if (j.TryGetProperty("query", out var qq) && qq.TryGetProperty("search", out var arr))
                        foreach (var x in arr.EnumerateArray())
                            list.Add(new { title = x.GetProperty("title").GetString(), snippet = System.Text.RegularExpressions.Regex.Replace(x.TryGetProperty("snippet", out var sn) ? sn.GetString() ?? "" : "", "<[^>]+>", "") });
                    return new { site, results = list };
                }
                case "html":
                {
                    if (title.Length == 0) throw new BridgeException("bad_request", "חסר title");
                    var j = await Api(S.Api, "action=parse&prop=text&disableeditsection=1&page=" + enc);
                    if (!j.TryGetProperty("parse", out var p)) throw new BridgeException("not_found", "הערך לא נמצא", 404);
                    return new { site, title = p.GetProperty("title").GetString(), html = p.GetProperty("text").GetString(), url = S.Page + enc };
                }
                case "images":
                {
                    if (title.Length == 0) throw new BridgeException("bad_request", "חסר title");
                    var j = await Api(S.Api, "action=query&generator=images&gimlimit=50&prop=imageinfo&iiprop=url|mime&iiurlwidth=" + Math.Clamp(Int(b, "width", 640), 64, 2000) + "&titles=" + enc);
                    var list = new List<object>();
                    if (j.TryGetProperty("query", out var qq) && qq.TryGetProperty("pages", out var pages))
                        foreach (var pg in pages.EnumerateArray())
                            if (pg.TryGetProperty("imageinfo", out var ii) && ii.GetArrayLength() > 0)
                            {
                                var i0 = ii[0];
                                list.Add(new { title = pg.GetProperty("title").GetString(), url = i0.TryGetProperty("url", out var u) ? u.GetString() : null, thumb = i0.TryGetProperty("thumburl", out var t) ? t.GetString() : null, mime = i0.TryGetProperty("mime", out var m) ? m.GetString() : null });
                            }
                    return new { site, title, images = list };
                }
                default:
                {
                    if (title.Length == 0) throw new BridgeException("bad_request", "חסר title");
                    var j = await Api(S.Api, "action=query&prop=extracts|pageimages&exintro=1&explaintext=1&piprop=original|thumbnail&pithumbsize=640&titles=" + enc);
                    if (!j.TryGetProperty("query", out var qq) || !qq.TryGetProperty("pages", out var pages) || pages.GetArrayLength() == 0) throw new BridgeException("not_found", "הערך לא נמצא", 404);
                    var p = pages[0];
                    if (p.TryGetProperty("missing", out _)) throw new BridgeException("not_found", "הערך לא נמצא", 404);
                    string img = p.TryGetProperty("original", out var o) && o.TryGetProperty("source", out var os) ? os.GetString()
                               : p.TryGetProperty("thumbnail", out var th) && th.TryGetProperty("source", out var ts) ? ts.GetString() : null;
                    return new { site, title = p.GetProperty("title").GetString(), extract = p.TryGetProperty("extract", out var ex) ? ex.GetString() : "", image = img, url = S.Page + Uri.EscapeDataString(p.GetProperty("title").GetString() ?? title) };
                }
            }
        }
        catch (BridgeException) { throw; }
        catch (TaskCanceledException) { throw new BridgeException("timeout", "האתר לא ענה בזמן", 504); }
        catch (HttpRequestException ex) { throw new BridgeException("network", "אין חיבור לאתר: " + ex.Message, 502); }
    }

    private static async Task<object> Image(JsonElement b)
    {
        if (!Uri.TryCreate(Str(b, "url"), UriKind.Absolute, out var u) || u.Scheme != "https" || !ImageHosts.Contains(u.Host, StringComparer.OrdinalIgnoreCase))
            throw new BridgeException("bad_url", "רק תמונות מ-upload.wikimedia.org, commons או המכלול (https)");
        try
        {
            using var r = await Http.GetAsync(u, HttpCompletionOption.ResponseHeadersRead);
            if (!r.IsSuccessStatusCode) throw new BridgeException("upstream", "האתר החזיר שגיאה " + (int)r.StatusCode, 502);
            var mime = r.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
            if (!mime.StartsWith("image/")) throw new BridgeException("not_image", "הקישור אינו תמונה");
            if (r.Content.Headers.ContentLength > MaxImage) throw new BridgeException("too_large", "התמונה גדולה מ-8MB");
            await using var s = await r.Content.ReadAsStreamAsync();
            using var ms = new MemoryStream();
            var buf = new byte[81920]; int n;
            while ((n = await s.ReadAsync(buf)) > 0) { ms.Write(buf, 0, n); if (ms.Length > MaxImage) throw new BridgeException("too_large", "התמונה גדולה מ-8MB"); }
            return new { mime, size = ms.Length, base64 = Convert.ToBase64String(ms.ToArray()) };
        }
        catch (BridgeException) { throw; }
        catch (TaskCanceledException) { throw new BridgeException("timeout", "האתר לא ענה בזמן", 504); }
        catch (HttpRequestException ex) { throw new BridgeException("network", "אין חיבור לאתר: " + ex.Message, 502); }
    }
}
