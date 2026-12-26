using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OtzariaBridge;

/// <summary>
/// צלצול ונעילה לפי בקשת תוסף שהמנהל אישר (#467, "אברך": חובות לימוד).
/// WHY: ‏/kiosk/enable דורש סיסמה בכל הפעלה, ולכן תוסף לא יכול לנעול מעצמו. כאן המנהל מאשר פעם אחת בחלון של הגשר, עם סיסמת
/// הנעילה, והתוסף מקבל מפתח הרשאה (grant) נפרד מהצימוד. ההרשאה מצומצמת:
///  - משחררת רק נעילה שהופעלה דרכה (kiosk.activatedBy = "study"). נעילה ידנית, מתוזמנת או מוקשחת לא מושפעת.
///  - הנעילה תמיד קצובה (עד 60 דקות) והתוסף מאריך אותה. תוסף שהוסר או קרס — המחשב נפתח מעצמו.
///  - ביטול בסיסמה, בקוד שחזור או בקיצור החירום מפסיק את האכיפה עד למחרת ב-4:00.
///  - בשבת וביום טוב, ומחצות היום של הערב, אין נעילה ואין צלצול, ונעילה פעילה משתחררת.
/// זו נעילה רכה, גם כשרכיב ההקשחה מותקן: השירות נועל רק בסיסמה.
/// </summary>
public static class StudyApi
{
    private const string KGrants = "study.grants.json", KUntil = "study.until", KSkip = "study.skipUntil", KReason = "study.reason";
    public const string By = "study";
    private static readonly object Gate = new();
    private static readonly SemaphoreSlim OneDialog = new(1, 1);
    private static DateTime _nextDialogAt = DateTime.MinValue;
    private static System.Threading.Timer _timer;
    private static bool _locked; // הנעילה הנוכחית הופעלה מכאן

    public static void Register()
    {
        Server.Route("/study/status", b => Status(b.Str("grant")));
        Server.Route("/study/grant", GrantAsync);
        Server.Route("/study/revoke", Revoke);
        Server.Route("/study/lock", Lock);
        Server.Route("/study/unlock", Unlock);
        Server.Route("/study/ring", Ring);
        Server.Route("/study/ring/stop", _ => { Bell.Stop(); return new { ok = true }; });
    }

    /// <summary>אחרי Kiosk.RestoreOnStartup: נעילת לימוד שנשמרה לפני כיבוי ממשיכה עד הזמן שנקבע לה</summary>
    public static void Start()
    {
        _locked = Kiosk.IsActive && Kiosk.ActivatedBy == By;
        _timer ??= new System.Threading.Timer(_ => { try { Tick(); } catch (Exception ex) { Config.Log("study: " + ex.Message); } }, null, 2000, 3000);
    }

    /// <summary>נעילת לימוד פעילה — סנכרון רכיב ההקשחה לא משחרר אותה (הוא לא מכיר אותה)</summary>
    public static bool Active => _locked && Kiosk.IsActive && Kiosk.ActivatedBy == By;

    // ---------- שבת ויום טוב ----------

    private static readonly HebrewCalendar Heb = new();

    /// <summary>שבת או יום טוב. חודשים לפי HebrewCalendar: תשרי = 1, ומניסן והלאה תלוי בשנה מעוברת</summary>
    public static bool IsHoly(DateTime d, bool diaspora)
    {
        if (d.DayOfWeek == DayOfWeek.Saturday) return true;
        int m = Heb.GetMonth(d), day = Heb.GetDayOfMonth(d), leap = Heb.IsLeapYear(Heb.GetYear(d)) ? 1 : 0;
        if (m == 1) return day is 1 or 2 or 10 or 15 or 22 || (diaspora && (day == 16 || day == 23));
        if (m == 7 + leap) return day is 15 or 21 || (diaspora && (day == 16 || day == 22));
        if (m == 9 + leap) return day == 6 || (diaspora && day == 7);
        return false;
    }

    /// <summary>
    /// אין אכיפה: מ-12:00 בערב שבת או חג ועד 21:00 במוצאי היום (בחו"ל עד חצות). WHY: טווח רחב בכוונה ובלי תלות במיקום,
    /// כדי שהמחשב לא יצלצל ולא ייפתח או יינעל בשבת גם כשהמיקום או אזור הזמן לא הוגדרו נכון
    /// </summary>
    public static bool Quiet(DateTime now, bool diaspora)
    {
        if (IsHoly(now.Date.AddDays(1), diaspora) && now.Hour >= 12) return true;
        return IsHoly(now.Date, diaspora) && (diaspora || now.Hour < 21);
    }

    private static bool QuietNow => Quiet(DateTime.Now, Config.Get("kiosk.zmanimDiaspora", false));

    /// <summary>עד מתי האכיפה מושהית אחרי ביטול ידני: 4:00 הבאה</summary>
    public static DateTime SkipEnd(DateTime now) => now.Hour < 4 ? now.Date.AddHours(4) : now.Date.AddDays(1).AddHours(4);

    /// <summary>משך הנעילה: 1–60 דקות. התוסף מאריך כל עוד יש חוב</summary>
    public static int ClampMinutes(long m) => (int)Math.Clamp(m, 1, 60);

    // ---------- הרשאות ----------

    private static JsonArray Grants()
    {
        try { return JsonNode.Parse(Config.Get<string>(KGrants, null) ?? "[]") as JsonArray ?? new JsonArray(); } catch { return new JsonArray(); }
    }

    private static string Sha(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s ?? "")));
    private static string Canon(JsonObject g) => "study|" + g["client"] + "|" + g["hash"];

    private static JsonObject Find(string grant)
    {
        if (string.IsNullOrEmpty(grant) || grant.Length < 32) return null;
        byte[] h = Encoding.ASCII.GetBytes(Sha(grant));
        lock (Gate)
            foreach (var g in Grants().OfType<JsonObject>())
            {
                byte[] e = Encoding.ASCII.GetBytes(g["hash"]?.ToString() ?? "");
                if (e.Length != h.Length || !CryptographicOperations.FixedTimeEquals(e, h)) continue;
                // כמו בצימוד: כשרכיב ההקשחה אוכף חתימות, רשומה שנוספה ידנית לקובץ ההגדרות לא מתקבלת
                if (ConfigSeal.Enforced && !(g["sig"]?.ToString() is { Length: > 0 } sig && ConfigSeal.Verify(Canon(g), sig))) return null;
                return g;
            }
        return null;
    }

    private static JsonObject Need(string grant) =>
        Find(grant) ?? throw new BridgeException("no_grant", "התוסף אינו מורשה לנעול את המחשב. יש לאשר זאת בחלון של אחת שאלתי, עם סיסמת הנעילה", 403);

    private static async Task<object> GrantAsync(JsonElement b)
    {
        string client = b.Req("client").Trim(), name = new string((b.Str("name") ?? client).Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (client.Length > 60 || client.Any(char.IsControl)) throw BridgeException.BadRequest("שדה client לא תקין");
        if (name.Length > 60) name = name[..60];
        if (!Kiosk.StudyHasPassword) throw new BridgeException("no_password", "יש להגדיר קודם סיסמת נעילה: תוסף הגדרות מערכת, לשונית נעילה", 409);
        if (!PackG.RecoverySaved) throw new BridgeException("no_recovery", "יש לשמור קודם את קוד השחזור: תוסף הגדרות מערכת, לשונית נעילה", 409);
        if (!await OneDialog.WaitAsync(0)) throw new BridgeException("busy", "חלון אישור אחר כבר פתוח במחשב", 409);
        try
        {
            if (DateTime.UtcNow < _nextDialogAt) throw new BridgeException("too_many", "בקשות תכופות מדי. נסו שוב בעוד רגע", 429);
            _nextDialogAt = DateTime.UtcNow.AddSeconds(10);
            bool ok = await PairDialog.AskAsync(name, true,
                Lang.T("הרשאה לנעול את המחשב", "Permission to lock the computer"),
                Lang.T($"התוסף \"{name}\" מבקש רשות לנעול את המחשב כשחובת הלימוד לא הושלמה, ולפתוח אותו כשהושלמה.\n\nבזמן הנעילה נפתחות רק אוצריא והתוכנות המותרות. אפשר תמיד לפתוח בסיסמה או בקוד השחזור. בשבת וביום טוב אין נעילה.",
                       $"The plugin \"{name}\" asks to lock the computer while the study quota is incomplete, and to unlock it once complete.\n\nThe lock password and the recovery code always work. There is no locking on Shabbat and Yom Tov."),
                Lang.T("סיסמת הנעילה:", "Lock password:"));
            if (!ok) throw BridgeException.Forbidden("הבקשה נדחתה במחשב");
            string grant = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            var g = new JsonObject { ["client"] = client, ["name"] = name, ["hash"] = Sha(grant), ["created"] = DateTime.Now.ToString("s") };
            string sig = ConfigSeal.Sign(Canon(g));
            if (sig != null) g["sig"] = sig;
            else if (ConfigSeal.Enforced) throw new BridgeException("unsupported", "רכיב ההקשחה אינו זמין לחתימת ההרשאה", 503);
            lock (Gate)
            {
                var a = new JsonArray(Grants().OfType<JsonObject>().Where(x => x["client"]?.ToString() != client).Select(x => (JsonNode)x.DeepClone()).ToArray()) { g };
                Config.Set(KGrants, a.ToJsonString());
                Config.Save();
            }
            AdminLog.Add("הרשאת נעילה לפי לימוד: " + name);
            return new { grant };
        }
        finally { OneDialog.Release(); }
    }

    /// <summary>ביטול ההרשאה. בזמן נעילה דורש סיסמה, אחרת ביטול ההרשאה היה דרך לצאת ממנה</summary>
    private static object Revoke(JsonElement b)
    {
        var g = Need(b.Str("grant"));
        if (Kiosk.IsActive) Kiosk.RequirePassword(b.Str("password"));
        string hash = g["hash"]?.ToString();
        lock (Gate)
        {
            Config.Set(KGrants, new JsonArray(Grants().OfType<JsonObject>().Where(x => x["hash"]?.ToString() != hash).Select(x => (JsonNode)x.DeepClone()).ToArray()).ToJsonString());
            Config.Save();
        }
        if (Active) ReleaseMine("ההרשאה בוטלה");
        return new { ok = true };
    }

    // ---------- נעילה ----------

    private static DateTime? Time(string key) =>
        DateTime.TryParse(Config.Get<string>(key, null), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var d) ? d : null;

    private static object Status(string grant) => new
    {
        granted = Find(grant) != null,
        hasPassword = Kiosk.StudyHasPassword,
        recoverySaved = PackG.RecoverySaved,
        otzariaFound = File.Exists(Kiosk.OtzariaPath() ?? ""),
        locked = Kiosk.IsActive,
        byStudy = Active,
        until = Active ? Time(KUntil)?.ToString("s") ?? "" : "",
        reason = Active ? Config.Get<string>(KReason, "") : "",
        skipUntil = Time(KSkip) is { } s && s > DateTime.Now ? s.ToString("s") : "",
        quiet = QuietNow,
        ringing = Bell.Ringing,
    };

    private static object Lock(JsonElement b)
    {
        string grant = b.Str("grant");
        var g = Need(grant);
        if (QuietNow) throw new BridgeException("quiet", "אין נעילה בשבת, ביום טוב ובערבם מהצהריים", 409);
        if (Time(KSkip) is { } skip && skip > DateTime.Now) throw new BridgeException("skipped", "הנעילה בוטלה בסיסמה, ותחזור לפעול מחר", 409);
        string reason = new string((b.Str("reason") ?? "").Where(c => !char.IsControl(c)).ToArray());
        if (reason.Length > 200) reason = reason[..200];
        lock (Gate)
        {
            // נעילה אחרת (ידנית, מתוזמנת או מוקשחת) כבר פעילה: לא נוגעים בה
            if (Kiosk.IsActive && !Active) return Status(grant);
            Config.Set(KUntil, DateTime.Now.AddMinutes(ClampMinutes(b.Long("minutes", 15))).ToString("o"));
            Config.Set(KReason, reason);
            if (Active) { Config.Save(); return Status(grant); }
            Kiosk.StudyLock();
            _locked = true;
        }
        Config.Log("study: המחשב ננעל לבקשת " + g["client"]);
        Tray.Notify(Program.AppName, reason.Length > 0 ? reason : Lang.T("המחשב נעול עד להשלמת הלימוד", "Locked until the study quota is complete"));
        return Status(grant);
    }

    private static object Unlock(JsonElement b)
    {
        Need(b.Str("grant"));
        if (Active) ReleaseMine("הלימוד הושלם");
        return Status(b.Str("grant"));
    }

    private static void ReleaseMine(string why)
    {
        lock (Gate)
        {
            if (!Active) return;
            _locked = false;
            Config.Set(KUntil, "");
            Config.Log("study: הנעילה משתחררת — " + why);
            Kiosk.StudyRelease();
        }
    }

    private static void Tick()
    {
        if (QuietNow && Bell.Ringing) Bell.Stop();
        if (!_locked) return;
        if (!Kiosk.IsActive)
        {
            if (Kiosk.TempUnlockSecondsLeft() > 0) return; // פתיחה זמנית: הנעילה תחזור בסופה
            // שוחרר בסיסמה, בקוד שחזור או בקיצור החירום — לא נועלים שוב היום
            _locked = false;
            Config.Set(KSkip, SkipEnd(DateTime.Now).ToString("o"));
            Config.Set(KUntil, "");
            Config.Save();
            Config.Log("study: הנעילה בוטלה ידנית — האכיפה מושהית עד מחר");
            return;
        }
        if (Kiosk.ActivatedBy != By || HardLock.ServiceActive) { _locked = false; return; } // נעילה אחרת לקחה פיקוד
        if (QuietNow) ReleaseMine("שבת או יום טוב");
        else if (Time(KUntil) is not { } u || u <= DateTime.Now || u > DateTime.Now.AddMinutes(61)) ReleaseMine("הזמן הסתיים והתוסף לא האריך");
    }

    // ---------- צלצול ----------

    private static object Ring(JsonElement b)
    {
        if (QuietNow) throw new BridgeException("quiet", "אין צלצול בשבת, ביום טוב ובערבם מהצהריים", 409);
        int secs = (int)Math.Clamp(b.Long("seconds", 6), 1, 30);
        int? vol = b.Num("volume") is { } v ? (int)Math.Clamp(Math.Round(v), 0, 100) : null;
        return new { ringing = Bell.Play(secs, vol) };
    }
}

/// <summary>צלצול חד: פעמון כפול שנוצר בזיכרון. עוצמת הקול מוגברת רק לזמן הצלצול, וחוזרת למה שהייתה</summary>
public static class Bell
{
    private static readonly object Gate = new();
    private static CancellationTokenSource _cts;
    public static bool Ringing { get { lock (Gate) return _cts != null; } }

    /// <summary>WAV ‏(PCM 16 ביט, מונו): שני צלילים לסירוגין, 0.2 שנייה כל אחד</summary>
    public static byte[] Wave(int seconds)
    {
        const int rate = 22050;
        int n = rate * Math.Clamp(seconds, 1, 30);
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, Encoding.ASCII, true))
        {
            w.Write("RIFF"u8); w.Write(36 + n * 2); w.Write("WAVE"u8); w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1);
            w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16); w.Write("data"u8); w.Write(n * 2);
            for (int i = 0; i < n; i++)
            {
                double t = (double)i / rate, step = t % 0.2, f = (int)(t / 0.2) % 2 == 0 ? 1960 : 2470;
                bool pause = t % 1.6 >= 1.2; // 1.2 שניות צלצול, 0.4 שקט
                double env = pause ? 0 : Math.Min(1, step / 0.004) * Math.Exp(-step * 5);
                double s = Math.Sin(2 * Math.PI * f * t) * 0.7 + Math.Sin(2 * Math.PI * f * 2.4 * t) * 0.3;
                w.Write((short)(s * env * 30000));
            }
        }
        return ms.ToArray();
    }

    public static bool Play(int seconds, int? volume)
    {
        CancellationTokenSource cts;
        lock (Gate) { if (_cts != null) return true; _cts = cts = new CancellationTokenSource(); }
        SafeTask.Run(async () =>
        {
            int? oldVol = null; bool? oldMute = null;
            try
            {
                if (volume is { } v)
                    try
                    {
                        var cur = JsonSerializer.SerializeToElement(Audio.Get(), Server.Json);
                        oldVol = (int?)cur.Num("volume"); oldMute = cur.BoolOpt("muted");
                        if (oldVol is { } o && o >= v && oldMute == false) { oldVol = null; oldMute = null; } else Audio.Set(Math.Max(v, oldVol ?? 0), false);
                    }
                    catch (Exception ex) { Config.Log("bell volume: " + ex.Message); }
                using var player = new System.Media.SoundPlayer(new MemoryStream(Wave(seconds)));
                player.Load();
                player.Play();
                try { await Task.Delay(seconds * 1000, cts.Token); } catch (OperationCanceledException) { }
                player.Stop();
            }
            catch (Exception ex) { Config.Log("bell: " + ex.Message); }
            finally
            {
                if (oldVol != null || oldMute != null) try { Audio.Set(oldVol, oldMute); } catch (Exception ex) { Config.Log("bell volume restore: " + ex.Message); }
                lock (Gate) { _cts = null; }
                cts.Dispose();
            }
        });
        return true;
    }

    public static void Stop() { lock (Gate) _cts?.Cancel(); }
}

/// <summary>הגישה של StudyApi להפעלה ולשחרור הפנימיים של הנעילה</summary>
public static partial class Kiosk
{
    internal static bool StudyHasPassword => HasPassword;
    internal static string ActivatedBy => Config.Get<string>("kiosk.activatedBy", "manual");

    /// <summary>נעילה רכה לבקשת תוסף מורשה. אותם תנאים כמו בהפעלה ידנית, בלי סיסמה (ההרשאה ניתנה בסיסמה)</summary>
    internal static void StudyLock()
    {
        if (!HasPassword || !PackG.RecoverySaved) throw BridgeException.BadRequest("אין סיסמת נעילה או שקוד השחזור לא נשמר");
        if (TempUnlockSecondsLeft() > 0 || TempUnlockPendingLocal) throw new BridgeException("temp_unlock", "המחשב פתוח זמנית", 409);
        string otz = OtzariaPath();
        if (string.IsNullOrEmpty(otz) || !File.Exists(otz)) throw BridgeException.BadRequest("לא נמצאה תוכנת אוצריא. יש להגדיר אותה בהגדרות הנעילה");
        Config.Set("kiosk.activatedBy", StudyApi.By);
        Config.Set("kiosk.active", true);
        Config.Save();
        try { Apply(); } catch { Release(); throw; }
        Config.Set("kiosk.confirmed", true);
        Config.Save();
    }

    internal static void StudyRelease() { if (ActivatedBy == StudyApi.By && !HardLock.ServiceActive) Release(keepStrict: true); }
}
