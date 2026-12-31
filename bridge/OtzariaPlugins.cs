namespace OtzariaBridge;

/// <summary>
/// התוספים שמותקנים באוצריא עצמה (1.0.24). אוצריא פורסת כל תוסף ל-plugins\installed\[מזהה]\[תיקייה אקראית], והגרסה במניפסט שבתוכה.
/// WHY: עד 1.0.23 המתקין השווה את גרסת התוספים לגרסת הגשר (4.x מול 1.0.x), ולכן טען תמיד שלא הותקנו; ההתקנה באוצריא נשלחה גם כשהכול
/// מעודכן; והחלון "אחת שאלתי" הכיר רק את העותקים שלו. קריאה בלבד: לא כותבים לתיקיות של אוצריא.
/// </summary>
public static class OtzariaPlugins
{
    public sealed record Found(string Version, string Dir);

    /// <summary>תיקיית הנתונים הרגילה, ואוצריא ניידת (portable.marker ליד הקובץ)</summary>
    internal static IEnumerable<string> Roots()
    {
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "otzaria", "plugins", "installed");
        string exe = null; try { exe = Kiosk.OtzariaPath(); } catch (Exception ex) { Config.Log("otzaria plugins: " + ex.GetType().Name); }
        string dir = string.IsNullOrEmpty(exe) ? null : Path.GetDirectoryName(exe);
        if (!string.IsNullOrEmpty(dir) && File.Exists(Path.Combine(dir, "portable.marker"))) yield return Path.Combine(dir, "otzaria_data", "plugins", "installed");
    }

    /// <summary>הגרסה הגבוהה ביותר של התוסף. שאריות של גרסה קודמת או תיקייה פגומה אינן קובעות</summary>
    internal static Found Find(string id, IEnumerable<string> roots = null)
    {
        Found best = null;
        foreach (string root in roots ?? Roots())
            try
            {
                string p = Path.Combine(root, id); if (!Directory.Exists(p)) continue;
                foreach (string d in Directory.GetDirectories(p))
                    try
                    {
                        string f = Path.Combine(d, "manifest.json"); if (!File.Exists(f) || new FileInfo(f).Length > 1024 * 1024) continue; var m = HomePackage.Parse(File.ReadAllText(f));
                        if (string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase) && Version.TryParse(m.Version, out _) && (best == null || HomeForm.Newer(m.Version, best.Version))) best = new Found(m.Version, d);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException) { }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return best;
    }

    /// <summary>האם באוצריא כבר מותקנת הגרסה שבקובץ, או חדשה ממנה</summary>
    internal static bool Current(string package, IEnumerable<string> roots = null)
    {
        try { var m = HomePackage.Read(package); var f = Find(m.Id, roots); return f != null && !HomeForm.Newer(m.Version, f.Version); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException) { return false; }
    }

    internal static bool AllCurrent(string dir, IEnumerable<string> roots = null) => Directory.Exists(dir) && Directory.GetFiles(dir, "*.otzplugin") is { Length: > 0 } l && l.All(f => Current(f, roots));

    /// <summary>
    /// עותק של תוסף מאוצריא לחלון "אחת שאלתי", כדי שמה שעודכן באוצריא לא יוצע שוב לעדכון. רק תוספים מהרשימה שלנו, ורק קדימה בגרסה.
    /// הקורא אחראי לא לקרוא לזה בנעילה או כשיש סיסמה. מחזיר האם הועתק
    /// </summary>
    internal static bool Copy(string id, string have, string target, IEnumerable<string> roots = null)
    {
        var f = Find(id, roots); if (f == null || have != null && !HomeForm.Newer(f.Version, have)) return false;
        string dst = Path.Combine(target, id), tmp = dst + ".new"; if (Directory.Exists(tmp)) Directory.Delete(tmp, true); long sum = 0; int count = 0;
        void Walk(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (var x in new DirectoryInfo(from).EnumerateFileSystemInfos())
            {
                if ((x.Attributes & FileAttributes.ReparsePoint) != 0) continue; if (x is DirectoryInfo) { Walk(x.FullName, Path.Combine(to, x.Name)); continue; }
                if (++count > 20000 || (sum += ((FileInfo)x).Length) > 800L * 1024 * 1024) throw new InvalidDataException("התוסף גדול מדי"); File.Copy(x.FullName, Path.Combine(to, x.Name));
            }
        }
        try { Walk(f.Dir, tmp); if (HomePackage.Parse(File.ReadAllText(Path.Combine(tmp, "manifest.json"))).Id != id) return false; if (Directory.Exists(dst)) Directory.Delete(dst, true); Directory.Move(tmp, dst); return true; }
        finally { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); }
    }
}
