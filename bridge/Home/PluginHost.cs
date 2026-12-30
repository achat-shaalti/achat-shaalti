using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace OtzariaBridge;

/// <summary>
/// מארח לתוסף אחד בחלון "אחת שאלתי". מימוש עצמאי של החלק מה-API המתועד לתוספים שאינו תלוי בספרייה:
/// אחסון, רשת, קבצים, הודעות, ערכת צבעים, ופתיחת תוספים אחרים. קריאה שדורשת את הספרייה או את הקורא של אוצריא מקבלת error.unsupported.
/// לא הועתק קוד מאוצריא (הרישיון שלה אינו מתיר זאת).
/// </summary>
internal sealed class PluginHost : IDisposable
{
    private readonly HomeForm _form;
    private readonly WebView2 _view;
    public readonly HomePackage.Manifest Manifest;
    private readonly string _host, _dir;
    private readonly CancellationTokenSource _life = new();
    private readonly ConcurrentDictionary<int, CancellationTokenSource> _streams = new();
    private readonly Dictionary<string, (string Path, bool Write)> _files = new();
    private readonly Dictionary<string, string> _uploads = new();
    private readonly List<System.Windows.Forms.Timer> _timers = new();
    private JsonObject _store;
    private JsonNode _param; private string _by; private bool _booted;
    public readonly HashSet<string> Unsupported = new();
    private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.All }) { Timeout = Timeout.InfiniteTimeSpan };

    public static string Tag(string id) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..12].ToLowerInvariant();

    public PluginHost(HomeForm form, WebView2 view, HomePackage.Manifest m)
    {
        _form = form; _view = view; Manifest = m; _host = Tag(m.Id) + ".plugin.achat.invalid"; _dir = Path.Combine(HomeFiles.PluginsRoot, m.Id);
        _store = ReadStore();
    }

    private string StoreFile => Path.Combine(HomeFiles.DataRoot, Manifest.Id + ".json");
    private string FilesFile => Path.Combine(HomeFiles.DataRoot, Manifest.Id + ".files.json");
    private JsonObject ReadStore()
    {
        foreach (string f in new[] { StoreFile, StoreFile + ".bak" }) try { if (File.Exists(f) && JsonNode.Parse(File.ReadAllText(f)) is JsonObject o) return o; } catch { }
        return new JsonObject();
    }
    private void SaveStore() { string t = StoreFile + ".tmp"; File.WriteAllText(t, _store.ToJsonString()); if (File.Exists(StoreFile)) File.Replace(t, StoreFile, StoreFile + ".bak"); else File.Move(t, StoreFile); }

    public async Task Start(JsonNode param, string by)
    {
        _param = param?.DeepClone(); _by = by;
        try { if (File.Exists(FilesFile)) foreach (var x in JsonNode.Parse(File.ReadAllText(FilesFile))!.AsObject()) _files[x.Key] = (x.Value!["p"]!.ToString(), x.Value["w"]!.GetValue<bool>()); } catch { }
        var c = _view.CoreWebView2;
        c.SetVirtualHostNameToFolderMapping(_host, _dir, CoreWebView2HostResourceAccessKind.DenyCors);
        c.AddWebResourceRequestedFilter("https://" + _host + "/__file/*", CoreWebView2WebResourceContext.All);
        c.AddWebResourceRequestedFilter("https://" + _host + "/__upload/*", CoreWebView2WebResourceContext.All);
        c.WebResourceRequested += OnResource;
        c.NavigationStarting += (_, e) => { if (!Own(e.Uri)) { e.Cancel = true; Link(e.Uri); } };
        c.FrameNavigationStarting += (_, e) => { if (!Own(e.Uri) && !e.Uri.StartsWith("blob:https://" + _host) && !e.Uri.StartsWith("about:")) e.Cancel = true; };
        c.NewWindowRequested += (_, e) => { e.Handled = true; Link(e.Uri); };
        c.DownloadStarting += (_, e) => { if (_form.IsLocked && Kiosk.ReadOnly) e.Cancel = true; };
        c.WebMessageReceived += OnMessage;
        await c.AddScriptToExecuteOnDocumentCreatedAsync("(function(){var HOST=" + JsonSerializer.Serialize(_host) + ";" + HomeForm.Resource("home.sdk.js") + "})();");
        c.Navigate("https://" + _host + "/" + string.Join("/", Manifest.Entry.Split('/').Select(Uri.EscapeDataString)));
    }

    private bool Own(string u) => Uri.TryCreate(u, UriKind.Absolute, out var x) && x.Scheme == "https" && x.Host == _host;

    /// <summary>קישור החוצה: בנעילה חסום. אחרת נשאל, ונפתח בדפדפן של המחשב</summary>
    private bool Link(string u)
    {
        if (u.StartsWith("otzaria://", StringComparison.OrdinalIgnoreCase)) { _form.Toast(Lang.T("הפעולה הזו פותחת מסך באוצריא, וכאן אין אוצריא", "This opens an Otzaria screen, which is not available here")); return false; }
        if (!Uri.TryCreate(u, UriKind.Absolute, out var x) || x.Scheme is not ("https" or "http")) return false;
        if (_form.IsLocked) { _form.Toast(Lang.T("קישורים חיצוניים חסומים בזמן נעילה", "External links are blocked while locked")); return false; }
        if (MessageBox.Show(_form, Lang.T("לפתוח בדפדפן?", "Open in the browser?") + "\n\u200E" + (u.Length > 200 ? u[..200] + "…" : u), Manifest.Name, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button1, Lang.En ? 0 : MessageBoxOptions.RtlReading | MessageBoxOptions.RightAlign) != DialogResult.Yes) return false;
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(x.AbsoluteUri) { UseShellExecute = true })?.Dispose(); return true;
    }

    // ---------- הודעות ----------

    private void Post(JsonNode n) { try { if (!_life.IsCancellationRequested) _view.CoreWebView2?.PostWebMessageAsJson(n.ToJsonString()); } catch { } }
    private void Emit(string topic, JsonNode data) => Post(new JsonObject { ["t"] = "e", ["topic"] = topic, ["data"] = data });
    private sealed class ApiError : Exception { public string Code; public ApiError(string code, string m) : base(m) => Code = code; }

    private async void OnMessage(object s, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!Own(e.Source)) return;
        JsonNode m; try { m = JsonNode.Parse(e.WebMessageAsJson); } catch { return; }
        string t = m?["t"]?.ToString();
        if (t == "ready") { Boot(); return; }
        int id = m?["id"]?.GetValue<int>() ?? 0;
        if (t == "cancel") { if (_streams.TryRemove(id, out var x)) x.Cancel(); return; }
        if (t == "stream") { await Stream(id, m["p"]); return; }
        if (t != "call") return;
        string method = m["m"]?.ToString() ?? "";
        try { Post(new JsonObject { ["t"] = "r", ["id"] = id, ["ok"] = true, ["data"] = await Call(method, m["p"] as JsonObject ?? new JsonObject()) }); }
        catch (Exception ex)
        {
            string code = (ex as ApiError)?.Code ?? (ex as BridgeException)?.Code ?? "error.internal";
            Post(new JsonObject { ["t"] = "r", ["id"] = id, ["ok"] = false, ["error"] = Err(code, ex.Message) });
        }
    }
    private static JsonObject Err(string code, string msg) => new() { ["schemaVersion"] = 1, ["code"] = code, ["message"] = msg, ["retryable"] = code == "error.timeout", ["category"] = code.Contains("permission") || code.Contains("forbidden") ? "permission" : code.Contains("param") ? "validation" : code.Contains("not_found") ? "not_found" : "internal" };

    private static readonly string[] Base = { "app.info.read", "plugin.storage.read", "plugin.storage.write", "ui.feedback" };
    private bool Has(string p) => Base.Contains(p) || Manifest.Permissions.Contains(p);
    private void Need(string p) { if (!Has(p)) throw new ApiError("error.permission_denied", "ההרשאה " + p + " אינה מוצהרת במניפסט"); }

    private void Boot()
    {
        _booted = true;
        Emit("plugin.boot", new JsonObject
        {
            ["app"] = new JsonObject { ["version"] = "0.9.99", ["platform"] = "windows", ["runMode"] = "foreground", ["language"] = Lang.En ? "en" : "he", ["locale"] = Lang.En ? "en" : "he-IL", ["textDirection"] = Lang.En ? "ltr" : "rtl", ["host"] = "achat-shaalti" },
            ["plugin"] = new JsonObject { ["id"] = Manifest.Id, ["version"] = Manifest.Version }, ["theme"] = ThemeNode(),
            ["permissions"] = new JsonArray(Base.Concat(Manifest.Permissions).Distinct().Select(p => (JsonNode)p).ToArray()),
        });
        if (_param != null || _by != null) Opened(_param, _by);
    }
    public void Opened(JsonNode param, string by) { if (!_booted) { _param = param?.DeepClone(); _by = by; return; } var d = new JsonObject { ["param"] = param?.DeepClone() }; if (by != null) d["openedBy"] = by; Emit("plugin.page_opened", d); }

    /// <summary>ערכת צבעים של החלון עצמו (חום־שמנת, בהיר וכהה)</summary>
    private static JsonNode ThemeNode()
    {
        string[] k = { "primary", "onPrimary", "primaryContainer", "onPrimaryContainer", "secondary", "onSecondary", "secondaryContainer", "onSecondaryContainer", "tertiary", "onTertiary", "tertiaryContainer", "onTertiaryContainer", "error", "onError", "errorContainer", "onErrorContainer", "surface", "onSurface", "onSurfaceVariant", "surfaceContainerLowest", "surfaceContainerLow", "surfaceContainer", "surfaceContainerHigh", "surfaceContainerHighest", "outline", "outlineVariant", "inverseSurface", "onInverseSurface", "inversePrimary", "shadow", "scrim" };
        string[] l = { "#6B4A2B", "#FFFFFF", "#F0DFC9", "#2C1A08", "#70604F", "#FFFFFF", "#ECE0CC", "#281D10", "#3F6B4B", "#FFFFFF", "#CFE8D3", "#0C2614", "#B3261E", "#FFFFFF", "#F9DEDC", "#410E0B", "#FFFDFA", "#211A14", "#5B5046", "#FFFFFF", "#FAF5EE", "#F5EEE4", "#EFE6DA", "#E8DDCE", "#857768", "#DBCFBF", "#372F28", "#FBEFE3", "#E6BE94", "#000000", "#000000" };
        string[] d = { "#E6BE94", "#432B12", "#5C4022", "#FFDDB9", "#D9C4AE", "#3C2F20", "#544535", "#F6E0C9", "#A5D0AD", "#10381D", "#284F33", "#C1ECC8", "#F2B8B5", "#601410", "#8C1D18", "#F9DEDC", "#1B1713", "#EDE1D4", "#D3C4B4", "#14100D", "#231E19", "#28221C", "#332C26", "#3E3630", "#9C8E80", "#50453A", "#EDE1D4", "#38302A", "#6B4A2B", "#000000", "#000000" };
        var o = new JsonObject(); for (int i = 0; i < k.Length; i++) o[k[i]] = Theme.Dark ? d[i] : l[i];
        return new JsonObject { ["mode"] = Theme.Dark ? "dark" : "light", ["colorScheme"] = o, ["typography"] = new JsonObject { ["fontFamily"] = "FrankRuehl", ["fontSize"] = 25, ["lineHeight"] = 1.5, ["commentatorsFontFamily"] = "FrankRuehl", ["uiFontFamily"] = "Segoe UI", ["uiFont"] = "Segoe UI" } };
    }

    // ---------- ה-API ----------

    private static string S(JsonObject p, string k) => p[k] is JsonValue v ? v.ToString() : "";
    private async Task<JsonNode> Call(string m, JsonObject p)
    {
        switch (m)
        {
            case "storage.get": return _store[Key(p)]?.DeepClone();
            case "storage.set": { string v = p["value"]?.ToJsonString() ?? "null"; if (v.Length > 40 * 1024 * 1024) throw new ApiError("error.invalid_params", "הערך גדול מדי"); _store[Key(p)] = p["value"]?.DeepClone(); SaveStore(); return true; }
            case "storage.remove": _store.Remove(Key(p)); SaveStore(); return true;
            case "storage.list": return new JsonArray(_store.Select(x => (JsonNode)x.Key).ToArray());
            case "app.getInfo": return new JsonObject { ["version"] = "0.9.99", ["buildNumber"] = "0", ["platform"] = "windows", ["host"] = "achat-shaalti" };
            case "app.getLocale": return new JsonObject { ["locale"] = Lang.En ? "en" : "he-IL", ["language"] = Lang.En ? "en" : "he", ["textDirection"] = Lang.En ? "ltr" : "rtl" };
            case "app.getTheme": return ThemeNode();
            case "app.getGrantedPermissions": return new JsonObject { ["permissions"] = new JsonArray(Base.Concat(Manifest.Permissions).Distinct().Select(x => (JsonNode)x).ToArray()) };
            case "app.getConnectivity": { bool n = System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable(); return new JsonObject { ["isOfflineMode"] = false, ["hasNetwork"] = n, ["isOnline"] = n }; }
            case "app.openUrl": Need("app.open_url"); return Link(S(p, "url"));
            case "ui.showMessage": case "ui.showSuccess": case "ui.showError": case "notifications.showInApp": Post(new JsonObject { ["t"] = "toast", ["text"] = S(p, "message"), ["payload"] = p["tapPayload"]?.DeepClone(), ["error"] = m == "ui.showError" || S(p, "type") == "error" }); return true;
            case "ui.showConfirm": case "ui.showWarning":
                return new JsonObject { ["confirmed"] = MessageBox.Show(_form, S(p, "content"), S(p, "title") + " · " + Manifest.Name, MessageBoxButtons.OKCancel, m == "ui.showWarning" ? MessageBoxIcon.Warning : MessageBoxIcon.Question, MessageBoxDefaultButton.Button2, Lang.En ? 0 : MessageBoxOptions.RtlReading | MessageBoxOptions.RightAlign) == DialogResult.OK };
            case "notifications.sendSystem": Need("notifications.system"); Notify(S(p, "title"), S(p, "body")); return new JsonObject { ["id"] = 1 };
            case "notifications.scheduleSystem": Need("notifications.system"); Schedule(p); return new JsonObject { ["id"] = p["id"]?.DeepClone() ?? 1 };
            case "notifications.cancelAll": foreach (var x in _timers) x.Dispose(); _timers.Clear(); return true;
            case "clipboard.write": Clipboard.SetText(S(p, "text")); return true;
            case "clipboard.read": Need("clipboard.read"); return new JsonObject { ["text"] = Clipboard.ContainsText() ? Clipboard.GetText() : "" };
            case "fonts.listInstalled": return new JsonObject { ["platform"] = "windows", ["families"] = new JsonArray(FontFamily.Families.Select(f => (JsonNode)new JsonObject { ["name"] = f.Name, ["scripts"] = new JsonArray() }).ToArray()) };
            case "plugin.listInstalled": return new JsonArray(HomeForm.Installed().Select(x => (JsonNode)new JsonObject { ["pluginId"] = x.Id, ["name"] = x.Name, ["version"] = x.Version, ["enabled"] = true, ["showInTools"] = true }).ToArray());
            case "plugin.openOther":
                Need("plugin.open_other"); string to = S(p, "pluginId");
                if (HomeForm.Installed().All(x => x.Id != to)) throw new ApiError("error.not_found", "התוסף אינו מותקן");
                await _form.OpenTab("plugin:" + to, p["param"], Manifest.Id); return true;
            case "plugin.openSelf": await _form.OpenTab("plugin:" + Manifest.Id, p["param"]); return true;
            case "plugin.setRestoreState": case "plugin.backgroundDone": case "ui.setTabInfo": return true;
            case "settings.get": return null;
            case "feedback.report": return await Report(p);
            case "fs.pickUserFile": Need("fs.user_files.read"); return Pick(p);
            case "fs.resolveFileUrl": Need("fs.user_files.read"); return FileNode(S(p, "token"));
            case "fs.readTextFile": { Need("fs.user_files.read"); var f = Get(S(p, "token")); if (new FileInfo(f.Path).Length > 10 * 1024 * 1024) throw new ApiError("error.invalid_params", "הקובץ גדול מדי"); return await File.ReadAllTextAsync(f.Path); }
            case "fs.beginBinaryWrite": { Need("fs.user_files.write"); string t = Token(); _uploads[t] = null; return new JsonObject { ["writeToken"] = t, ["uploadUrl"] = "https://" + _host + "/__upload/" + t, ["expiresAt"] = DateTime.UtcNow.AddMinutes(30).ToString("o"), ["maxBytes"] = MaxUpload, ["saveAsMode"] = "dialog" }; }
            case "fs.commitUserFileWrite": Need("fs.user_files.write"); return Commit(p);
        }
        Unsupported.Add(m);
        throw new ApiError("error.unsupported", Lang.T("הפעולה דורשת את אוצריא, והיא אינה זמינה בחלון ״אחת שאלתי״", "This needs Otzaria and is not available in the Achat Shaalti window"));
    }
    private static string Key(JsonObject p) { string k = S(p, "key"); return k.Length is > 0 and <= 512 ? k : throw new ApiError("error.invalid_params", "מפתח חסר"); }

    private async Task<JsonNode> Report(JsonObject p)
    {
        string t = S(p, "details").Trim(); if (t.Length == 0) throw new ApiError("error.invalid_params", "הדיווח ריק");
        if (t.Length > 5000) t = t[..5000];
        if (MessageBox.Show(_form, Lang.T("הדיווח יישלח למפתח ויופיע כפנייה ציבורית. לשלוח?", "The report goes to the developer and is public. Send?") + "\n\n" + (t.Length > 700 ? t[..700] + "…" : t), Manifest.Name, MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button1, Lang.En ? 0 : MessageBoxOptions.RtlReading | MessageBoxOptions.RightAlign) != DialogResult.OK) return "cancelled";
        return await _form.SendReport(Manifest, S(p, "reportType"), t) ? "sent" : throw new ApiError("error.unavailable", "השליחה לא הצליחה");
    }

    private void Notify(string title, string body)
    {
        var n = new NotifyIcon { Icon = _form.Icon ?? SystemIcons.Information, Visible = true, Text = Manifest.Name.Length > 60 ? Manifest.Name[..60] : Manifest.Name };
        n.BalloonTipClicked += (_, _) => _form.Activate();
        n.ShowBalloonTip(8000, string.IsNullOrWhiteSpace(title) ? Manifest.Name : title, string.IsNullOrWhiteSpace(body) ? " " : body, ToolTipIcon.None);
        var t = new System.Windows.Forms.Timer { Interval = 15000 }; t.Tick += (_, _) => { t.Dispose(); n.Dispose(); }; t.Start();
    }
    private void Schedule(JsonObject p)
    {
        if (!DateTimeOffset.TryParse(S(p, "scheduledTime"), out var at)) throw new ApiError("error.invalid_params", "זמן לא תקין");
        double ms = (at - DateTimeOffset.Now).TotalMilliseconds; if (ms <= 0) throw new ApiError("error.invalid_params", "הזמן כבר עבר"); if (ms > 20 * 864e5) return; // מעבר למגבלת הטיימר; התוסף מתזמן מחדש בכל פתיחה
        var t = new System.Windows.Forms.Timer { Interval = Math.Max(1000, (int)ms) }; t.Tick += (_, _) => { t.Dispose(); _timers.Remove(t); Notify(S(p, "title"), S(p, "body")); }; _timers.Add(t); t.Start();
    }

    // ---------- רשת ----------

    internal static bool IsLoopback(Uri u) => u.Host is "127.0.0.1" or "localhost" or "[::1]" or "::1";
    internal static bool HostAllowed(Uri u, IEnumerable<string> allow) => u.Scheme == "https" && allow.Any(a =>
    {
        a = a.Trim().ToLowerInvariant(); if (a.StartsWith("https://")) a = a[8..]; a = a.Split('/')[0];
        return a.StartsWith("*.") ? u.Host.EndsWith(a[1..], StringComparison.OrdinalIgnoreCase) : u.Host.Equals(a, StringComparison.OrdinalIgnoreCase);
    });

    private async Task Stream(int id, JsonNode q)
    {
        int seq = 0; using var ct = CancellationTokenSource.CreateLinkedTokenSource(_life.Token); _streams[id] = ct;
        void Item(JsonObject o) { o["sequence"] = seq++; Post(new JsonObject { ["t"] = "s", ["id"] = id, ["item"] = o }); }
        try
        {
            var p = q as JsonObject ?? new JsonObject();
            if (!Uri.TryCreate(S(p, "url"), UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) throw new ApiError("error.invalid_params", "כתובת לא תקינה");
            if (IsLoopback(u)) Need("network.localhost"); else { Need("network.access"); if (!HostAllowed(u, Manifest.Hosts)) throw new ApiError("error.forbidden", "הכתובת אינה ברשימת ההיתר של התוסף"); }
            int ms = p["timeoutMs"] is JsonValue v ? (int)v.GetValue<double>() : 30000; if (ms <= 0 || ms > 120000) throw new ApiError("error.invalid_params", "timeoutMs must be a positive integer up to 120000");
            ct.CancelAfter(ms);
            string method = S(p, "method").ToUpperInvariant(); if (method.Length == 0) method = "GET"; if (!method.All(char.IsAsciiLetterUpper)) throw new ApiError("error.invalid_params", "method");
            using var r = new HttpRequestMessage(new HttpMethod(method), u);
            string body = S(p, "body"), ctype = null;
            foreach (var h in p["headers"] as JsonObject ?? new JsonObject())
            {
                string n = h.Key, x = h.Value?.ToString() ?? "";
                if (n.Equals("content-type", StringComparison.OrdinalIgnoreCase)) { ctype = x; continue; }
                if (n.Equals("host", StringComparison.OrdinalIgnoreCase) || n.Equals("origin", StringComparison.OrdinalIgnoreCase)) continue; // לא מאפשרים לזייף מקור
                r.Headers.TryAddWithoutValidation(n, x);
            }
            if (body.Length > 0) { r.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body)); r.Content.Headers.TryAddWithoutValidation("Content-Type", ctype ?? "text/plain; charset=utf-8"); }
            using var res = await Http.SendAsync(r, HttpCompletionOption.ResponseHeadersRead, ct.Token);
            var hd = new JsonObject(); foreach (var h in res.Headers.Concat(res.Content.Headers)) hd[h.Key.ToLowerInvariant()] = string.Join(", ", h.Value);
            Item(new JsonObject { ["type"] = "response", ["status"] = (int)res.StatusCode, ["ok"] = res.IsSuccessStatusCode, ["headers"] = hd });
            using var s = await res.Content.ReadAsStreamAsync(ct.Token); using var rd = new StreamReader(s, new UTF8Encoding(false)); var buf = new char[32768]; int k;
            while ((k = await rd.ReadAsync(buf.AsMemory(), ct.Token)) > 0) Item(new JsonObject { ["type"] = "data", ["body"] = new string(buf, 0, k) });
            Post(new JsonObject { ["t"] = "sx", ["id"] = id });
        }
        catch (Exception ex)
        {
            if (_streams.ContainsKey(id)) Post(new JsonObject { ["t"] = "sx", ["id"] = id, ["error"] = ex is OperationCanceledException ? Err("error.timeout", "הזמן שהוקצב לבקשה הסתיים") : Err((ex as ApiError)?.Code ?? "error.network", ex.Message) });
        }
        finally { _streams.TryRemove(id, out _); }
    }

    // ---------- קבצים ----------

    private const long MaxUpload = 512L * 1024 * 1024;
    private static string Token() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    private (string Path, bool Write) Get(string t) => _files.TryGetValue(t, out var f) && File.Exists(f.Path) ? f : throw new ApiError("error.not_found", "הקובץ אינו קיים או לא אושר");
    private void SaveFiles() { var o = new JsonObject(); foreach (var x in _files) o[x.Key] = new JsonObject { ["p"] = x.Value.Path, ["w"] = x.Value.Write }; File.WriteAllText(FilesFile, o.ToJsonString()); }
    private JsonObject FileNode(string t) { var f = Get(t); return new JsonObject { ["cancelled"] = false, ["token"] = t, ["url"] = "https://" + _host + "/__file/" + t + "/" + Uri.EscapeDataString(Path.GetFileName(f.Path)), ["name"] = Path.GetFileName(f.Path), ["size"] = new FileInfo(f.Path).Length, ["access"] = f.Write ? "readwrite" : "read" }; }

    private JsonNode Pick(JsonObject p)
    {
        var ext = (p["extensions"] as JsonArray)?.Select(x => new string((x?.ToString() ?? "").Where(char.IsLetterOrDigit).ToArray())).Where(x => x.Length > 0).ToArray() ?? Array.Empty<string>();
        using var d = new OpenFileDialog { Title = S(p, "title"), Filter = ext.Length > 0 ? Lang.T("קבצים", "Files") + "|" + string.Join(";", ext.Select(x => "*." + x)) : Lang.T("כל הקבצים", "All files") + "|*.*" };
        if (d.ShowDialog(_form) != DialogResult.OK) return new JsonObject { ["cancelled"] = true };
        string t = Token(); _files[t] = (d.FileName, S(p, "access") == "readwrite"); SaveFiles(); return FileNode(t);
    }

    private JsonNode Commit(JsonObject p)
    {
        if (_form.IsLocked) Kiosk.EnsureFileWriteAllowed();
        string w = S(p, "writeToken"), target = S(p, "targetToken");
        if (!_uploads.TryGetValue(w, out var tmp) || tmp == null || !File.Exists(tmp)) throw new ApiError("error.not_found", "ההעלאה לא הושלמה");
        string path, tok = target;
        if (target.Length > 0) { var f = Get(target); if (!f.Write) throw new ApiError("error.permission_denied", "הקובץ נפתח לקריאה בלבד"); path = f.Path; }
        else
        {
            string ext = new string(S(p, "extension").Where(char.IsLetterOrDigit).ToArray()), name = string.Concat(S(p, "suggestedName").Split(Path.GetInvalidFileNameChars())); if (ext.Length == 0) ext = "bin";
            using var d = new SaveFileDialog { Title = S(p, "title"), FileName = name, DefaultExt = ext, AddExtension = true, Filter = ext + "|*." + ext };
            if (d.ShowDialog(_form) != DialogResult.OK) { Drop(w); return new JsonObject { ["cancelled"] = true }; }
            path = d.FileName; tok = Token();
        }
        File.Copy(tmp, path, true); Drop(w); _files[tok] = (path, true); SaveFiles(); return FileNode(tok);
    }
    private void Drop(string w) { if (_uploads.Remove(w, out var f) && f != null) try { File.Delete(f); } catch { } }

    private void OnResource(object s, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var env = _view.CoreWebView2.Environment; var seg = new Uri(e.Request.Uri).AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        try
        {
            if (seg[0] == "__upload" && seg.Length == 2 && _uploads.ContainsKey(seg[1]) && e.Request.Method == "PUT" && e.Request.Content != null)
            {
                string f = Path.Combine(Path.GetTempPath(), "achat-" + seg[1] + ".tmp"); long sum = 0; var buf = new byte[81920]; int n;
                using (var o = File.Create(f)) while ((n = e.Request.Content.Read(buf, 0, buf.Length)) > 0) { if ((sum += n) > MaxUpload) throw new IOException("גדול מדי"); o.Write(buf, 0, n); }
                _uploads[seg[1]] = f; e.Response = env.CreateWebResourceResponse(null, 200, "OK", ""); return;
            }
            if (seg[0] == "__file" && seg.Length >= 2)
            {
                var f = Get(seg[1]); var fs = new FileStream(f.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite); long len = fs.Length, a = 0, z = len - 1; string range = null; try { range = e.Request.Headers.GetHeader("Range"); } catch { }
                string hd = "Content-Type: " + Mime(f.Path) + "\r\nAccept-Ranges: bytes\r\nCache-Control: no-store";
                var m = System.Text.RegularExpressions.Regex.Match(range ?? "", @"^bytes=(\d+)-(\d*)$");
                if (m.Success && long.Parse(m.Groups[1].Value) < len)
                {
                    a = long.Parse(m.Groups[1].Value); if (m.Groups[2].Length > 0) z = Math.Min(z, long.Parse(m.Groups[2].Value)); z = Math.Min(z, a + 8 * 1024 * 1024 - 1);
                    var part = new byte[z - a + 1]; fs.Position = a; fs.ReadExactly(part); fs.Dispose();
                    e.Response = env.CreateWebResourceResponse(new MemoryStream(part), 206, "Partial Content", hd + "\r\nContent-Range: bytes " + a + "-" + z + "/" + len + "\r\nContent-Length: " + part.Length); return;
                }
                e.Response = env.CreateWebResourceResponse(fs, 200, "OK", hd + "\r\nContent-Length: " + len); return;
            }
        }
        catch (Exception ex) { Config.Log("home file: " + ex.GetType().Name); }
        e.Response = env.CreateWebResourceResponse(null, 404, "Not Found", "");
    }
    private static string Mime(string p) => Path.GetExtension(p).ToLowerInvariant() switch { ".pdf" => "application/pdf", ".mp3" => "audio/mpeg", ".wav" => "audio/wav", ".m4a" => "audio/mp4", ".ogg" => "audio/ogg", ".mp4" => "video/mp4", ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".json" => "application/json", ".txt" or ".csv" or ".vcf" => "text/plain; charset=utf-8", _ => "application/octet-stream" };

    public void Dispose()
    {
        _life.Cancel(); foreach (var t in _timers) t.Dispose(); _timers.Clear();
        foreach (var w in _uploads.Keys.ToList()) Drop(w);
    }
}
