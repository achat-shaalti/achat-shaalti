using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OtzariaBridge;

/// <summary>
/// חלון "אחת שאלתי" (Home): אותו exe בשם אחר, כתהליך נפרד. WHY שם וקובץ נפרדים: הנעילה מזהה את "התוכנה הראשית" לפי נתיב הקובץ,
/// ואם היה זה הנתיב של הגשר עצמו, הגשר שרץ ברקע היה נחשב לתוכנה הראשית. כל מנגנון הנעילה (הפעלה, נעיצת SHA-256, החזרה לחזית)
/// נשאר כמו שהוא: בוחרים את הקובץ הזה כ-kiosk.otzariaPath, בסיסמה, ואוצריא אינה נדרשת.
/// </summary>
public static class HomeFiles
{
    public const string ExeName = "AchatShaaltiHome.exe";
    public static string UserExe => Path.Combine(Config.Dir, "home", ExeName);
    /// <summary>עם רכיב ההקשחה: עותק ב-Program Files, שרק מנהל כותב</summary>
    public static string ServiceCopy => Path.Combine(HardLock.ProgDir, ExeName);
    public static string Dir => Path.Combine(Config.Dir, "home");
    public static string PluginsRoot => Path.Combine(Dir, "plugins");
    public static string DataRoot => Path.Combine(Dir, "data");

    public static bool IsHomeProcess() => string.Equals(Path.GetFileName(Environment.ProcessPath), ExeName, StringComparison.OrdinalIgnoreCase);
    public static string Exe => File.Exists(ServiceCopy) && AppTrust.IsTrustedLocation(ServiceCopy) ? ServiceCopy : UserExe;
    public static bool IsMain => Kiosk.SamePath(Kiosk.OtzariaPath(), ServiceCopy) || Kiosk.SamePath(Kiosk.OtzariaPath(), UserExe);

    /// <summary>מעדכן את העותק של המשתמש לגרסה של הגשר הרץ. לא נוגע בו בזמן נעילה (הקובץ נעוץ ופועל)</summary>
    public static void Refresh()
    {
        try
        {
            string self = Environment.ProcessPath;
            if (string.IsNullOrEmpty(self) || IsHomeProcess()) return;
            if (File.Exists(UserExe) && Same(self, UserExe) || Kiosk.IsActive && File.Exists(UserExe)) return;
            Directory.CreateDirectory(Dir);
            foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(ExeName)))
                using (p) try { if (Kiosk.SamePath(p.MainModule?.FileName, UserExe)) { p.CloseMainWindow(); if (!p.WaitForExit(4000)) p.Kill(); } } catch { }
            string tmp = UserExe + ".new";
            File.Copy(self, tmp, true);
            File.Move(tmp, UserExe, true);
            if (IsMain && !HardLock.ServiceInstalled()) Kiosk.RepinMain(UserExe);
        }
        catch (Exception ex) { Config.Log("home refresh: " + ex.Message); }
    }

    /// <summary>עם רכיב ההקשחה: עותק החלון ב-Program Files זהה ל-exe של השירות שאומת. נקרא רק מהשירות ומההתקנה המוגברת</summary>
    internal static void ServiceSync()
    {
        try
        {
            if (!File.Exists(HardLock.ServiceExe) || File.Exists(ServiceCopy) && InstallTrust.Sha256File(HardLock.ServiceExe) == InstallTrust.Sha256File(ServiceCopy)) return;
            string neu = ServiceCopy + ".new", old = ServiceCopy + ".old";
            File.Copy(HardLock.ServiceExe, neu, true);
            try { File.Delete(old); } catch { }
            if (File.Exists(ServiceCopy)) File.Move(ServiceCopy, old, true); // חלון פתוח: שינוי שם מותר גם כשהקובץ רץ
            File.Move(neu, ServiceCopy);
        }
        catch (Exception ex) { HardLock.SvcLog("home sync: " + ex.Message); }
    }

    private static bool Same(string a, string b)
    {
        var x = new FileInfo(a); var y = new FileInfo(b);
        return x.Length == y.Length && FileVersionInfo.GetVersionInfo(a).FileVersion == FileVersionInfo.GetVersionInfo(b).FileVersion;
    }

    internal static void Stop()
    {
        foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(ExeName)))
            using (p) try { p.Kill(); p.WaitForExit(3000); } catch { }
    }

    public static void Open(string arg = null)
    {
        if (!File.Exists(Exe)) Refresh();
        if (!File.Exists(Exe)) throw BridgeException.NotFound("חלון ״אחת שאלתי״ לא הותקן");
        Process.Start(new ProcessStartInfo(Exe) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(Exe)!, Arguments = arg ?? "" })?.Dispose();
    }
}

/// <summary>נקודות הקצה של הגשר לחלון "אחת שאלתי": מדיניות, רשימת האתרים, ובחירת התוכנה הראשית בנעילה</summary>
public static class HomeApi
{
    public static void Register()
    {
        Server.Route("/home/policy", _ => Policy());
        Server.Route("/home/sites/set", SetSites);
        Server.Route("/home/main", SetMain);
        Server.Route("/home/auth", b => { if (Kiosk.PasswordConfigured) Kiosk.RequirePassword(b.Str("password")); return new { ok = true }; });
        Server.Route("/home/open", _ => { HomeFiles.Open(); return new { opened = true }; });
    }

    /// <summary>כשרכיב ההקשחה מותקן והחתימה אינה תקפה — אין אתרים (נסגר), עד שמירה חדשה בסיסמה</summary>
    public static HomePolicy.Site[] Sites() => Kiosk.SecurityIntact() ? HomePolicy.Parse(Config.Get<string>(HomePolicy.SitesKey, null)) : Array.Empty<HomePolicy.Site>();

    private static object Policy() => new
    {
        locked = Kiosk.IsActive,
        hasPassword = Kiosk.PasswordConfigured,
        main = HomeFiles.IsMain,
        otzaria = !HomeFiles.IsMain && File.Exists(Kiosk.OtzariaPath() ?? ""),
        sites = Sites().Select(s => new { id = s.Id, name = s.Name, url = s.Url, hosts = s.Hosts }),
        suggested = HomePolicy.Suggested.Select(s => new { id = s.Id, name = s.Name, url = s.Url, hosts = s.Hosts }),
        dark = Theme.Dark,
        en = Lang.En,
        version = Program.Version,
    };

    private static object SetSites(JsonElement b)
    {
        if (Kiosk.PasswordConfigured) Kiosk.RequirePassword(b.Str("password"));
        if (!b.TryGetProperty("sites", out var s) || s.ValueKind != JsonValueKind.Array) throw BridgeException.BadRequest("חסרה רשימת אתרים");
        var l = HomePolicy.Parse(s.GetRawText());
        if (l.Length != s.GetArrayLength()) throw BridgeException.BadRequest("אחת הכתובות אינה תקינה. כתובת לדוגמה: https://www.example.co.il");
        Config.Set(HomePolicy.SitesKey, (JsonNode)HomePolicy.Write(l));
        Config.Save();
        Kiosk.SealConfig();
        AdminLog.Add("עדכון האתרים המותרים בחלון ״אחת שאלתי״ (" + l.Length + ")");
        return Policy();
    }

    /// <summary>on=true: הנעילה תפעל על חלון "אחת שאלתי" במקום על אוצריא. דורש סיסמת נעילה, כמו כל הגדרת נעילה</summary>
    private static object SetMain(JsonElement b)
    {
        bool on = b.Bool("on", true);
        if (Kiosk.IsActive) throw BridgeException.Locked("מחליפים את התוכנה הראשית כשהנעילה כבויה");
        if (on) { HomeFiles.Refresh(); if (!File.Exists(HomeFiles.Exe)) throw BridgeException.NotFound("חלון ״אחת שאלתי״ לא הותקן"); }
        Kiosk.SetMainApp(b.Str("password"), on ? HomeFiles.Exe : "");
        AdminLog.Add(on ? "התוכנה הראשית בנעילה: חלון ״אחת שאלתי״" : "התוכנה הראשית בנעילה: אוצריא");
        return Policy();
    }
}
