using System.Diagnostics;
using System.Text.Json;
using Microsoft.Win32;

namespace OtzariaBridge;

/// <summary>
/// פתיחת התוכנות שהתוסף "אברך" עובד איתן. התוסף שולח מזהה מרשימה סגורה ולא נתיב, ולכן אי אפשר להריץ דרך כאן תוכנה אחרת.
/// הכתובת למפה נמסרת ל-MapsOffline (או לתוכנת מפות אחרת) בקישור geo:, שהוא תקן פתוח (RFC 5870).
/// </summary>
public static class AppsApi
{
    private static readonly (string Id, string[] Names)[] Known =
    {
        ("kolscribe", new[] { "KolScribe", "קול סופר" }),
        ("diburit", new[] { "KosherDialer", "דיבורית" }),
        ("phonepc", new[] { "KosherPhonePC", "הטלפון במחשב" }),
        ("chavruta", new[] { "Chavruta", "חברותא" }),
        ("maps", new[] { "MapsOffline", "מפות אופליין" }),
    };

    public static void Register()
    {
        Server.Route("/app/status", _ => { var l = Programs.StartMenuApps(); return new { apps = Known.ToDictionary(k => k.Id, k => Pick(l, k.Names) != null), map = Scheme("geo") }; });
        Server.Route("/app/open", Open);
        Server.Route("/app/map", b => { NotLocked(); Launch(MapUri(b.Req("q")) ?? throw BridgeException.BadRequest("הכתובת אינה תקינה"), "no_map", "לא נמצאה במחשב תוכנת מפות. אפשר להתקין את MapsOffline"); return new { opened = true }; });
    }

    private static void NotLocked() { if (Kiosk.IsActive) throw new BridgeException("locked", "המחשב נעול על אוצריא. הפעולה אינה זמינה בזמן נעילה", 423); }

    /// <summary>התאמה לפי שם הקיצור או שם הקובץ. גרסה באנגלית של "קול סופר" (KolScribe English) היא תוכנה אחרת</summary>
    public static string Pick(IEnumerable<(string name, string path)> apps, string[] names) =>
        apps.Where(a => names.Any(n => a.name.Contains(n, StringComparison.OrdinalIgnoreCase) || Path.GetFileName(a.path.Replace('\\', '/')).StartsWith(n, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(a => a.name.Contains("English", StringComparison.OrdinalIgnoreCase) || a.path.Contains("English", StringComparison.OrdinalIgnoreCase)).Select(a => a.path).FirstOrDefault();

    /// <summary>geo:0,0?q=טקסט — חיפוש כתובת. null כשאין מה לחפש</summary>
    public static string MapUri(string q)
    {
        q = new string((q ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        return q.Length is < 2 or > 200 ? null : "geo:0,0?q=" + Uri.EscapeDataString(q);
    }

    private static bool Scheme(string s) { try { using var k = Registry.ClassesRoot.OpenSubKey(s); return k?.GetValue("URL Protocol") != null; } catch { return false; } }

    private static object Open(JsonElement b)
    {
        NotLocked();
        string id = b.Req("id");
        var k = Known.FirstOrDefault(x => x.Id == id);
        if (k.Id == null) throw BridgeException.BadRequest("תוכנה לא מוכרת");
        string exe = Pick(Programs.StartMenuApps(), k.Names) ?? throw new BridgeException("not_installed", "התוכנה אינה מותקנת במחשב, או שאין לה קיצור בתפריט ״התחל״", 409);
        Launch(exe, "open_failed", "התוכנה לא נפתחה");
        return new { opened = true };
    }

    private static void Launch(string what, string code, string msg)
    {
        try { Process.Start(new ProcessStartInfo(what) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) { Config.Log("app open: " + ex.GetType().Name); throw new BridgeException(code, msg, 409); }
    }

    /// <summary>"אברך" באוצריא, מהמגש ומטאב "כלים"</summary>
    public static void OpenAvrech()
    {
        try { Process.Start(new ProcessStartInfo("otzaria://open/plugin/com.otzaria.kollel-tracker") { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) { Config.Log("open avrech: " + ex.GetType().Name); Tray.Notify(Program.AppName, Lang.T("אוצריא לא נפתחה. פותחים אותה פעם אחת ומנסים שוב", "Otzaria did not open. Start it once and try again")); }
    }
}
