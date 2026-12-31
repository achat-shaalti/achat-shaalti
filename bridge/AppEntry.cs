using Microsoft.Win32;

namespace OtzariaBridge;

/// <summary>
/// הרישום ב"אפליקציות מותקנות" של Windows. קובץ ההתקנה (Inno) רושם בעצמו; מי שהפעיל את הקובץ ישירות נשאר בלי רישום.
/// בכל עלייה: אם אין רישום, הגשר רושם את עצמו. אם יש, הוא מעדכן את מספר הגרסה, כי עדכון עצמי אינו עובר דרך Inno.
/// ההסרה משם עוברת באותה סיסמת נעילה (--uninstall-ui).
/// </summary>
internal static class AppEntry
{
    internal const string Root = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\", Inno = "{6F1C2B7E-4D0A-4B8E-9C53-0E2A7B5D91A4}_is1", Own = "OtzariaBridge";

    /// <summary>איזה מפתח לעדכן: של Inno אם קיים, ואם לא — שלנו</summary>
    internal static string KeyFor(bool inno) => Root + (inno ? Inno : Own);

    public static void Ensure()
    {
        try
        {
            if (!Installer.IsRunningFromInstallDir() && !Installer.ServiceOwnsRunningExe()) return; // הפעלה ניידת (--portable) אינה התקנה
            bool inno; using (var k = Registry.CurrentUser.OpenSubKey(Root + Inno)) inno = k?.GetValue("UninstallString") is string;
            using (var k = Registry.CurrentUser.CreateSubKey(KeyFor(inno)))
            {
                k.SetValue("DisplayVersion", Program.Version);
                var p = Program.Version.Split('.'); if (p.Length > 1 && int.TryParse(p[0], out int a) && int.TryParse(p[1], out int b)) { k.SetValue("VersionMajor", a, RegistryValueKind.DWord); k.SetValue("VersionMinor", b, RegistryValueKind.DWord); }
                if (inno) return;
                string exe = Installer.InstalledExe;
                k.SetValue("DisplayName", Program.AppName); k.SetValue("Publisher", Program.GemachName); k.SetValue("DisplayIcon", exe);
                k.SetValue("InstallLocation", Config.Dir); k.SetValue("UninstallString", "\"" + exe + "\" --uninstall-ui");
                k.SetValue("NoModify", 1, RegistryValueKind.DWord); k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                if (k.GetValue("InstallDate") == null) k.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
                try { k.SetValue("EstimatedSize", (int)(new FileInfo(exe).Length / 1024), RegistryValueKind.DWord); } catch (IOException) { }
            }
            // הותקן אחר כך גם דרך Inno: רישום אחד מספיק
            if (inno) Registry.CurrentUser.DeleteSubKeyTree(Root + Own, false);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException) { Config.Log("app entry: " + ex.GetType().Name); }
    }

    public static void Remove() { try { Registry.CurrentUser.DeleteSubKeyTree(Root + Own, false); } catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { Config.Log("app entry: " + ex.GetType().Name); } }

    /// <summary>הסרה מתוך "אפליקציות מותקנות": אישור, וסיסמה אם הוגדרה</summary>
    public static int UninstallUi()
    {
        Application.EnableVisualStyles();
        var opt = Lang.En ? 0 : MessageBoxOptions.RtlReading | MessageBoxOptions.RightAlign; string name = Lang.T(Program.AppName, Program.AppNameEn);
        if (MessageBox.Show(Lang.T("להסיר את ״אחת שאלתי״ מהמחשב? ההגדרות שלה יימחקו. ההקלטות שבתיקיית המסמכים נשארות.", "Remove Achat Sha'alti from this computer? Its settings are deleted. Recordings in Documents are kept."), name, MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2, opt) != DialogResult.OK) return 1;
        string pw = "";
        if (Kiosk.PasswordConfigured) { using var f = new ExitPasswordForm(Lang.T("הסרת אחת שאלתי", "Remove Achat Sha'alti")); if (f.ShowDialog() != DialogResult.OK) return 1; pw = f.Password; }
        string err = Installer.Uninstall(pw);
        MessageBox.Show(err ?? Lang.T("״אחת שאלתי״ הוסרה.", "Achat Sha'alti was removed."), name, MessageBoxButtons.OK, err == null ? MessageBoxIcon.Information : MessageBoxIcon.Warning, MessageBoxDefaultButton.Button1, opt);
        return err == null ? 0 : 2;
    }
}
