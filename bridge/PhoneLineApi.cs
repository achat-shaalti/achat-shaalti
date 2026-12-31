using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace OtzariaBridge;

/// <summary>
/// שיחה ישירה דרך הטלפון ב-Bluetooth, בלי "קישור לטלפון": המחשב הוא הדיבורית, והקול ברמקול ובמיקרופון שלו.
/// את השיחות מנהל רכיב נפרד, OtzariaPhoneLine.exe, שמבוסס על "דיבורית" של @YAHBDK (Apache 2.0, ר' phone-line/NOTICE).
/// WHY רכיב נפרד: Windows מתיר את PhoneLineTransportDevice רק לתוכנה שיש לה זהות חבילה (AppxManifest). בלי זהות: Access Denied.
/// WHY לא נוגעים במצב מפתח: רישום חבילה לא חתומה דורש אותו, וזו הגדרת אבטחה של המחשב. פותחים למשתמש את המסך, והוא מחליט.
/// </summary>
public static class PhoneLineApi
{
    private const string KAllowed = "phoneline.allowed", KPhone = "phoneline.id", KReleased = "phoneline.released", Alias = "OtzariaPhoneLine.exe", Package = "OtzariaBridge.PhoneLine";
    private static readonly string[] Files = { "HfpBridge.exe", "AppxManifest.xml", "logo.png" };
    private static readonly SemaphoreSlim One = new(1, 1);
    private static DateTime _nextDialogAt = DateTime.MinValue;

    public static void Register()
    {
        Server.Route("/phone/line/status", _ => Status());
        Server.Route("/phone/line/setup", Setup);
        Server.Route("/phone/line/settings", b => { NotLocked(); OpenSettings(b.Str("page")); return new { opened = true }; });
        Server.Route("/phone/line/remove", async _ => { NotLocked(); PhoneLine.Kill(); await PowerShell("Get-AppxPackage " + Package + " | Remove-AppxPackage"); Config.Set(KAllowed, false); Config.Save(); return Status(); });
        Server.Route("/phone/line/connect", async b => { NotLocked(); if (b.Bool("auto") && Released) return Status(); await Connect(b.Str("id")); return Status(); });
        Server.Route("/phone/line/dial", Dial);
        Server.Route("/phone/line/answer", b => { if (b.Bool("pc", true)) PhoneLine.Own(); return Command("answer"); });
        Server.Route("/phone/line/hold", b => Command(b.Bool("on", true) ? "park" : "resume held"));
        // שיחה שהתחילה או נענתה בטלפון עצמו: הקול נשאר בו, ולא קופץ למחשב
        Server.Route("/phone/line/prefs", b => { if (b.ValueKind == JsonValueKind.Object && b.TryGetProperty("stay", out var v) && (v.ValueKind is JsonValueKind.True or JsonValueKind.False)) { Config.Set(PhoneLine.KStay, b.Bool("stay", true)); Config.Save(); } return new { stay = Config.Get(PhoneLine.KStay, true) }; });
        Server.Route("/phone/line/end", _ => Command("end"));
        Server.Route("/phone/line/mute", b => Command(b.Bool("on", true) ? "mute" : "unmute"));
        Server.Route("/phone/line/sound", b => Command(b.Bool("pc", true) ? "topc" : "tophone"));
        Server.Route("/phone/line/key", b =>
        {
            string k = b.Req("key");
            if (k.Length != 1 || !"0123456789*#".Contains(k)) throw BridgeException.BadRequest("מקש לא תקין");
            return Command("dtmf " + k);
        });
    }

    private static string Folder => Path.Combine(Config.Dir, "phone-line");
    private static string AliasPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", Alias);
    private static void NotLocked() { if (Kiosk.IsActive) throw new BridgeException("locked", "המחשב נעול על אוצריא. הפעולה אינה זמינה בזמן נעילה", 423); }
    // הכינוי הוא נקודת ניתוב מיוחדת של Windows, ו-File.Exists לא תמיד רואה אותה
    private static bool Installed() { try { File.GetAttributes(AliasPath); return true; } catch { return false; } }

    private static int Lm(string path, string name)
    {
        try { using var b = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64); using var k = b.OpenSubKey(path); return Convert.ToInt32(k?.GetValue(name) ?? 0); }
        catch { return 0; }
    }

    /// <summary>מה חסר לחיוג ישיר: windows (ישן מדי) / windows_bug (עדכון שקלקל) / devmode / setup / ריק = מוכן</summary>
    public static string Missing(int build, int ubr, bool dev, bool installed) =>
        build < 20348 ? "windows" : build is 26100 or 26200 or 26300 && ubr is >= 10248 and < 10253 ? "windows_bug" : installed ? "" : !dev ? "devmode" : "setup";

    internal static string MissingNow() => Missing(Environment.OSVersion.Version.Build, Lm(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "UBR"),
        Lm(@"SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock", "AllowDevelopmentWithoutDevLicense") == 1, Installed());

    private static object Status()
    {
        var c = PhoneLine.State();
        string m = MissingNow();
        return new { ready = m.Length == 0, missing = m, connected = c.Connected, phone = c.Name, call = c.Call, number = c.Number, direction = c.Direction, seconds = c.Seconds, muted = c.Muted, onPc = c.OnPc, own = PhoneLine.IsOwn, released = Released, auto = PhoneAuto.Handling, hold = HoldSound.Kind };
    }

    private static void OpenSettings(string page)
    {
        string uri = page switch { "devmode" => "ms-settings:developers", "privacy" => "ms-settings:privacy-phonecalls", "update" => "ms-settings:windowsupdate", "bluetooth" => "ms-settings:bluetooth", _ => throw BridgeException.BadRequest("מסך לא מוכר") };
        Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true })?.Dispose();
    }

    private static async Task<object> Setup(JsonElement _)
    {
        NotLocked();
        string m = MissingNow();
        if (m is "windows" or "windows_bug" or "devmode") throw Need(m);
        if (!await One.WaitAsync(0)) throw new BridgeException("busy", "ההתקנה כבר מתבצעת", 409);
        try
        {
            await Allow();
            PhoneLine.Kill();
            Directory.CreateDirectory(Folder);
            var asm = typeof(PhoneLineApi).Assembly;
            foreach (string f in Files)
            {
                using var s = asm.GetManifestResourceStream("phoneline." + f) ?? throw new BridgeException("no_component", "רכיב השיחות חסר בגרסה הזו", 501);
                using var o = File.Create(Path.Combine(Folder, f));
                s.CopyTo(o);
            }
            string err = await PowerShell("Get-AppxPackage " + Package + " | Remove-AppxPackage; Add-AppxPackage -Register (Join-Path $env:OB_DIR 'AppxManifest.xml') -ForceTargetApplicationShutdown -ErrorAction Stop");
            if (err.Length > 0)
            {
                Config.Log("phone-line setup: " + err);
                if (err.Contains("80073d0a", StringComparison.OrdinalIgnoreCase)) throw new BridgeException("firewall_off", "שירות חומת האש של Windows כבוי, ובלעדיו אי אפשר להתקין את רכיב השיחות. מפעילים אותו ב״שירותים״ ומנסים שוב", 409);
                throw new BridgeException("setup_failed", "Windows לא התקין את רכיב השיחות. מפעילים מחדש את המחשב ומנסים שוב", 409);
            }
            return Status();
        }
        finally { One.Release(); }
    }

    private static BridgeException Need(string m) => m switch
    {
        "windows" => new("old_windows", "לשיחה ישירה דרך המחשב צריך Windows 11", 409),
        "windows_bug" => new("windows_bug", "בגרסת Windows שבמחשב יש תקלה בשיחות Bluetooth. מעדכנים את Windows ומנסים שוב", 409),
        "devmode" => new("devmode", "לשיחה ישירה צריך להפעיל ב-Windows את ״מצב מפתח״ (הגדרות, מערכת, למפתחים)", 409),
        _ => new("not_setup", "רכיב השיחות עוד לא הותקן", 409),
    };

    private static async Task Allow()
    {
        if (Config.Get(KAllowed, false)) return;
        if (DateTime.UtcNow < _nextDialogAt) throw new BridgeException("too_many", "בקשות תכופות מדי. נסו שוב בעוד רגע", 429);
        _nextDialogAt = DateTime.UtcNow.AddSeconds(10);
        bool ok = await PairDialog.AskAsync("אברך", false,
            Lang.T("שיחות דרך המחשב", "Calls through the computer"),
            Lang.T("התוסף \"אברך\" מבקש לחייג ולנהל שיחות דרך הטלפון המצומד. המחשב יתחבר לטלפון כמו דיבורית, ויותקן רכיב קטן ששייך לאחת שאלתי.\n\nהשיחות יוצאות מהקו שלכם, ובעלות הרגילה של הקו.",
                   "The \"Avrech\" plugin asks to dial and manage calls through the paired phone. The computer connects to it like a hands-free kit, and a small component is installed.\n\nCalls use your own line, at its usual cost."));
        if (!ok) throw BridgeException.Forbidden("הבקשה נדחתה במחשב");
        Config.Set(KAllowed, true);
        Config.Save();
    }

    /// <summary>חיבור לטלפון השמור, למענה האוטומטי. בלי חלונות: רק אם השיחות כבר אושרו והרכיב מוכן</summary>
    /// <remarks>ניסיון שקט אחד, לכל היותר כל שלוש דקות, גם כשכמה רכיבים מבקשים</remarks>
    internal static async Task AutoConnect()
    {
        if (Released || DateTime.UtcNow < _nextAuto || Kiosk.IsActive || !Config.Get(KAllowed, false) || MissingNow().Length > 0 || Config.Get(KPhone, "").Length == 0) return;
        _nextAuto = DateTime.UtcNow.AddMinutes(3);
        try { await Connect(null, true); } catch (BridgeException) { }
    }
    private static DateTime _nextAuto = DateTime.MinValue;

    /// <summary>המשתמש שחרר את הטלפון לתוכנה אחרת. לא מתחברים מעצמנו עד שהוא מתחבר או מחייג מכאן</summary>
    internal static bool Released => Config.Get(KReleased, false);

    /// <summary>
    /// שחרור הטלפון. WHY: רכיב השיחות נרשם ב-Windows כדיבורית של הטלפון, והרישום נשאר גם אחרי סגירתו. תוכנה אחרת שמבקשת
    /// להיות הדיבורית (למשל "הטלפון במחשב") אינה מקבלת אותו. הפקודה forget מבטלת את הרישום עצמו, לא רק את החיבור.
    /// </summary>
    internal static async Task Release()
    {
        if (PhoneLine.State().Call.Length > 0) throw new BridgeException("in_call", "מתנהלת שיחה. מסיימים אותה ומשחררים", 409);
        Config.Set(KReleased, true); Config.Save();
        string id = Config.Get(KPhone, "");
        if (id.Length == 0 || !Installed()) return; // הרכיב לא מותקן, או שמעולם לא התחבר: אין מה לשחרר
        string r;
        try { PhoneLine.Ensure(AliasPath); r = await PhoneLine.Ask("forget " + id, "forget", 40); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException) { r = ex.GetType().Name; }
        PhoneLine.Kill();
        if (r == "Succeeded") return;
        Diag.Add("line", "forget " + r); Config.Log("phone-line forget: " + r);
        throw new BridgeException("release_failed", "Windows לא ביטל את הרישום של הטלפון. סוגרים את ״אחת שאלתי״ מהמגש ומנסים בתוכנה השנייה", 409);
    }

    private static async Task Connect(string id, bool quiet = false)
    {
        if (!quiet && Released) { Config.Set(KReleased, false); Config.Save(); }
        string m = MissingNow();
        if (m.Length > 0) throw Need(m);
        await Allow();
        if (PhoneLine.State().Connected && string.IsNullOrEmpty(id)) return;
        if (!await One.WaitAsync(0)) throw new BridgeException("busy", "כבר מתבצע חיבור לטלפון", 409);
        try
        {
            PhoneLine.Ensure(AliasPath);
            var found = await PhoneLine.List();
            if (found.Count == 0) throw new BridgeException("not_paired", "לא נמצא טלפון מצומד למחשב. מצמדים אותו בהגדרות ה־Bluetooth של Windows", 409);
            string saved = Config.Get(KPhone, "");
            var pick = !string.IsNullOrEmpty(id) ? found.FirstOrDefault(d => d.Id.Contains(id, StringComparison.OrdinalIgnoreCase)) : found.FirstOrDefault(d => d.Id == saved) ?? (found.Count == 1 ? found[0] : null);
            if (pick == null) throw new BridgeException("choose_phone", "יש כמה טלפונים מצומדים. בוחרים באיזה להשתמש", 409);
            string why = await PhoneLine.Connect(pick.Id, pick.Name, quiet);
            if (why.Length > 0)
            {
                Config.Log("phone-line connect: " + why); if (!quiet) Diag.Add("line", "connect " + why);
                throw why switch
                {
                    "WindowsBug" => Need("windows_bug"),
                    "PrivacyPhoneCalls" => new BridgeException("privacy", "ב־Windows חסומה הגישה לשיחות טלפון. מאפשרים אותה בהגדרות, פרטיות, שיחות טלפון", 409),
                    _ => new BridgeException("phone_far", "אין חיבור לטלפון. בודקים שה־Bluetooth פועל בו, ושהוא קרוב למחשב", 409),
                };
            }
            Config.Set(KPhone, pick.Id);
            Config.Save();
        }
        finally { One.Release(); }
    }

    private static async Task<object> Dial(JsonElement b)
    {
        NotLocked();
        string n = ChavrutaApi.CleanNumber(b.Req("number")) ?? throw BridgeException.BadRequest("מספר הטלפון אינו תקין");
        await Connect(null);
        if (PhoneLine.State().Call.Length > 0) throw new BridgeException("in_call", "כבר מתנהלת שיחה", 409);
        PhoneLine.Own();
        string r = await PhoneLine.Ask("dial " + n, "dial");
        if (r != "Succeeded") { PhoneLine.Own(false); Config.Log("phone-line dial: " + r); throw new BridgeException("dial_failed", "הטלפון לא הוציא את השיחה. בודקים שיש קליטה ומנסים שוב", 409); }
        return Status();
    }

    private static async Task<object> Command(string cmd)
    {
        NotLocked();
        if (PhoneLine.State().Call.Length == 0) throw new BridgeException("no_call", "אין עכשיו שיחה", 409);
        string word = cmd.Split(' ')[0];
        string r = await PhoneLine.Ask(cmd, word);
        if (r != "Succeeded") { Config.Log("phone-line " + word + ": " + r); Diag.Add("line", word + " " + r); throw new BridgeException("refused", "הטלפון לא ביצע את הפעולה", 409); }
        return Status();
    }

    /// <summary>מריץ פקודה קבועה מהקוד (בלי קלט מהתוסף). ריק = הצליח</summary>
    private static async Task<string> PowerShell(string script)
    {
        string exe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        var si = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8 };
        foreach (string a in new[] { "-NoProfile", "-NonInteractive", "-Command", "[Console]::OutputEncoding=[Text.Encoding]::UTF8; try{" + script + "}catch{Write-Output $_.Exception.Message; exit 1}" }) si.ArgumentList.Add(a);
        si.Environment["OB_DIR"] = Folder;
        using var p = Process.Start(si);
        var read = p.StandardOutput.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } return "timeout"; }
        string text = (await read).Trim();
        return p.ExitCode == 0 ? "" : text.Length > 0 ? text : "exit " + p.ExitCode;
    }
}

/// <summary>הצד של הגשר מול הרכיב: פקודות בשורות, אירועי JSON בשורות. סגירת הגשר סוגרת את הרכיב (סוף הקלט)</summary>
public static class PhoneLine
{
    public sealed record Device(string Id, string Name);
    public sealed record Snapshot(bool Connected, string Name, string Call, string Number, string Direction, int Seconds, bool Muted, bool OnPc);

    private static readonly object Gate = new();
    private static readonly List<Device> Found = new();
    private static readonly Dictionary<string, TaskCompletionSource<string>> Waiting = new();
    private static Process _p;
    private static bool _connected, _muted, _onPc, _own, _stayed;
    internal const string KStay = "phoneline.stay";
    /// <summary>השיחה חויגה או נענתה מהמחשב, ולכן הקול שלה במחשב</summary>
    public static void Own(bool on = true) { lock (Gate) _own = on; }
    public static bool IsOwn { get { lock (Gate) return _own; } }
    /// <summary>האם להשאיר עכשיו את הקול בטלפון: רק פעם אחת לשיחה, כדי שהמשתמש יוכל להעביר אותה למחשב אחר כך</summary>
    public static bool KeepOnPhone(string status, bool own, bool done, bool stay) => stay && !own && !done && (status is "Dialing" or "Talking");
    private static string _name = "", _call = "", _number = "", _dir = "";
    private static DateTime _talkAt = DateTime.MinValue;

    public static Snapshot State()
    {
        lock (Gate) return new(_connected, _name, _call, _number, _dir, _talkAt == DateTime.MinValue ? 0 : (int)(DateTime.UtcNow - _talkAt).TotalSeconds, _muted, _onPc);
    }

    public static void Ensure(string exe)
    {
        lock (Gate)
        {
            if (_p != null && !_p.HasExited) return;
            Reset();
            var si = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, StandardOutputEncoding = new UTF8Encoding(false), StandardInputEncoding = new UTF8Encoding(false) };
            var p = _p = Process.Start(si) ?? throw new BridgeException("setup_failed", "רכיב השיחות לא נפתח", 409);
            new Thread(() => ReadLoop(p)) { IsBackground = true, Name = "phone-line" }.Start();
        }
    }

    public static void Kill()
    {
        Process p;
        lock (Gate) { p = _p; _p = null; Reset(); }
        if (p == null) return;
        try { p.StandardInput.Close(); if (!p.WaitForExit(3000)) p.Kill(); } catch { }
    }

    // נקרא תחת Gate
    private static void Reset()
    {
        _connected = false; EndCall(); Found.Clear();
        foreach (var w in Waiting.Values) w.TrySetResult("Closed");
        Waiting.Clear();
    }
    private static void EndCall() { _call = _number = _dir = ""; _talkAt = DateTime.MinValue; _muted = _onPc = _own = _stayed = false; }

    private static void ReadLoop(Process p)
    {
        try { string l; while ((l = p.StandardOutput.ReadLine()) != null) Handle(l); }
        catch (Exception ex) { Config.Log("phone-line read: " + ex.GetType().Name); }
        lock (Gate) if (_p == p) { _p = null; Reset(); }
    }

    /// <summary>אירוע אחד מהרכיב. מספרי טלפון אינם נרשמים ביומן</summary>
    public static void Handle(string json)
    {
        Dictionary<string, string> e;
        try { e = JsonSerializer.Deserialize<Dictionary<string, string>>(json); } catch (JsonException) { return; }
        string S(string k) => e.TryGetValue(k, out var v) ? v ?? "" : "";
        lock (Gate)
        {
            switch (S("event"))
            {
                case "device": Found.Add(new(S("id"), S("name"))); break;
                case "list_done": Done("list", "Succeeded"); break;
                case "connected": _connected = true; Done("connect", ""); break;
                case "connect_failed": _connected = false; Done("connect", S("reason").Length > 0 ? S("reason") : "Failed"); break;
                case "disconnected": _connected = false; EndCall(); break;
                case "link": _connected = S("state") == "back"; if (!_connected) EndCall(); break;
                case "call":
                    if (S("status") is "Ended" or "Lost") { EndCall(); break; }
                    _call = S("status"); if (S("number").Length > 0) _number = S("number"); _dir = S("direction");
                    _muted = S("muted") == "True"; _onPc = S("audio") == "LocalDevice";
                    if (KeepOnPhone(_call, _own, _stayed, Config.Get(KStay, true))) { _stayed = _call == "Talking"; try { _p?.StandardInput.WriteLine("tophone"); _p?.StandardInput.Flush(); } catch (Exception ex) when (ex is IOException or InvalidOperationException) { } }
                    if (_call == "Talking" && _talkAt == DateTime.MinValue) _talkAt = DateTime.UtcNow;
                    break;
                case "soundstuck": Diag.Add("sound", "stuck " + S("tries")); break;
                case "soundcheck": if (S("result") != "Heard") Diag.Add("sound", S("result") + " channel=" + S("phone_channel")); break;
                case "result": Done(S("cmd") == "reject" ? "end" : S("cmd"), S("status")); break;
                case "error": Done(S("cmd").StartsWith("connect") ? "connect" : S("cmd"), "Error " + S("code")); break;
            }
        }
    }

    private static void Done(string key, string v) { if (Waiting.Remove(key, out var w)) w.TrySetResult(v); }

    public static async Task<string> Ask(string cmd, string key, int seconds = 50)
    {
        var w = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (Gate)
        {
            if (_p == null || _p.HasExited) return "Closed";
            if (!Waiting.TryAdd(key, w)) return "Busy";
            try { _p.StandardInput.WriteLine(cmd); _p.StandardInput.Flush(); }
            catch (IOException) { Waiting.Remove(key); return "Closed"; }
        }
        if (await Task.WhenAny(w.Task, Task.Delay(seconds * 1000)) == w.Task) return await w.Task;
        lock (Gate) Waiting.Remove(key);
        return "TimedOut";
    }

    public static async Task<List<Device>> List() { lock (Gate) Found.Clear(); await Ask("list", "list"); lock (Gate) return Found.ToList(); }

    public static async Task<string> Connect(string id, string name, bool quiet = false)
    {
        string r = await Ask((quiet ? "connect1 " : "connect ") + id, "connect", 150);
        lock (Gate) if (r.Length == 0) _name = name;
        return r;
    }
}
