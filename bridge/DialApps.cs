using System.Diagnostics;
using System.Text;
using Microsoft.Win32;

namespace OtzariaBridge;

/// <summary>
/// תוכנות החיוג שבמחשב: מי שנרשם ב-Windows כמטפל ב-tel: (Capabilities\UrlAssociations). מ-1.0.17.
/// התוסף שולח מזהה מהרשימה, לא נתיב. המספר מנוקה מראש (CleanNumber) ולכן אינו יכול להוסיף פרמטרים לפקודה.
/// </summary>
public static class DialApps
{
    public sealed record App(string Id, string Name, string Command);

    public static List<App> List()
    {
        var l = new List<App>();
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
            foreach (string root in new[] { @"SOFTWARE\", @"SOFTWARE\WOW6432Node\" })
                try
                {
                    using var ra = hive.OpenSubKey(root + "RegisteredApplications");
                    foreach (string name in ra?.GetValueNames() ?? Array.Empty<string>())
                    {
                        if (ra!.GetValue(name) is not string path) continue;
                        using var cap = hive.OpenSubKey(path) ?? Registry.LocalMachine.OpenSubKey(path);
                        using var url = cap?.OpenSubKey("UrlAssociations");
                        if (url?.GetValue("tel") is not string prog || prog.Length == 0) continue;
                        using var cmd = Registry.ClassesRoot.OpenSubKey(prog + @"\shell\open\command");
                        if (cmd?.GetValue(null) is not string c || Split(c, "0").exe is not { Length: > 0 } exe || !File.Exists(Environment.ExpandEnvironmentVariables(exe))) continue; // יישומי חנות (בלי exe) נפתחים כברירת מחדל בלבד
                        string label = cap!.GetValue("ApplicationName") as string; if (string.IsNullOrWhiteSpace(label) || label.StartsWith("@")) label = name;
                        if (l.All(x => x.Id != prog)) l.Add(new App(prog, label, c));
                    }
                }
                catch (Exception ex) { Config.Log("dial apps: " + ex.GetType().Name); }
        return l;
    }

    /// <summary>פירוק פקודת הרישום לקובץ ולארגומנטים, עם tel: במקום %1</summary>
    internal static (string exe, string args) Split(string command, string number)
    {
        string c = (command ?? "").Trim(), exe, rest;
        if (c.StartsWith('"')) { int e = c.IndexOf('"', 1); if (e < 0) return ("", ""); exe = c[1..e]; rest = c[(e + 1)..]; }
        else { int e = c.IndexOf(".exe", StringComparison.OrdinalIgnoreCase); if (e < 0) return ("", ""); exe = c[..(e + 4)]; rest = c[(e + 4)..]; }
        string uri = "tel:" + number; rest = rest.Trim();
        rest = rest.Contains("%1") ? rest.Replace("%1", uri) : rest.Contains("%L", StringComparison.OrdinalIgnoreCase) ? rest.Replace("%L", uri, StringComparison.OrdinalIgnoreCase) : (rest + " \"" + uri + "\"").Trim();
        return (exe, rest);
    }

    public static void Start(App a, string number)
    {
        var (exe, args) = Split(a.Command, number);
        Process.Start(new ProcessStartInfo(Environment.ExpandEnvironmentVariables(exe), args) { UseShellExecute = false })?.Dispose();
    }
}
