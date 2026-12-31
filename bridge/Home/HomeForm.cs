using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace OtzariaBridge;

/// <summary>
/// חלון "אחת שאלתי": אתרים תורניים שהמנהל אישר, תוכנות מותרות, ותוספים — גם במחשב בלי אוצריא.
/// הסרגל והעמודים הפנימיים הם דף אחד (Shell); כל אתר וכל תוסף נפתח ברכיב דפדפן נפרד שמכסה את אזור התוכן.
/// </summary>
internal sealed class HomeForm : Form
{
    private const string ShellHost = "home.achat.invalid";
    private readonly HomeLink _link = new();
    private readonly WebView2 _shell = new() { Dock = DockStyle.Fill };
    private readonly Dictionary<string, Tab> _tabs = new();
    private readonly System.Windows.Forms.Timer _poll = new() { Interval = 5000 };
    private CoreWebView2Environment _env;
    private JsonNode _policy;
    private string _active;
    private int _bar = 232;
    private bool _dialog;
    private readonly string _smoke;

    private sealed class Tab { public string Key, Title; public WebView2 View; public HomePolicy.Site Site; public PluginHost Plugin; }

    public static int Run(string[] args)
    {
        using var mutex = new Mutex(true, @"Local\AchatShaaltiHome", out bool first);
        if (!first) { ShowExisting(); return 0; }
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        using var f = new HomeForm(args);
        Application.Run(f);
        return Environment.ExitCode;
    }

    private static void ShowExisting()
    {
        int me = Environment.ProcessId;
        foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(HomeFiles.ExeName)))
            using (p) if (p.Id != me && p.MainWindowHandle != IntPtr.Zero) { ShowWindow(p.MainWindowHandle, 9); SetForegroundWindow(p.MainWindowHandle); }
    }
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int c);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);

    /// <summary>נעול לפי הגשר, ואם הוא אינו עונה — לפי ההגדרות השמורות</summary>
    private bool Locked => _policy?["locked"]?.GetValue<bool>() ?? Kiosk.IsActive;

    private HomeForm(string[] args)
    {
        int i = Array.IndexOf(args, "--smoke"); _smoke = i >= 0 && i + 1 < args.Length ? args[i + 1] : null; // בדיקת CI: תמונת מסך ודוח, ויציאה
        Text = Lang.T(Program.AppName, Program.AppNameEn);
        try { Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!); } catch { }
        var wa = Screen.PrimaryScreen!.WorkingArea;
        MinimumSize = new Size(Math.Min(900, wa.Width), Math.Min(600, wa.Height));
        Size = new Size(wa.Width * 92 / 100, wa.Height * 92 / 100);
        StartPosition = FormStartPosition.CenterScreen;
        WindowState = FormWindowState.Maximized;
        BackColor = Theme.Dark ? Color.FromArgb(27, 23, 19) : Color.FromArgb(250, 246, 240);
        Controls.Add(_shell);
        Load += async (_, _) => { try { await Start(); } catch (Exception ex) { Fail(ex); } };
        Resize += (_, _) => Layout_();
        _poll.Tick += async (_, _) => await RefreshPolicy();
        FormClosing += (_, e) =>
        {
            // בנעילה שבה זה החלון הראשי אין סגירה. (גם אם התהליך נסגר, הנעילה מפעילה אותו שוב)
            if (e.CloseReason == CloseReason.UserClosing && Locked && _smoke == null) { e.Cancel = true; Say("toast", new JsonObject { ["text"] = Lang.T("המחשב נעול. פותחים בסיסמה, מהגדרות הנעילה", "The computer is locked. Unlock it with the password") }); return; }
            foreach (var t in _tabs.Values) t.Plugin?.Dispose();
        };
    }

    private void Fail(Exception ex)
    {
        Config.Log("home: " + ex);
        if (_smoke != null) { File.WriteAllText(Path.Combine(_smoke, "smoke.txt"), "FAIL " + ex); Environment.ExitCode = 5; Close(); return; }
        bool noRt = ex is WebView2RuntimeNotFoundException || ex.InnerException is WebView2RuntimeNotFoundException;
        string msg = noRt ? Lang.T("חסר במחשב הרכיב Microsoft Edge WebView2, ובלעדיו החלון אינו יכול להציג אתרים ותוספים. מתקינים אותו מאתר מיקרוסופט: \u200Edeveloper.microsoft.com/microsoft-edge/webview2", "Microsoft Edge WebView2 is missing. Install it from developer.microsoft.com/microsoft-edge/webview2")
            : Lang.T("החלון לא נפתח: ", "The window did not open: ") + ex.Message;
        MessageBox.Show(msg, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button1, Lang.En ? 0 : MessageBoxOptions.RtlReading | MessageBoxOptions.RightAlign);
        Close();
    }

    private async Task Start()
    {
        Directory.CreateDirectory(HomeFiles.PluginsRoot); Directory.CreateDirectory(HomeFiles.DataRoot);
        // בלי הרחבות, בלי מסך פתיחה של Edge; בלי מתגים שמחלישים את ההגנות של הדפדפן
        _env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(HomeFiles.Dir, "web"), new CoreWebView2EnvironmentOptions { AreBrowserExtensionsEnabled = false, Language = Lang.En ? "en" : "he" });
        await _shell.EnsureCoreWebView2Async(_env, Options("shell"));
        var c = _shell.CoreWebView2;
        Harden(c, true);
        c.AddWebResourceRequestedFilter("https://" + ShellHost + "/*", CoreWebView2WebResourceContext.All);
        c.WebResourceRequested += (_, e) =>
        {
            string p = new Uri(e.Request.Uri).AbsolutePath;
            if (p.StartsWith("/icon/", StringComparison.Ordinal)) { e.Response = PluginIcon(Uri.UnescapeDataString(p[6..])); return; }
            e.Response = _env.CreateWebResourceResponse(new MemoryStream(Encoding.UTF8.GetBytes(Resource("home.shell.html").Replace("/*PHONE*/", Resource("home.phone.js")))), 200, "OK",
                "Content-Type: text/html; charset=utf-8\r\nContent-Security-Policy: default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; media-src http://127.0.0.1:*; img-src https://" + ShellHost + " data:");
        };
        c.NavigationStarting += (_, e) => { if (!e.Uri.StartsWith("https://" + ShellHost + "/", StringComparison.OrdinalIgnoreCase)) e.Cancel = true; };
        c.NewWindowRequested += (_, e) => e.Handled = true;
        c.WebMessageReceived += async (_, e) =>
        {
            if (!e.Source.StartsWith("https://" + ShellHost + "/", StringComparison.OrdinalIgnoreCase)) return;
            var m = JsonNode.Parse(e.WebMessageAsJson); var id = m?["id"]?.DeepClone();
            try { var d = await Command(m!["cmd"]!.ToString(), m); Say("reply", new JsonObject { ["id"] = id, ["ok"] = true, ["data"] = d }); }
            catch (Exception ex) { Say("reply", new JsonObject { ["id"] = id, ["ok"] = false, ["code"] = (ex as BridgeException)?.Code ?? "error", ["error"] = ex.Message }); }
        };
        DeployBundled();
        await RefreshPolicy();
        FromOtzaria();
        c.Navigate("https://" + ShellHost + "/");
        _poll.Start();
        if (_smoke != null) _ = Smoke();
    }

    private CoreWebView2ControllerOptions Options(string profile) { var o = _env.CreateCoreWebView2ControllerOptions(); o.ProfileName = profile; return o; }

    /// <summary>הגבלות משותפות: בלי כלי מפתחים, בלי תפריט ימני של הדפדפן, בלי שמירת סיסמאות, בלי הרשאות חיישנים</summary>
    internal static void Harden(CoreWebView2 c, bool internalPage)
    {
        var s = c.Settings;
        s.AreDevToolsEnabled = false; s.AreDefaultContextMenusEnabled = !internalPage; s.IsStatusBarEnabled = false; s.AreBrowserAcceleratorKeysEnabled = !internalPage;
        s.IsPasswordAutosaveEnabled = false; s.IsGeneralAutofillEnabled = false; s.IsSwipeNavigationEnabled = false; s.AreHostObjectsAllowed = false; s.IsBuiltInErrorPageEnabled = true;
        c.PermissionRequested += (_, e) => { e.State = e.PermissionKind == CoreWebView2PermissionKind.ClipboardRead ? CoreWebView2PermissionState.Default : CoreWebView2PermissionState.Deny; };
        c.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
        c.ContextMenuRequested += (_, e) => { for (int i = e.MenuItems.Count - 1; i >= 0; i--) if (e.MenuItems[i].Name is not ("copy" or "cut" or "paste" or "pasteAndMatchStyle" or "selectAll" or "undo" or "redo" or "back" or "forward" or "reload" or "print")) e.MenuItems.RemoveAt(i); };
    }

    internal static string Resource(string name) { using var s = typeof(HomeForm).Assembly.GetManifestResourceStream(name)!; using var r = new StreamReader(s); return r.ReadToEnd(); }
    private void Say(string t, JsonNode d) { try { _shell.CoreWebView2?.PostWebMessageAsJson(new JsonObject { ["t"] = t, ["d"] = d }.ToJsonString()); } catch { } }

    private CoreWebView2WebResourceResponse PluginIcon(string id)
    {
        try
        {
            var m = Installed().FirstOrDefault(x => x.Id == id);
            // בלי icon במניפסט: המקום הרגיל, icon/icon.png
            string ic = m == null ? null : string.IsNullOrEmpty(m.Icon) ? "icon/icon.png" : m.Icon;
            bool svg = ic != null && ic.EndsWith(".svg", StringComparison.OrdinalIgnoreCase);
            if (ic != null && HomePackage.SafeName(ic) && (svg || ic.EndsWith(".png", StringComparison.OrdinalIgnoreCase)))
                return _env.CreateWebResourceResponse(new MemoryStream(File.ReadAllBytes(Path.Combine(HomeFiles.PluginsRoot, m.Id, ic))), 200, "OK", "Content-Type: " + (svg ? "image/svg+xml" : "image/png"));
        }
        catch { }
        return _env.CreateWebResourceResponse(null, 404, "Not Found", "");
    }

    // ---------- מדיניות ----------

    private async Task RefreshPolicy()
    {
        JsonNode p = null; string state = "ok";
        try { p = await _link.Call("/home/policy"); }
        catch (BridgeException ex) { state = ex.Code == "unpaired" ? "unpaired" : "offline"; }
        catch { state = "offline"; }
        string was = _policy?.ToJsonString();
        _policy = p ?? new JsonObject { ["locked"] = Kiosk.IsActive, ["hasPassword"] = Kiosk.PasswordConfigured, ["sites"] = new JsonArray(), ["suggested"] = new JsonArray(), ["dark"] = Theme.Dark, ["en"] = Lang.En, ["version"] = Program.Version };
        _policy["state"] = state;
        if (was != null && was == _policy.ToJsonString()) return;
        MinimizeBox = !Locked; ControlBox = !Locked;
        FormBorderStyle = Locked ? FormBorderStyle.None : FormBorderStyle.Sizable;
        if (Locked) WindowState = FormWindowState.Maximized;
        // אתר שהוסר מהרשימה נסגר מיד
        var ok = Sites().Select(s => "site:" + s.Id).ToHashSet();
        foreach (var k in _tabs.Keys.Where(k => k.StartsWith("site:") && !ok.Contains(k)).ToList()) CloseTab(k);
        Say("policy", _policy.DeepClone());
    }

    private HomePolicy.Site[] Sites() => HomePolicy.Parse(_policy?["sites"]?.ToJsonString());
    /// <summary>פעולה ניהולית: כשיש סיסמת נעילה, היא נבדקת בגשר</summary>
    private Task Admin(JsonNode m) => _link.Call("/home/auth", new JsonObject { ["password"] = m["password"]?.ToString() ?? "" });

    // ---------- פקודות מהסרגל ----------

    private async Task<JsonNode> Command(string cmd, JsonNode m)
    {
        string id = m["key"]?.ToString();
        switch (cmd)
        {
            case "init": Say("policy", _policy?.DeepClone()); return State();
            case "bar": _bar = Math.Clamp((int)m["w"]!.GetValue<double>(), 40, 400); Layout_(); return null;
            case "dialog": _dialog = m["on"]!.GetValue<bool>(); Layout_(); return null;
            case "pair": await _link.Pair(); await RefreshPolicy(); return null;
            case "open": await OpenTab(id); return State();
            case "close": CloseTab(id); return State();
            case "page": _active = null; Layout_(); return State();
            case "nav": if (_active != null && _tabs.TryGetValue(_active, out var t)) { var v = t.View.CoreWebView2; if (id == "back" && v.CanGoBack) v.GoBack(); else if (id == "reload") v.Reload(); else if (id == "home" && t.Site != null) v.Navigate(t.Site.Url); } return null;
            case "programs": return await _link.Call("/kiosk/programs");
            case "launch": return await _link.Call("/kiosk/programs/launch", new JsonObject { ["id"] = id });
            case "sites": { var r = await _link.Call("/home/sites/set", new JsonObject { ["password"] = m["password"]?.ToString() ?? "", ["sites"] = m["sites"]!.DeepClone() }); await RefreshPolicy(); return r; }
            case "main": { var r = await _link.Call("/home/main", new JsonObject { ["password"] = m["password"]?.ToString() ?? "", ["on"] = m["on"]!.GetValue<bool>() }); await RefreshPolicy(); return r; }
            case "unlock": await _link.Call("/kiosk/disable", new JsonObject { ["password"] = m["password"]?.ToString() ?? "" }); await RefreshPolicy(); return null;
            // עמוד הטלפון: רק נקודות הקצה של הטלפון, ומסירת הקלטה להשמעה
            case "phone": { string p = m["path"]?.ToString() ?? ""; if (!p.StartsWith("/phone/", StringComparison.Ordinal) && p != "/rec/share") throw BridgeException.BadRequest("נתיב לא מוכר"); return (await _link.Call(p, m["body"]?.DeepClone()))?.DeepClone(); }
            case "get":
                if (Locked) throw BridgeException.Locked(Lang.T("קישורים חיצוניים חסומים בזמן נעילה", "External links are blocked while locked"));
                if (!HomePolicy.Downloads.TryGetValue(id ?? "", out string url)) throw BridgeException.BadRequest("קישור לא מוכר");
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true })?.Dispose(); return null;
            case "book": return HomeBook.Load();
            case "booksave": HomeBook.Save(m["data"]); return null;
            case "catalog": return Catalog();
            case "check": FromOtzaria(); Say("state", State()); return await Check();
            case "install": await Admin(m); return await InstallFromCatalog(id);
            case "file": await Admin(m); return PickFile();
            case "fileok": return InstallPicked();
            case "remove": await Admin(m); CloseTab("plugin:" + id); RemovePlugin(id, m["data"]?.GetValue<bool>() == true); return State();
        }
        throw new BridgeException("not_found", "פקודה לא מוכרת");
    }

    private JsonNode State() => new JsonObject { ["active"] = _active, ["tabs"] = new JsonArray(_tabs.Values.Select(t => (JsonNode)new JsonObject { ["key"] = t.Key, ["title"] = t.Title }).ToArray()), ["plugins"] = Catalog() };

    // ---------- לשוניות ----------

    private void Layout_()
    {
        int bar = (int)(_bar * DeviceDpi / 96f);
        foreach (var t in _tabs.Values)
        {
            bool on = t.Key == _active && !_dialog;
            if (on) { t.View.Bounds = new Rectangle(Lang.En ? bar : 0, 0, Math.Max(0, ClientSize.Width - bar), ClientSize.Height); t.View.BringToFront(); }
            t.View.Visible = on;
        }
    }

    internal async Task OpenTab(string key, JsonNode param = null, string openedBy = null)
    {
        if (_tabs.TryGetValue(key ?? "", out var old)) { _active = key; Layout_(); old.Plugin?.Opened(param, openedBy); Say("state", State()); return; }
        var t = new Tab { Key = key, View = new WebView2 { Visible = false, DefaultBackgroundColor = BackColor } };
        if (key!.StartsWith("site:")) { t.Site = Sites().FirstOrDefault(s => s.Id == key[5..]) ?? throw BridgeException.NotFound(Lang.T("האתר אינו ברשימה", "The site is not in the list")); t.Title = t.Site.Name; }
        else if (key.StartsWith("plugin:")) { var m = Installed().FirstOrDefault(p => p.Id == key[7..]) ?? throw BridgeException.NotFound(Lang.T("התוסף אינו מותקן", "The plugin is not installed")); t.Title = m.Name; t.Plugin = new PluginHost(this, t.View, m); }
        else throw BridgeException.BadRequest("יעד לא תקין");
        Controls.Add(t.View);
        try
        {
            await t.View.EnsureCoreWebView2Async(_env, Options(t.Site != null ? "sites" : "p" + PluginHost.Tag(t.Plugin.Manifest.Id)));
            Harden(t.View.CoreWebView2, false);
            if (t.Site != null) SetupSite(t); else await t.Plugin.Start(param, openedBy);
        }
        catch { Controls.Remove(t.View); t.View.Dispose(); throw; }
        _tabs[key] = t; _active = key; Layout_(); Say("state", State());
    }

    private void SetupSite(Tab t)
    {
        var c = t.View.CoreWebView2; var site = t.Site;
        void Block(string u) => Say("toast", new JsonObject { ["text"] = Lang.T("הכתובת אינה ברשימת האתרים המותרים: ", "Not in the allowed sites: ") + (Uri.TryCreate(u, UriKind.Absolute, out var x) ? x.Host : "") });
        c.NavigationStarting += (_, e) => { if (!HomePolicy.Allowed(site, e.Uri)) { e.Cancel = true; Block(e.Uri); } };
        c.FrameNavigationStarting += (_, e) => { if (!HomePolicy.Allowed(site, e.Uri) && !e.Uri.StartsWith("blob:https://", StringComparison.OrdinalIgnoreCase)) e.Cancel = true; };
        c.NewWindowRequested += (_, e) => { e.Handled = true; if (HomePolicy.Allowed(site, e.Uri)) c.Navigate(e.Uri); else Block(e.Uri); };
        c.DownloadStarting += (_, e) => { if (Locked) { e.Cancel = true; Say("toast", new JsonObject { ["text"] = Lang.T("הורדת קבצים חסומה בזמן נעילה", "Downloads are blocked while locked") }); } };
        c.Navigate(site.Url);
    }

    private void CloseTab(string key)
    {
        if (key == null || !_tabs.Remove(key, out var t)) return;
        t.Plugin?.Dispose(); Controls.Remove(t.View); t.View.Dispose();
        if (_active == key) _active = null;
        Layout_(); Say("state", State());
    }

    // ---------- תוספים ----------

    internal static List<HomePackage.Manifest> Installed()
    {
        var l = new List<HomePackage.Manifest>();
        if (!Directory.Exists(HomeFiles.PluginsRoot)) return l;
        foreach (var d in Directory.GetDirectories(HomeFiles.PluginsRoot))
            try { if (d.EndsWith(".new")) continue; var m = HomePackage.Parse(File.ReadAllText(Path.Combine(d, "manifest.json"))); if (m.Id == Path.GetFileName(d)) l.Add(m); } catch { }
        return l;
    }

    private static string RemovedFile => Path.Combine(HomeFiles.Dir, "removed.txt");
    private static HashSet<string> Removed() { try { return File.ReadAllLines(RemovedFile).ToHashSet(StringComparer.OrdinalIgnoreCase); } catch { return new(StringComparer.OrdinalIgnoreCase); } }
    private static void SetRemoved(string id, bool on) { var r = Removed(); if (on) r.Add(id); else r.Remove(id); File.WriteAllLines(RemovedFile, r); }

    /// <summary>התוספים שהגיעו עם ההתקנה: נפרסים אם אינם מותקנים (ולא הוסרו), או כשהעותק שבהתקנה חדש יותר</summary>
    private static void DeployBundled()
    {
        var gone = Removed(); var have = Installed().ToDictionary(m => m.Id, m => m.Version);
        var asm = typeof(HomeForm).Assembly;
        foreach (string res in asm.GetManifestResourceNames().Where(n => n.EndsWith(".otzplugin") && !n.StartsWith("extra.")))
            try
            {
                string tmp = Path.Combine(HomeFiles.Dir, "bundled.tmp");
                using (var s = asm.GetManifestResourceStream(res)!) using (var f = File.Create(tmp)) s.CopyTo(f);
                var m = HomePackage.Read(tmp);
                if (!gone.Contains(m.Id) && (!have.TryGetValue(m.Id, out var v) || Newer(m.Version, v))) HomePackage.Extract(tmp, HomeFiles.PluginsRoot);
                File.Delete(tmp);
            }
            catch (Exception ex) { Config.Log("home bundled " + res + ": " + ex.Message); }
    }

    /// <summary>תוסף שלנו שהותקן או עודכן באוצריא מגיע גם לכאן. לא כשיש סיסמת נעילה, כי אז התקנה כאן דורשת אותה</summary>
    private void FromOtzaria()
    {
        if (Locked || _policy?["hasPassword"]?.GetValue<bool>() != false) return; var gone = Removed(); var have = Installed().ToDictionary(m => m.Id, m => m.Version);
        foreach (var e in HomeCatalog.All)
            try { if (!gone.Contains(e.Id) && !_tabs.ContainsKey("plugin:" + e.Id)) OtzariaPlugins.Copy(e.Id, have.GetValueOrDefault(e.Id), HomeFiles.PluginsRoot); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException) { Config.Log("home from otzaria " + e.Id + ": " + ex.GetType().Name); }
    }

    internal static bool Newer(string a, string b) => Version.TryParse(a, out var x) && (!Version.TryParse(b, out var y) || x > y);

    private JsonNode Catalog()
    {
        var inst = Installed(); var a = new JsonArray();
        foreach (var e in HomeCatalog.All) { var m = inst.FirstOrDefault(x => x.Id == e.Id); a.Add(Row(e.Id, Lang.T(e.Name, e.NameEn), e.About, m?.Version, e.NeedsOtzaria, true, OtzariaPlugins.Find(e.Id)?.Version)); }
        foreach (var m in inst.Where(x => HomeCatalog.Find(x.Id) == null)) a.Add(Row(m.Id, m.Name, m.Description, m.Version, m.Permissions.Any(p => p.StartsWith("reader.") || p.StartsWith("library.")), false));
        return a;
        static JsonObject Row(string id, string n, string d, string v, bool otz, bool own, string inOtz = null) => new() { ["inOtz"] = inOtz, ["id"] = id, ["name"] = n, ["about"] = d, ["version"] = v, ["otz"] = otz, ["own"] = own };
    }

    private async Task<JsonNode> Check()
    {
        var o = new JsonObject(); var inst = Installed();
        await Task.WhenAll(HomeCatalog.All.Select(async e =>
        {
            try { var l = await HomeCatalog.CheckAsync(e); lock (o) o[e.Id] = l?.Version; } catch { lock (o) o[e.Id] = null; }
        }));
        return o;
    }

    private async Task<JsonNode> InstallFromCatalog(string id)
    {
        var e = HomeCatalog.Find(id) ?? throw BridgeException.NotFound("התוסף אינו ברשימה");
        string f = Path.Combine(HomeFiles.Dir, "dl-" + PluginHost.Tag(id) + ".otzplugin");
        await HomeCatalog.DownloadAsync(e, f);
        try
        {
            if (!string.Equals(HomePackage.Read(f).Id, e.Id, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("הקובץ שהתקבל אינו של התוסף הזה");
            CloseTab("plugin:" + id); HomePackage.Extract(f, HomeFiles.PluginsRoot); SetRemoved(id, false);
        }
        finally { try { File.Delete(f); } catch { } }
        return State();
    }

    private string _picked;
    /// <summary>תוסף אחר, מקובץ: קודם מציגים מה הוא מבקש, ורק אחרי אישור מתקינים</summary>
    private JsonNode PickFile()
    {
        using var d = new OpenFileDialog { Filter = Lang.T("תוסף של אוצריא", "Otzaria plugin") + " (*.otzplugin)|*.otzplugin", Title = Lang.T("בחירת תוסף", "Choose a plugin") };
        if (d.ShowDialog(this) != DialogResult.OK) return null;
        var m = HomePackage.Read(d.FileName); _picked = d.FileName;
        return new JsonObject { ["name"] = m.Name, ["version"] = m.Version, ["author"] = m.Author, ["localhost"] = m.Permissions.Contains("network.localhost"), ["net"] = m.Permissions.Contains("network.access"), ["hosts"] = new JsonArray(m.Hosts.Select(h => (JsonNode)h).ToArray()), ["files"] = m.Permissions.Any(p => p.StartsWith("fs.")) };
    }
    private JsonNode InstallPicked() { if (_picked == null) throw BridgeException.BadRequest("לא נבחר קובץ"); var m = HomePackage.Read(_picked); CloseTab("plugin:" + m.Id); HomePackage.Extract(_picked, HomeFiles.PluginsRoot); SetRemoved(m.Id, false); _picked = null; return State(); }

    private static void RemovePlugin(string id, bool data)
    {
        var m = Installed().FirstOrDefault(x => x.Id == id) ?? throw BridgeException.NotFound("התוסף אינו מותקן");
        Directory.Delete(Path.Combine(HomeFiles.PluginsRoot, m.Id), true); SetRemoved(m.Id, true);
        if (data) foreach (var f in Directory.GetFiles(HomeFiles.DataRoot, m.Id + ".*")) File.Delete(f);
    }

    internal async Task<bool> SendReport(HomePackage.Manifest m, string type, string text)
    {
        var e = HomeCatalog.Find(m.Id);
        if (e == null) { Toast(Lang.T("התוסף הזה אינו של חד בדרא, ולכן אי אפשר לשלוח עליו דיווח מכאן", "Reports from here go only to Chad Bedara plugins")); return false; }
        await _link.Call("/sys/feedback", new JsonObject { ["text"] = text, ["plugin"] = m.Name, ["version"] = m.Version, ["repo"] = e.Repo });
        return true;
    }

    internal void Toast(string text) => Say("toast", new JsonObject { ["text"] = text });
    internal bool IsLocked => Locked;

    // ---------- בדיקת עשן ל-CI: פותח כל תוסף מותקן, ובודק שהדף עלה ושהגיע אליו plugin.boot ----------
    private async Task Smoke()
    {
        var log = new StringBuilder(); int bad = 0;
        async Task Shot(string n) { await Task.Delay(2500); using var b = new Bitmap(Width, Height); using (var g = Graphics.FromImage(b)) g.CopyFromScreen(Location, Point.Empty, Size); b.Save(Path.Combine(_smoke, n + ".png")); }
        try
        {
            await Task.Delay(3000); await Shot("home");
            foreach (var m in Installed())
            {
                string len;
                try { await OpenTab("plugin:" + m.Id); var t = _tabs["plugin:" + m.Id]; for (int w = 0; w < 40 && await t.View.CoreWebView2.ExecuteScriptAsync("!!window.__achatBooted") != "true"; w++) await Task.Delay(500); await Shot(PluginHost.Tag(m.Id)); len = await t.View.CoreWebView2.ExecuteScriptAsync("JSON.stringify({len:document.body.innerText.length,sdk:typeof Otzaria,booted:!!window.__achatBooted})"); log.AppendLine(m.Id + " " + m.Version + " " + len + " calls:" + string.Join(",", t.Plugin.Unsupported)); if (!len.Contains("booted\\\":true")) bad++; }
                catch (Exception ex) { bad++; log.AppendLine(m.Id + " FAIL " + ex.Message); }
            }
        }
        catch (Exception ex) { bad++; log.AppendLine("FAIL " + ex); }
        File.WriteAllText(Path.Combine(_smoke, "smoke.txt"), log.ToString()); Environment.ExitCode = bad == 0 ? 0 : 4; Close();
    }
}
