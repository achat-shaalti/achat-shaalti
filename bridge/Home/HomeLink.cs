using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OtzariaBridge;

/// <summary>אנשי הקשר והשיחות של עמוד הטלפון, מוצפנים בחשבון המשתמש</summary>
internal static class HomeBook
{
    private static string F => Path.Combine(HomeFiles.Dir, "phone.dat");
    public static JsonNode Load() { try { return JsonNode.Parse(ProtectedData.Unprotect(File.ReadAllBytes(F), null, DataProtectionScope.CurrentUser)); } catch { return new JsonObject(); } }
    public static void Save(JsonNode d)
    {
        byte[] b = Encoding.UTF8.GetBytes((d ?? new JsonObject()).ToJsonString()); if (b.Length > 20 * 1024 * 1024) throw BridgeException.BadRequest("הרשימה גדולה מדי");
        Directory.CreateDirectory(HomeFiles.Dir); File.WriteAllBytes(F + ".tmp", ProtectedData.Protect(b, null, DataProtectionScope.CurrentUser)); File.Move(F + ".tmp", F, true);
    }
}

/// <summary>החיבור של החלון לגשר: אותו צימוד כמו תוסף (חלון אישור, ובנעילה סיסמה). המפתח נשמר מוצפן בחשבון המשתמש</summary>
internal sealed class HomeLink
{
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(130) };
    private int _port;
    private string _token = Load();
    private static string TokenFile => Path.Combine(HomeFiles.Dir, "link.dat");

    private static string Load() { try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(TokenFile), null, DataProtectionScope.CurrentUser)); } catch { return null; } }
    private void Save(string t) { _token = t; Directory.CreateDirectory(HomeFiles.Dir); File.WriteAllBytes(TokenFile, ProtectedData.Protect(Encoding.UTF8.GetBytes(t), null, DataProtectionScope.CurrentUser)); }

    private async Task<JsonNode> Send(HttpMethod m, int port, string path, JsonNode body)
    {
        using var q = new HttpRequestMessage(m, "http://127.0.0.1:" + port + path);
        q.Headers.Add("X-Otzaria-Bridge", "1");
        if (!string.IsNullOrEmpty(_token)) q.Headers.Add(Pairing.TokenHeader, _token);
        if (m == HttpMethod.Post) q.Content = new StringContent((body ?? new JsonObject()).ToJsonString(), Encoding.UTF8, "application/json");
        using var r = await _http.SendAsync(q);
        var j = JsonNode.Parse(await r.Content.ReadAsStringAsync());
        if (j?["ok"]?.GetValue<bool>() == true) return j["data"];
        throw new BridgeException(j?["error"]?["code"]?.ToString() ?? "internal", j?["error"]?["message"]?.ToString() ?? "שגיאה", (int)r.StatusCode);
    }

    public async Task<bool> FindAsync()
    {
        for (int p = Server.FirstPort; p <= Server.LastPort; p++)
            try
            {
                using var ct = new CancellationTokenSource(1500);
                var t = Send(HttpMethod.Get, p, "/health", null);
                if (await Task.WhenAny(t, Task.Delay(1500, ct.Token)) == t && (await t)?["name"]?.ToString() == "otzaria-bridge") { _port = p; Paired = t.Result["paired"]?.GetValue<bool>() == true; return true; }
            }
            catch { }
        _port = 0; return false;
    }

    public bool Paired { get; private set; }

    public async Task<JsonNode> Call(string path, JsonNode body = null)
    {
        if (_port == 0 && !await FindAsync()) throw new BridgeException("offline", Lang.T("״אחת שאלתי״ אינה פועלת ברקע", "Achat Shaalti is not running in the background"), 503);
        try { return await Send(HttpMethod.Post, _port, path, body); }
        catch (HttpRequestException) { _port = 0; throw new BridgeException("offline", Lang.T("״אחת שאלתי״ אינה פועלת ברקע", "Achat Shaalti is not running in the background"), 503); }
    }

    public async Task Pair()
    {
        var d = await Call("/pair/request", new JsonObject { ["client"] = "achat-home", ["name"] = Lang.T("חלון ״אחת שאלתי״", "Achat Shaalti window") });
        Save(d?["token"]?.ToString()); Paired = true;
    }
}
