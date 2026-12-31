using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace OtzariaBridge;

/// <summary>
/// חיוג והקלטה לתוסף "אברך" (לימוד בחברותא).
/// חיוג כאן: נמסר ליישום הטלפון של Windows (קישור לטלפון). חיוג ישיר, בלי יישום אחר: PhoneLineApi.
/// הקלטה: מיקרופון + מה שנשמע במחשב (הצד השני של השיחה), לקובץ WAV בתיקיית המסמכים. דורשת אישור חד-פעמי בחלון של הגשר,
/// ובכל התחלה מוצגת הודעה במגש, כדי שלא תהיה הקלטה בלי ידיעת מי שיושב ליד המחשב.
/// </summary>
public static class ChavrutaApi
{
    private const string KAllowed = "rec.allowed";
    private static readonly SemaphoreSlim OneDialog = new(1, 1);
    private static DateTime _nextDialogAt = DateTime.MinValue;

    public static void Register()
    {
        Server.Route("/phone/status", _ => new { available = Handler().Length > 0 });
        Server.Route("/phone/call", Call);
        Server.Route("/phone/apps", _ => new { apps = DialApps.List().Select(a => new { id = a.Id, name = a.Name }) });
        Server.Route("/rec/start", StartAsync);
        Server.Route("/rec/stop", _ => RecWatch.Stop(""));
        Server.Route("/rec/ks", b => { RecWatch.Ks(b.Bool("on", true)); return new { ok = true }; });
        Server.Route("/rec/share", b => new { url = "http://127.0.0.1:" + Program.Port + "/rec/file/" + RecShare.Open(b.Req("file")) });
        // חלק מהקלטה שנמשכת, או סופה של הקלטה שנגמרה (file)
        Server.Route("/rec/part", b =>
        {
            RecWatch.Touch(); string cur = Recorder.Current, f = b.Str("file");
            if (string.IsNullOrEmpty(f)) f = cur; else if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(f)), Path.GetFullPath(Folder), StringComparison.OrdinalIgnoreCase)) throw BridgeException.Forbidden("אפשר למסור רק הקלטה מתיקיית ההקלטות");
            if (string.IsNullOrEmpty(f) || !File.Exists(f)) throw new BridgeException("no_rec", "אין עכשיו הקלטה", 409);
            return RecParts.Take(f, long.TryParse(b.Str("from"), out long from) ? from : 0, f != cur);
        });
        Server.Route("/rec/status", _ => { RecWatch.Touch(); return Recorder.Status(); });
        // הקלטה מתיקיית ההקלטות בנגן שבחרו ב-Windows
        Server.Route("/rec/open", b =>
        {
            NotLocked(); string f = Path.GetFullPath(b.Req("file"));
            if (!string.Equals(Path.GetDirectoryName(f), Path.GetFullPath(Folder), StringComparison.OrdinalIgnoreCase) || !f.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) throw BridgeException.Forbidden("אפשר לפתוח רק הקלטה מתיקיית ההקלטות");
            if (!File.Exists(f)) throw BridgeException.NotFound("קובץ ההקלטה לא נמצא");
            Process.Start(new ProcessStartInfo(f) { UseShellExecute = true })?.Dispose(); return new { opened = true };
        });
        Server.Route("/rec/folder", _ => { NotLocked(); Directory.CreateDirectory(Folder); Process.Start(new ProcessStartInfo("explorer.exe", "\"" + Folder + "\"") { UseShellExecute = true })?.Dispose(); return new { path = Folder }; });
    }

    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "אברך - הקלטות");

    private static void NotLocked() { if (Kiosk.IsActive) throw new BridgeException("locked", "המחשב נעול על אוצריא. הפעולה אינה זמינה בזמן נעילה", 423); }

    // ---------- חיוג ----------

    /// <summary>מספר לחיוג: ספרות, ו-+ בתחילה. רווחים, מקפים וסוגריים מוסרים; כל תו אחר — null.
    /// WHY: קודי שירות (* ו-#) יכולים לשנות הגדרות בקו (הפניית שיחות), ולכן אינם מתקבלים</summary>
    public static string CleanNumber(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var b = new StringBuilder();
        foreach (char c in s.Trim())
        {
            if (c is >= '0' and <= '9') b.Append(c);
            else if (c == '+' && b.Length == 0) b.Append(c);
            else if (c is ' ' or '-' or '(' or ')' or '.' or '\u05BE') continue;
            else return null;
        }
        int digits = b.ToString().TrimStart('+').Length;
        return digits is >= 3 and <= 15 ? b.ToString() : null;
    }

    /// <summary>היישום שמטפל ב-tel: אצל המשתמש, או ריק</summary>
    private static string Handler()
    {
        try
        {
            using var u = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\tel\UserChoice");
            if (u?.GetValue("ProgId") is string p && p.Length > 0) return p;
            using var k = Registry.ClassesRoot.OpenSubKey("tel");
            return k?.GetValue("URL Protocol") != null ? "tel" : "";
        }
        catch { return ""; }
    }

    private static object Call(JsonElement b)
    {
        NotLocked();
        string n = CleanNumber(b.Req("number")) ?? throw BridgeException.BadRequest("מספר הטלפון אינו תקין");
        string app = b.Str("app") ?? "";
        if (app.Length > 0)
        {
            var a = DialApps.List().FirstOrDefault(x => x.Id == app) ?? throw new BridgeException("not_installed", "תוכנת החיוג שנבחרה אינה מותקנת", 409);
            try { DialApps.Start(a, n); return new { dialed = true, app = a.Name }; }
            catch (Exception ex) { Config.Log("dial app: " + ex.GetType().Name); throw new BridgeException("no_phone", "תוכנת החיוג לא נפתחה", 409); }
        }
        try { Process.Start(new ProcessStartInfo("tel:" + n) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex)
        {
            Config.Log("phone: " + ex.Message);
            throw new BridgeException("no_phone", "לא נמצא במחשב יישום לשיחות. פותחים ב-Windows את ״קישור לטלפון״ (Phone Link) ומחברים אליו את הטלפון ב-Bluetooth", 409);
        }
        return new { dialed = true };
    }

    // ---------- הקלטה ----------

    /// <summary>באיזה עמוד של "אברך" נמצאת ההקלטה: טלפון תורני, חברותא או שיעורים. גרסה ישנה של התוסף לא שולחת, ואז בלי שם עמוד</summary>
    public static (string He, string En) PageOf(string kind) => kind switch
    {
        "phone" => ("בעמוד ״טלפון תורני״ של ״אברך״", "from the phone page in Avrech"),
        "chav" => ("בעמוד ״חברותא״ של ״אברך״", "from the study-partner page in Avrech"),
        "lesson" => ("בעמוד ״שיעורים״ של ״אברך״", "from the lessons page in Avrech"),
        _ => ("ב״אברך״", "in Avrech"),
    };
    private static (string He, string En) What(string kind) => kind switch
    {
        "phone" => ("את שיחת הטלפון", "the phone call"), "chav" => ("את הלימוד בחברותא", "the study session"), "lesson" => ("את השיעור", "the lesson"), _ => ("", ""),
    };

    /// <summary>הקלטת השיחה מתוך החלונית שמעל התוכנות. אותו אישור ואותה הודעה כמו מ"אברך"</summary>
    internal static async Task RecordCall(string who) { NotLocked(); await StartAsync(JsonSerializer.SerializeToElement(new { name = "שיחה - " + who, kind = "phone", call = true, system = true })); }

    private static async Task<object> StartAsync(JsonElement b)
    {
        string kind = b.Str("kind", "") ?? "";
        string name = new string((b.Str("name") ?? "חברותא").Where(c => !char.IsControl(c) && !Path.GetInvalidFileNameChars().Contains(c)).ToArray()).Trim(' ', '.');
        if (name.Length == 0) name = "חברותא";
        if (name.Length > 60) name = name[..60].Trim();
        if (!Config.Get(KAllowed, false))
        {
            if (!await OneDialog.WaitAsync(0)) throw new BridgeException("busy", "חלון אישור אחר כבר פתוח במחשב", 409);
            try
            {
                if (DateTime.UtcNow < _nextDialogAt) throw new BridgeException("too_many", "בקשות תכופות מדי. נסו שוב בעוד רגע", 429);
                _nextDialogAt = DateTime.UtcNow.AddSeconds(10);
                bool ok = await PairDialog.AskAsync("אברך", false,
                    Lang.T("הרשאה להקליט", "Permission to record"),
                    Lang.T("התוסף \"אברך\" מבקש להקליט" + (What(kind).He is { Length: > 0 } w ? " " + w : "") + ": המיקרופון, ומה שנשמע במחשב (הצד השני של השיחה).\n\nההקלטה נשמרת רק במחשב הזה, בתיקיית המסמכים. בכל הקלטה תוצג הודעה. האישור תקף גם להקלטות הבאות: שיחות, חברותא ושיעורים. נא ליידע את מי שמוקלט.",
                           "The \"Avrech\" plugin asks to record" + (What(kind).En is { Length: > 0 } e ? " " + e : "") + ": the microphone and the computer's sound (the other side of the call).\n\nRecordings stay on this computer, in Documents. A notice is shown for every recording. This also covers later recordings: calls, study sessions and lessons. Please tell whoever is being recorded."));
                if (!ok) throw BridgeException.Forbidden("הבקשה נדחתה במחשב");
                Config.Set(KAllowed, true);
                Config.Save();
            }
            finally { OneDialog.Release(); }
        }
        Directory.CreateDirectory(Folder);
        string file = Path.Combine(Folder, name + " " + DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss") + ".wav");
        var r = Recorder.Start(file, b.Bool("system", true), b.Bool("mic", true));
        RecWatch.Begin(b.Bool("call") || PhoneLine.State().Call.Length > 0);
        Tray.Notify(Program.AppName, Lang.T("ההקלטה התחילה. לעצירה: " + PageOf(kind).He, "Recording started. Stop it " + PageOf(kind).En));
        return r;
    }
}

/// <summary>
/// כתובת זמנית להקלטה אחת, כדי ש"קול סופר" יקרא אותה בלי שהמשתמש יבחר קובץ. "קול סופר" לא שולח מפתח צימוד,
/// ולכן ההרשאה היא הכתובת עצמה: 256 ביט אקראיים, לקובץ WAV אחד מתיקיית ההקלטות, לעשר דקות.
/// </summary>
public static class RecShare
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, (string File, DateTime Until)> Open_ = new();

    public static string Open(string file) => Open(file, ChavrutaApi.Folder, DateTime.UtcNow);
    public static string Open(string file, string folder, DateTime now)
    {
        string full = Path.GetFullPath(file);
        if (!string.Equals(Path.GetDirectoryName(full), Path.GetFullPath(folder), StringComparison.OrdinalIgnoreCase) || !full.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) throw BridgeException.Forbidden("אפשר למסור רק הקלטה מתיקיית ההקלטות");
        if (!File.Exists(full)) throw BridgeException.NotFound("קובץ ההקלטה לא נמצא");
        string key = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        lock (Gate)
        {
            foreach (var k in Open_.Where(x => x.Value.Until < now).Select(x => x.Key).ToList()) Open_.Remove(k);
            Open_[key] = (full, now.AddMinutes(10));
        }
        return key;
    }

    /// <summary>"bytes=a-b" לטווח תקין. כל דבר אחר: הקובץ כולו</summary>
    public static (long From, long To) Range(string h, long len)
    {
        var m = System.Text.RegularExpressions.Regex.Match(h ?? "", @"^bytes=(\d{0,18})-(\d{0,18})$");
        if (!m.Success || len == 0) return (0, len - 1);
        string a = m.Groups[1].Value, b = m.Groups[2].Value;
        if (a.Length == 0) return b.Length == 0 ? (0, len - 1) : (Math.Max(0, len - long.Parse(b)), len - 1);
        long f = long.Parse(a), t = b.Length == 0 ? len - 1 : Math.Min(long.Parse(b), len - 1);
        return f > t ? (0, len - 1) : (f, t);
    }

    /// <summary>הקובץ של המפתח, או null</summary>
    public static string Find(string key, DateTime now) { lock (Gate) return Open_.TryGetValue(key, out var v) && v.Until >= now ? v.File : null; }
}

/// <summary>מקליט: שני מקורות WASAPI מעורבבים לקובץ WAV ‏(16kHz, ‏16 ביט, מונו), הפורמט שתוכנות תמלול עובדות איתו</summary>
public static class Recorder
{
    public const int Rate = 16000;
    public const int MaxMinutes = 240; // WAV של 4 שעות = 460MB
    private static readonly object Gate = new();
    private static Session _cur;

    private sealed class Session
    {
        public string File; public DateTime At; public bool System, Mic = true; public string Error = "", Warning = "";
        public readonly CancellationTokenSource Cts = new();
        public readonly ManualResetEventSlim Ready = new(false);
        public Thread Thread; public long Samples; public double Peak;
    }

    /// <summary>הקובץ שמוקלט עכשיו, או ריק</summary>
    public static string Current { get { lock (Gate) return _cur?.File ?? ""; } }

    public static object Status()
    {
        lock (Gate)
        {
            var s = _cur;
            return new { recording = s != null, file = s?.File ?? "", seconds = s == null ? 0 : (int)(Interlocked.Read(ref s.Samples) / Rate), system = s?.System ?? false, warning = s?.Warning ?? "", folder = ChavrutaApi.Folder, last = RecWatch.Last };
        }
    }

    /// <summary>mic=false: רק מה שנשמע במחשב (הודעה של מתקשר)</summary>
    public static object Start(string file, bool system, bool mic = true)
    {
        Session s;
        lock (Gate)
        {
            if (_cur != null) throw new BridgeException("busy", "כבר מתבצעת הקלטה", 409);
            _cur = s = new Session { File = file, At = DateTime.Now, System = system, Mic = mic };
        }
        s.Thread = new Thread(() => Run(s)) { IsBackground = true, Name = "recorder" };
        s.Thread.SetApartmentState(ApartmentState.MTA);
        s.Thread.Start();
        s.Ready.Wait(5000);
        if (s.Error.Length > 0) throw new BridgeException("no_mic", s.Error, 409);
        return Status();
    }

    public static object Stop()
    {
        Session s;
        lock (Gate) s = _cur;
        if (s == null) return new { stopped = false, file = "", seconds = 0, silent = false };
        s.Cts.Cancel();
        s.Thread.Join(5000);
        return new { stopped = true, file = s.File, name = Path.GetFileName(s.File), seconds = (int)(Interlocked.Read(ref s.Samples) / Rate), silent = s.Peak < 0.003 };
    }

    /// <summary>עצירה, עם האורך והאם נשמע משהו</summary>
    public static (int Seconds, bool Silent) StopInfo()
    {
        Session s;
        lock (Gate) s = _cur;
        if (s == null) return (0, true);
        Stop();
        return ((int)(Interlocked.Read(ref s.Samples) / Rate), s.Peak < 0.003);
    }

    private static void Run(Session s)
    {
        Wasapi mic = null, sys = null;
        try
        {
            if (s.Mic) try { mic = new Wasapi(false); }
            catch (Exception ex)
            {
                Config.Log("rec mic: " + ex.Message);
                s.Error = "לא ניתן להקליט מהמיקרופון. בודקים שהוא מחובר, ושב-Windows (הגדרות, פרטיות, מיקרופון) מותרת גישה ליישומים";
                return;
            }
            if (s.System) try { sys = new Wasapi(true); } catch (Exception ex) { Config.Log("rec loopback: " + ex.Message); if (!s.Mic) { s.Error = "לא ניתן להקליט את הצליל של המחשב"; return; } s.Warning = "הצליל של המחשב לא מוקלט, רק המיקרופון"; }
            using var fs = new FileStream(s.File, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
            WriteHeader(fs, 0);
            var clock = Stopwatch.StartNew();
            s.Ready.Set();
            var qm = new Queue<short>(); var qs = new Queue<short>();
            long lastHeader = 0;
            while (true)
            {
                bool end = s.Cts.IsCancellationRequested || clock.Elapsed.TotalMinutes >= MaxMinutes;
                if (!end) Thread.Sleep(100);
                mic?.Read(qm); sys?.Read(qs);
                // הקצב לפי השעון: מקור ששותק (לולאת הרמקול לא מחזירה נתונים בשקט) מתמלא באפסים, והצדדים נשארים מסונכרנים
                int n = Due(clock.Elapsed.TotalSeconds, Interlocked.Read(ref s.Samples), end);
                if (n > 0)
                {
                    byte[] buf = Mix(qm, qs, n, out double peak);
                    fs.Write(buf); if (peak > s.Peak) s.Peak = peak;
                    long total = Interlocked.Add(ref s.Samples, n);
                    if (end || total - lastHeader > Rate * 10) { lastHeader = total; WriteHeader(fs, total * 2); fs.Flush(); } // נפילת מתח: נשאר קובץ תקין
                }
                if (end) break;
            }
        }
        catch (Exception ex) { Config.Log("rec: " + ex.Message); if (!s.Ready.IsSet) s.Error = "ההקלטה לא התחילה: " + ex.Message; }
        finally { mic?.Dispose(); sys?.Dispose(); lock (Gate) if (_cur == s) _cur = null; s.Ready.Set(); }
    }

    /// <summary>כמה דגימות לכתוב עכשיו. עד הסוף נשארים 200 אלפיות מאחור, כדי שמקור שמאחר לא ייחתך</summary>
    public static int Due(double seconds, long written, bool end) => (int)Math.Clamp((long)((seconds - (end ? 0 : 0.2)) * Rate) - written, 0, Rate * 30);

    /// <summary>ערבוב של n דגימות. מקור שחסר בו — אפסים; סכום שחורג נחתך לגבול</summary>
    public static byte[] Mix(Queue<short> a, Queue<short> b, int n, out double peak)
    {
        var o = new byte[n * 2]; int max = 0;
        // תור שהתארך (סטיית שעון בין כרטיסי הקול) מתקצר, אחרת אחד הצדדים מפגר עוד ועוד
        while (a.Count > n + Rate) a.Dequeue();
        while (b.Count > n + Rate) b.Dequeue();
        for (int i = 0; i < n; i++)
        {
            int v = Math.Clamp((a.Count > 0 ? a.Dequeue() : 0) + (b.Count > 0 ? b.Dequeue() : 0), short.MinValue, short.MaxValue);
            max = Math.Max(max, Math.Abs(v));
            o[i * 2] = (byte)v; o[i * 2 + 1] = (byte)(v >> 8);
        }
        peak = max / 32768.0;
        return o;
    }

    public static void WriteHeader(Stream f, long data)
    {
        long pos = f.Position;
        f.Position = 0;
        using (var w = new BinaryWriter(f, Encoding.ASCII, true))
        {
            w.Write("RIFF"u8); w.Write((uint)(36 + data)); w.Write("WAVE"u8); w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1);
            w.Write(Rate); w.Write(Rate * 2); w.Write((short)2); w.Write((short)16); w.Write("data"u8); w.Write((uint)data);
        }
        f.Position = Math.Max(pos, 44);
    }

    /// <summary>לכידה ממקור אחד: מיקרופון, או לולאה מהרמקול. Windows ממיר בעצמו ל-16kHz מונו (AUTOCONVERTPCM)</summary>
    private sealed class Wasapi : IDisposable
    {
        private const uint Loopback = 0x00020000, AutoConvert = 0x80000000, SrcQuality = 0x08000000;
        private readonly IAudioClient _client; private readonly IAudioCaptureClient _cap;

        public Wasapi(bool loopback)
        {
            var en = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")));
            IntPtr fmt = IntPtr.Zero;
            try
            {
                Check(en.GetDefaultAudioEndpoint(loopback ? 0 : 1, loopback ? 1 : 0, out var dev));
                var iid = typeof(IAudioClient).GUID;
                Check(dev.Activate(ref iid, 23, IntPtr.Zero, out object o));
                _client = (IAudioClient)o;
                fmt = Marshal.AllocHGlobal(18);
                Marshal.WriteInt16(fmt, 0, 1); Marshal.WriteInt16(fmt, 2, 1); Marshal.WriteInt32(fmt, 4, Rate); Marshal.WriteInt32(fmt, 8, Rate * 2);
                Marshal.WriteInt16(fmt, 12, 2); Marshal.WriteInt16(fmt, 14, 16); Marshal.WriteInt16(fmt, 16, 0);
                Check(_client.Initialize(0, (loopback ? Loopback : 0) | AutoConvert | SrcQuality, 10_000_000, 0, fmt, IntPtr.Zero));
                iid = typeof(IAudioCaptureClient).GUID;
                Check(_client.GetService(ref iid, out o));
                _cap = (IAudioCaptureClient)o;
                Check(_client.Start());
            }
            finally { if (fmt != IntPtr.Zero) Marshal.FreeHGlobal(fmt); Marshal.ReleaseComObject(en); }
        }

        private static void Check(int hr) { if (hr < 0) Marshal.ThrowExceptionForHR(hr); }

        public void Read(Queue<short> q)
        {
            while (_cap.GetNextPacketSize(out uint frames) >= 0 && frames > 0)
            {
                if (_cap.GetBuffer(out IntPtr data, out uint n, out uint flags, out _, out _) < 0) return;
                if ((flags & 2) != 0) for (uint i = 0; i < n; i++) q.Enqueue(0); // AUDCLNT_BUFFERFLAGS_SILENT
                else { var tmp = new short[n]; Marshal.Copy(data, tmp, 0, (int)n); foreach (short v in tmp) q.Enqueue(v); }
                if (_cap.ReleaseBuffer(n) < 0) return;
            }
        }

        public void Dispose()
        {
            try { _client?.Stop(); } catch { }
            if (_cap != null) Marshal.ReleaseComObject(_cap);
            if (_client != null) Marshal.ReleaseComObject(_client);
        }
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, uint mask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint clsCtx, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint flags, long duration, long period, IntPtr format, IntPtr session);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint padding);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long def, out long min);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr h);
        [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devPos, out ulong qpcPos);
        [PreserveSig] int ReleaseBuffer(uint frames);
        [PreserveSig] int GetNextPacketSize(out uint frames);
    }
}
