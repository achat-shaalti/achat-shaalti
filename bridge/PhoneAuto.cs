using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OtzariaBridge;

/// <summary>
/// מענה אוטומטי (Prayer-pointA #228): בשעות הסדרים הגשר עונה לשיחה נכנסת, משמיע הודעה, ומקליט את מה שהמתקשר משאיר.
/// השיחה דרך PhoneLine (המחשב הוא הדיבורית). WHY ההודעה ברמקול: Windows אינו נותן לתוכנה להזרים קול ישירות לשיחת Bluetooth,
/// ולכן המתקשר שומע אותה דרך המיקרופון של המחשב. מי שיש לו כבל קול וירטואלי יכול להגדיר אותו ב-Windows כרמקול וכמיקרופון של שיחות.
/// ההודעות (voicemail.json) וההקלטות נשארות במחשב. בשבת וביום טוב אין מענה.
/// </summary>
public static class PhoneAuto
{
    private const string KOn = "auto.on", KAlways = "auto.always", KWindows = "auto.windows", KWait = "auto.wait", KText = "auto.text", KRecord = "auto.record", KAllowed = "auto.allowed";
    public const int MaxSeconds = 90, MaxMessages = 200;
    private static readonly object Gate = new();
    private static readonly SemaphoreSlim One = new(1, 1);
    private static DateTime _nextDialogAt = DateTime.MinValue, _nextConnect = DateTime.MinValue;
    private static DateTime? _ringing;
    private static bool _handling;
    private static string _greetTmp;
    private static Thread _loop;

    public sealed class Message
    {
        [JsonPropertyName("id")] public string Id { get; set; }
        [JsonPropertyName("number")] public string Number { get; set; }
        [JsonPropertyName("time")] public string Time { get; set; }
        [JsonPropertyName("sec")] public int Sec { get; set; }
        [JsonPropertyName("file")] public string File { get; set; }
    }

    private static string StoreFile => Path.Combine(Config.Dir, "voicemail.json");
    private static string Greeting => Path.Combine(Config.Dir, "greeting.wav");

    public static void Register()
    {
        Server.Route("/phone/auto/status", _ => Status());
        Server.Route("/phone/auto/set", Set);
        Server.Route("/phone/auto/test", async _ => { NotLocked(); await Play(await GreetingFile()); return new { played = true }; });
        Server.Route("/phone/auto/greet", Greet);
        Server.Route("/phone/auto/delete", b => { NotLocked(); Delete(b.Req("id")); return Status(); });
    }

    private static void NotLocked() { if (Kiosk.IsActive) throw new BridgeException("locked", "המחשב נעול. הפעולה אינה זמינה בזמן נעילה", 423); }

    private static object Status() => new { on = Config.Get(KOn, false), always = Config.Get(KAlways, false), wait = Config.Get(KWait, 15), text = Config.Get(KText, ""), record = Config.Get(KRecord, true), greeting = File.Exists(Greeting), voice = HebrewVoice() != null, busy = _handling, messages = Load() };

    // ---------- הגדרות ----------

    /// <summary>חלונות זמן בדקות מ-1970 (UTC). פסולים או מוגזמים נזרקים</summary>
    public static List<(long From, long To)> Windows(JsonElement b)
    {
        var l = new List<(long, long)>();
        if (b.ValueKind != JsonValueKind.Object || !b.TryGetProperty("windows", out var w) || w.ValueKind != JsonValueKind.Array) return l;
        foreach (var x in w.EnumerateArray().Take(100))
            if (x.ValueKind == JsonValueKind.Array && x.GetArrayLength() == 2 && x[0].ValueKind == JsonValueKind.Number && x[1].ValueKind == JsonValueKind.Number && x[0].TryGetInt64(out long f) && x[1].TryGetInt64(out long t) && t > f && t - f <= 24 * 60) l.Add((f, t));
        return l;
    }
    public static bool InWindow(IEnumerable<string> saved, DateTime utc)
    {
        long now = (long)(utc - DateTime.UnixEpoch).TotalMinutes;
        return saved.Select(s => s.Split('-')).Any(p => p.Length == 2 && long.TryParse(p[0], out long f) && long.TryParse(p[1], out long t) && now >= f && now < t);
    }
    private static bool Active() => Config.Get(KOn, false) && !StudyApi.Quiet(DateTime.Now, Config.Get("kiosk.zmanimDiaspora", false)) && (Config.Get(KAlways, false) || InWindow(Config.GetList(KWindows), DateTime.UtcNow));

    private static async Task<object> Set(JsonElement b)
    {
        NotLocked();
        bool on = b.Bool("on", false);
        if (on && !Config.Get(KAllowed, false))
        {
            if (!await One.WaitAsync(0)) throw new BridgeException("busy", "חלון אישור אחר כבר פתוח במחשב", 409);
            try
            {
                if (DateTime.UtcNow < _nextDialogAt) throw new BridgeException("too_many", "בקשות תכופות מדי. נסו שוב בעוד רגע", 429);
                _nextDialogAt = DateTime.UtcNow.AddSeconds(10);
                bool ok = await PairDialog.AskAsync(Lang.T("מענה אוטומטי", "Auto-answer"), false, Lang.T("מענה אוטומטי לשיחות", "Answer calls automatically"),
                    Lang.T("יש בקשה שהמחשב יענה במקומכם לשיחות שנכנסות לטלפון המצומד: ישמיע למתקשר הודעה, ויקליט את מה שהוא משאיר.\n\nההקלטות נשארות במחשב הזה. אפשר לכבות בכל עת.",
                           "The computer is asked to answer calls to the paired phone for you: it plays a message to the caller and records what they leave.\n\nRecordings stay on this computer. You can turn it off at any time."));
                if (!ok) throw BridgeException.Forbidden("הבקשה נדחתה במחשב");
                Config.Set(KAllowed, true);
            }
            finally { One.Release(); }
        }
        string text = new string((b.Str("text") ?? "").Where(c => !char.IsControl(c) || c == '\n').Take(400).ToArray()).Trim();
        if (on && !File.Exists(Greeting) && HebrewVoice() == null && text.Any(c => c is >= 'א' and <= 'ת')) throw new BridgeException("no_voice", "ב־Windows שבמחשב אין קול בעברית. מקליטים את ההודעה בקולכם, ומפעילים שוב", 409);
        var a = new System.Text.Json.Nodes.JsonArray(); foreach (var (f, t) in Windows(b)) a.Add(f + "-" + t);
        Config.Set(KOn, on); Config.Set(KAlways, b.Bool("always", false)); Config.Set(KWindows, a); Config.Set(KText, text); Config.Set(KRecord, b.Bool("record", true));
        Config.Set(KWait, Math.Clamp(int.TryParse(b.Str("wait") ?? RawNum(b, "wait"), out int s) ? s : 15, 5, 40)); Config.Save();
        Start();
        return Status();
    }
    private static string RawNum(JsonElement b, string k) => b.ValueKind == JsonValueKind.Object && b.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetRawText() : null;

    // ---------- ההודעה למתקשר ----------

    private static global::Windows.Media.SpeechSynthesis.VoiceInformation HebrewVoice() { try { return global::Windows.Media.SpeechSynthesis.SpeechSynthesizer.AllVoices.FirstOrDefault(v => v.Language.StartsWith("he", StringComparison.OrdinalIgnoreCase)); } catch { return null; } }

    private static async Task<string> GreetingFile()
    {
        if (File.Exists(Greeting)) return Greeting;
        string text = Config.Get(KText, ""); if (text.Length == 0) throw new BridgeException("no_text", "לא נכתבה הודעה", 409);
        using var syn = new global::Windows.Media.SpeechSynthesis.SpeechSynthesizer();
        var he = HebrewVoice(); if (he != null) syn.Voice = he; else if (text.Any(c => c is >= 'א' and <= 'ת')) throw new BridgeException("no_voice", "ב־Windows שבמחשב אין קול בעברית. מקליטים את ההודעה בקולכם", 409);
        using var st = await syn.SynthesizeTextToStreamAsync(text);
        string f = Path.Combine(Config.Dir, "greeting-tts.wav");
        using (var i = st.AsStreamForRead()) using (var o = File.Create(f)) await i.CopyToAsync(o);
        return f;
    }

    private static Task Play(string f) => Task.Run(() => { using var p = new System.Media.SoundPlayer(f); p.PlaySync(); });

    /// <summary>צליל קצר לפני ההקלטה: 1000Hz, ‏0.4 שנייה</summary>
    public static byte[] Beep()
    {
        int n = Recorder.Rate * 4 / 10; using var m = new MemoryStream(); Recorder.WriteHeader(m, n * 2L); m.Position = 44;
        for (int i = 0; i < n; i++) { short v = (short)(Math.Sin(2 * Math.PI * 1000 * i / Recorder.Rate) * 9000 * Math.Min(1, Math.Min(i, n - i) / 200.0)); m.WriteByte((byte)v); m.WriteByte((byte)(v >> 8)); }
        return m.ToArray();
    }

    private static object Greet(JsonElement b)
    {
        NotLocked();
        switch (b.Req("action"))
        {
            case "start":
                _greetTmp = Path.Combine(Config.Dir, "greeting-new.wav"); if (File.Exists(_greetTmp)) File.Delete(_greetTmp);
                Recorder.Start(_greetTmp, false); break;
            case "stop":
            case "cancel":
                if (_greetTmp == null || !string.Equals(Recorder.Current, _greetTmp, StringComparison.OrdinalIgnoreCase)) throw new BridgeException("no_rec", "אין עכשיו הקלטה של הודעה", 409);
                Recorder.Stop(); if (b.Str("action") == "stop") File.Move(_greetTmp, Greeting, true); else File.Delete(_greetTmp); _greetTmp = null; break;
            case "delete": if (File.Exists(Greeting)) File.Delete(Greeting); break;
            default: throw BridgeException.BadRequest("פעולה לא מוכרת");
        }
        return Status();
    }

    // ---------- ההודעות שהתקבלו ----------

    private static List<Message> Load() { lock (Gate) try { return JsonSerializer.Deserialize<List<Message>>(File.ReadAllText(StoreFile)) ?? new(); } catch { return new(); } }
    private static void Save(List<Message> l) { lock (Gate) { string t = StoreFile + ".tmp"; File.WriteAllText(t, JsonSerializer.Serialize(l)); File.Move(t, StoreFile, true); } }
    private static void Add(Message m) { lock (Gate) { var l = Load(); l.Insert(0, m); Save(l.Take(MaxMessages).ToList()); } }
    private static void Delete(string id)
    {
        lock (Gate)
        {
            var l = Load(); var m = l.FirstOrDefault(x => x.Id == id) ?? throw BridgeException.NotFound("ההודעה לא נמצאה");
            // מוחקים רק קובץ מתיקיית ההקלטות
            if (!string.IsNullOrEmpty(m.File) && string.Equals(Path.GetDirectoryName(Path.GetFullPath(m.File)), Path.GetFullPath(ChavrutaApi.Folder), StringComparison.OrdinalIgnoreCase)) try { File.Delete(m.File); } catch (IOException) { }
            l.Remove(m); Save(l);
        }
    }

    // ---------- הלולאה ----------

    public static void Start()
    {
        lock (Gate)
        {
            if (_loop != null || !Config.Get(KOn, false)) return;
            _loop = new Thread(Loop) { IsBackground = true, Name = "phone-auto" }; _loop.Start();
        }
    }

    private static void Loop()
    {
        while (true)
        {
            lock (Gate) if (!Config.Get(KOn, false)) { _loop = null; _ringing = null; return; }
            try { Tick().GetAwaiter().GetResult(); } catch (Exception ex) { Config.Log("phone-auto: " + ex.GetType().Name + " " + ex.Message); _handling = false; }
            Thread.Sleep(1000);
        }
    }

    private static async Task Tick()
    {
        if (!Active()) { _ringing = null; return; }
        var s = PhoneLine.State();
        if (!s.Connected)
        {
            _ringing = null;
            if (DateTime.UtcNow < _nextConnect) return;
            _nextConnect = DateTime.UtcNow.AddMinutes(3);
            try { await PhoneLineApi.AutoConnect(); } catch (BridgeException) { }
            return;
        }
        if (s.Call != "Incoming") { _ringing = null; return; }
        _ringing ??= DateTime.UtcNow;
        if ((DateTime.UtcNow - _ringing.Value).TotalSeconds < Config.Get(KWait, 15)) return;
        _ringing = null; _handling = true;
        try { await Handle(s.Number); } finally { _handling = false; }
    }

    private static bool Talking() => PhoneLine.State().Call == "Talking";

    private static async Task Handle(string number)
    {
        string greet = await GreetingFile(); // לפני המענה: אם אין מה להשמיע, לא עונים
        PhoneLine.Own();
        if (await PhoneLine.Ask("answer", "answer") != "Succeeded") return;
        for (int i = 0; i < 40 && !Talking(); i++) await Task.Delay(250);
        if (!Talking()) return;
        await PhoneLine.Ask("topc", "topc", 10);
        await Task.Delay(1200);
        var m = new Message { Id = Guid.NewGuid().ToString("N")[..12], Number = number ?? "", Time = DateTime.Now.ToString("yyyy-MM-dd'T'HH:mm:ss"), File = "" };
        await Play(greet);
        if (Config.Get(KRecord, true) && Talking() && Recorder.Current.Length == 0)
        {
            string b = Path.Combine(Config.Dir, "beep.wav"); File.WriteAllBytes(b, Beep()); await Play(b);
            Directory.CreateDirectory(ChavrutaApi.Folder);
            string f = Path.Combine(ChavrutaApi.Folder, "הודעה " + DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss") + ".wav");
            // רק מה שנשמע במחשב, כלומר המתקשר. המיקרופון לא מוקלט
            Recorder.Start(f, true, false);
            var end = DateTime.UtcNow.AddSeconds(MaxSeconds);
            while (Talking() && DateTime.UtcNow < end) await Task.Delay(300);
            var (sec, silent) = Recorder.StopInfo();
            if (silent || sec < 2) { try { File.Delete(f); } catch (IOException) { } } else { m.File = f; m.Sec = sec; }
        }
        if (Talking()) await PhoneLine.Ask("end", "end", 10);
        Add(m);
        Tray.Notify(Program.AppName, m.Sec > 0 ? Lang.T("הושארה הודעה בטלפון", "A phone message was left") : Lang.T("המחשב ענה לשיחה. לא הושארה הודעה", "A call was answered. No message was left"));
    }
}
