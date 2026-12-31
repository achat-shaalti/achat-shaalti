using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OtzariaBridge;

/// <summary>
/// מענה אוטומטי (Prayer-pointA #228): בשעות הסדרים הגשר עונה לשיחה נכנסת, משמיע הודעה, ומקליט את מה שהמתקשר משאיר.
/// השיחה דרך PhoneLine (המחשב הוא הדיבורית). מ-1.0.21 המתקשר שומע רק את ההודעה: המיקרופונים מושתקים עוד לפני המענה, וההודעה
/// מושמעת ישירות לערוץ של הטלפון (CallAudio). אם הקול לא עבר למחשב, או שהערוץ לא נפתח, לא משמיעים כלום ומנתקים, כדי שלא יישמע החדר.
/// אחרי שתי תקלות ברצף המענה מושהה, עד שמפעילים אותו שוב: עדיף שהטלפון יצלצל מאשר שהמתקשר ישמע שקט.
/// ההודעות (voicemail.json) וההקלטות נשארות במחשב. בשבת וביום טוב אין מענה.
/// </summary>
public static class PhoneAuto
{
    private const string KOn = "auto.on", KAlways = "auto.always", KWindows = "auto.windows", KWait = "auto.wait", KText = "auto.text", KRecord = "auto.record", KAllowed = "auto.allowed", KGreets = "auto.greets", KDef = "auto.def", KFaults = "auto.faults";
    public const int MaxSeconds = 90, MaxMessages = 200, MaxGreets = 12, MaxFaults = 2;
    private static readonly object Gate = new();
    private static readonly SemaphoreSlim One = new(1, 1);
    private static DateTime _nextDialogAt = DateTime.MinValue, _nextConnect = DateTime.MinValue;
    private static DateTime? _ringing;
    private static bool _handling;
    private static string _greetTmp, _greetId = "";
    private static CancellationTokenSource _take;
    public static bool Handling => _handling;
    public static void Take() { try { _take?.Cancel(); } catch (ObjectDisposedException) { } }
    private static string _last = "";
    private static Thread _loop;

    public sealed class Message
    {
        [JsonPropertyName("id")] public string Id { get; set; }
        [JsonPropertyName("number")] public string Number { get; set; }
        [JsonPropertyName("time")] public string Time { get; set; }
        [JsonPropertyName("sec")] public int Sec { get; set; }
        [JsonPropertyName("file")] public string File { get; set; }
        [JsonPropertyName("fault")] public string Fault { get; set; } = "";
        [JsonPropertyName("greet")] public string Greet { get; set; } = "";
    }

    private static string StoreFile => Path.Combine(Config.Dir, "voicemail.json");
    internal static string Recorded(string id) => Path.Combine(Config.Dir, id.Length == 0 ? "greeting.wav" : "greeting-" + id + ".wav");

    /// <summary>הודעה מוכנה: תפילה, לימוד וכו׳. המזהה הריק הוא ההודעה הרגילה (text)</summary>
    public sealed record Greet_(string Id, string Name, string Text);
    public static string CleanId(string s) => s != null && System.Text.RegularExpressions.Regex.IsMatch(s, @"^[a-z0-9]{1,16}\z") ? s : "";
    internal static string CleanText(string s) => new string((s ?? "").Where(c => !char.IsControl(c) || c == '\n').Take(400).ToArray()).Trim();
    public static List<Greet_> Greets(JsonElement b)
    {
        var l = new List<Greet_>();
        if (b.ValueKind != JsonValueKind.Object || !b.TryGetProperty("greetings", out var g) || g.ValueKind != JsonValueKind.Array) return l;
        foreach (var x in g.EnumerateArray().Take(MaxGreets))
            if (x.ValueKind == JsonValueKind.Object && CleanId(x.Str("id")) is { Length: > 0 } id && l.All(q => q.Id != id)) l.Add(new(id, CleanText(x.Str("name")), CleanText(x.Str("text"))));
        return l;
    }
    private static List<Greet_> Saved() { try { return JsonSerializer.Deserialize<List<Greet_>>(Config.Get(KGreets, "[]")) ?? new(); } catch (JsonException) { return new(); } }
    private static string TextOf(string id) => id.Length == 0 ? Config.Get(KText, "") : Saved().FirstOrDefault(g => g.Id == id)?.Text ?? "";

    public static void Register()
    {
        Server.Route("/phone/auto/status", _ => Status());
        Server.Route("/phone/auto/set", Set);
        Server.Route("/phone/auto/test", async b => { NotLocked(); await Speaker(await GreetingFile(CleanId(b.Str("id")))); return new { played = true }; });
        Server.Route("/phone/auto/greet", Greet);
        // המשתמש לוקח את השיחה באמצע ההודעה: המיקרופון חוזר, והשיחה נמשכת
        Server.Route("/phone/auto/take", _ => { NotLocked(); Take(); return Status(); });
        // המשתמש בחר בשיחה שמצלצלת: שהמחשב יענה בה עכשיו, גם כשהמענה האוטומטי כבוי
        Server.Route("/phone/auto/now", async b => { NotLocked(); await Consent(); if (!Now(CleanId(b.Str("id")))) throw new BridgeException("no_call", "אין עכשיו שיחה נכנסת", 409); return Status(); });
        Server.Route("/phone/auto/delete", b => { NotLocked(); Delete(b.Req("id")); return Status(); });
    }

    private static void NotLocked() { if (Kiosk.IsActive) throw new BridgeException("locked", "המחשב נעול. הפעולה אינה זמינה בזמן נעילה", 423); }

    private static object Status() => new { on = Config.Get(KOn, false), always = Config.Get(KAlways, false), wait = Config.Get(KWait, 15), text = Config.Get(KText, ""), record = Config.Get(KRecord, true), greeting = File.Exists(Recorded("")), voice = HebrewVoice() != null, busy = _handling, def = Config.Get(KDef, ""),
        greetings = Saved().Select(g => new { id = g.Id, name = g.Name, text = g.Text, recorded = File.Exists(Recorded(g.Id)) }), paused = Config.Get(KOn, false) && Config.Get(KFaults, 0) >= MaxFaults, last = _last, messages = Load() };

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
    /// <summary>החלונות לשמירה: "מ-עד" או "מ-עד-הודעה"</summary>
    public static List<string> Plan(JsonElement b)
    {
        var l = new List<string>();
        foreach (var (f, t) in Windows(b)) l.Add(f + "-" + t);
        if (b.ValueKind != JsonValueKind.Object || !b.TryGetProperty("plan", out var w) || w.ValueKind != JsonValueKind.Array) return l;
        foreach (var x in w.EnumerateArray().Take(300))
            if (x.ValueKind == JsonValueKind.Array && x.GetArrayLength() == 3 && x[0].ValueKind == JsonValueKind.Number && x[1].ValueKind == JsonValueKind.Number && x[0].TryGetInt64(out long f) && x[1].TryGetInt64(out long t) && t > f && t - f <= 24 * 60)
                l.Add(f + "-" + t + "-" + (x[2].ValueKind == JsonValueKind.String ? CleanId(x[2].GetString()) : ""));
        return l;
    }
    /// <summary>ההודעה של החלון שפועל עכשיו, הראשון ברשימה שמתאים. null = אין חלון</summary>
    public static string GreetAt(IEnumerable<string> saved, DateTime utc)
    {
        long now = (long)(utc - DateTime.UnixEpoch).TotalMinutes;
        var hit = saved.Select(s => s.Split('-')).FirstOrDefault(p => p.Length is 2 or 3 && long.TryParse(p[0], out long f) && long.TryParse(p[1], out long t) && now >= f && now < t);
        return hit == null ? null : hit.Length == 3 ? hit[2] : "";
    }
    public static bool InWindow(IEnumerable<string> saved, DateTime utc) => GreetAt(saved, utc) != null;
    private static bool Active() => Config.Get(KOn, false) && Config.Get(KFaults, 0) < MaxFaults && !StudyApi.Quiet(DateTime.Now, Config.Get("kiosk.zmanimDiaspora", false)) && (Config.Get(KAlways, false) || InWindow(Config.GetList(KWindows), DateTime.UtcNow));

    /// <summary>אישור חד-פעמי בחלון של המחשב: לענות במקום המשתמש ולהקליט את מה שהמתקשר משאיר</summary>
    internal static async Task Consent()
    {
        if (Config.Get(KAllowed, false)) return;
        if (!await One.WaitAsync(0)) throw new BridgeException("busy", "חלון אישור אחר כבר פתוח במחשב", 409);
        try
        {
            if (DateTime.UtcNow < _nextDialogAt) throw new BridgeException("too_many", "בקשות תכופות מדי. נסו שוב בעוד רגע", 429);
            _nextDialogAt = DateTime.UtcNow.AddSeconds(10);
            bool ok = await PairDialog.AskAsync(Lang.T("מענה אוטומטי", "Auto-answer"), false, Lang.T("מענה אוטומטי לשיחות", "Answer calls automatically"),
                Lang.T("יש בקשה שהמחשב יענה במקומכם לשיחות שנכנסות לטלפון המצומד: ישמיע למתקשר הודעה, ויקליט את מה שהוא משאיר.\n\nההקלטות נשארות במחשב הזה. אפשר לכבות בכל עת.",
                       "The computer is asked to answer calls to the paired phone for you: it plays a message to the caller and records what they leave.\n\nRecordings stay on this computer. You can turn it off at any time."));
            if (!ok) throw BridgeException.Forbidden("הבקשה נדחתה במחשב");
            Config.Set(KAllowed, true); Config.Save();
        }
        finally { One.Release(); }
    }

    private static async Task<object> Set(JsonElement b)
    {
        NotLocked();
        bool on = b.Bool("on", false);
        if (on) await Consent();
        string text = CleanText(b.Str("text"));
        // מה שלא נשלח נשאר: חלון "אחת שאלתי" משנה רק את ההפעלה ואת ההודעה הרגילה, ולא את מה שנקבע ב"אברך"
        bool own = b.TryGetProperty("greetings", out _), win = b.TryGetProperty("windows", out _) || b.TryGetProperty("plan", out _);
        var greets = own ? Greets(b) : Saved(); var plan = win ? Plan(b) : Config.GetList(KWindows).ToList(); string def = own ? CleanId(b.Str("def")) : Config.Get(KDef, ""); if (greets.All(g => g.Id != def)) def = "";
        // רק ההודעות שבשימוש חייבות להיות מוכנות
        var used = plan.Select(p => p.Split('-')).Select(p => p.Length == 3 ? p[2] : "").Append(def).ToHashSet();
        if (on && HebrewVoice() == null && greets.Append(new Greet_("", "", text)).Any(g => used.Contains(g.Id) && !File.Exists(Recorded(g.Id)) && g.Text.Any(c => c is >= 'א' and <= 'ת'))) throw new BridgeException("no_voice", "ב־Windows שבמחשב אין קול בעברית. מקליטים את ההודעה בקולכם, ומפעילים שוב", 409);
        var a = new System.Text.Json.Nodes.JsonArray(); foreach (string p in plan) a.Add(p);
        foreach (var old in Saved().Where(o => greets.All(g => g.Id != o.Id))) try { File.Delete(Recorded(old.Id)); } catch (IOException) { }
        Config.Set(KGreets, JsonSerializer.Serialize(greets)); Config.Set(KDef, def); if (b.Bool("reset", true)) Config.Set(KFaults, 0);
        Config.Set(KOn, on); Config.Set(KAlways, b.Bool("always", false)); Config.Set(KWindows, a); Config.Set(KText, text); Config.Set(KRecord, b.Bool("record", true));
        Config.Set(KWait, Math.Clamp(int.TryParse(b.Str("wait") ?? RawNum(b, "wait"), out int s) ? s : 15, 5, 40)); Config.Save();
        Start();
        return Status();
    }
    private static string RawNum(JsonElement b, string k) => b.ValueKind == JsonValueKind.Object && b.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetRawText() : null;

    // ---------- ההודעה למתקשר ----------

    private static global::Windows.Media.SpeechSynthesis.VoiceInformation HebrewVoice() { try { return global::Windows.Media.SpeechSynthesis.SpeechSynthesizer.AllVoices.FirstOrDefault(v => v.Language.StartsWith("he", StringComparison.OrdinalIgnoreCase)); } catch { return null; } }

    private static async Task<string> GreetingFile(string id)
    {
        if (File.Exists(Recorded(id))) return Recorded(id);
        string text = TextOf(id); if (text.Length == 0 && id.Length > 0) return await GreetingFile("");
        if (text.Length == 0) throw new BridgeException("no_text", "לא נכתבה הודעה", 409);
        return await SpeechFile(id, text);
    }
    internal static bool HasVoice => HebrewVoice() != null;
    /// <summary>ההקלטה של המשתמש, ואם אין כזאת — הטקסט בקול של Windows</summary>
    internal static async Task<string> SpeechFile(string id, string text)
    {
        if (File.Exists(Recorded(id))) return Recorded(id);
        using var syn = new global::Windows.Media.SpeechSynthesis.SpeechSynthesizer();
        var he = HebrewVoice(); if (he != null) syn.Voice = he; else if (text.Any(c => c is >= 'א' and <= 'ת')) throw new BridgeException("no_voice", "ב־Windows שבמחשב אין קול בעברית. מקליטים את ההודעה בקולכם", 409);
        using var st = await syn.SynthesizeTextToStreamAsync(text);
        string f = Path.Combine(Config.Dir, id == "hold" ? "hold-tts.wav" : "greeting-tts.wav");
        using (var i = st.AsStreamForRead()) using (var o = File.Create(f)) await i.CopyToAsync(o);
        return f;
    }

    /// <summary>השמעה לבדיקה, ברמקול של המחשב</summary>
    internal static Task Speaker(string f, int max = 0) => Task.Run(() => { using var p = new System.Media.SoundPlayer(f); if (max == 0) { p.PlaySync(); return; } var w = CallAudio.ParseWav(File.ReadAllBytes(f)); p.Play(); Thread.Sleep((int)Math.Min(max * 1000L, w.Bytes / (2L * w.Channels) * 1000 / w.Rate)); p.Stop(); });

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
                _greetId = CleanId(b.Str("id"));
                _greetTmp = Path.Combine(Config.Dir, "greeting-new.wav"); if (File.Exists(_greetTmp)) File.Delete(_greetTmp);
                Recorder.Start(_greetTmp, false); break;
            case "stop":
            case "cancel":
                if (_greetTmp == null || !string.Equals(Recorder.Current, _greetTmp, StringComparison.OrdinalIgnoreCase)) throw new BridgeException("no_rec", "אין עכשיו הקלטה של הודעה", 409);
                Recorder.Stop(); if (b.Str("action") == "stop") File.Move(_greetTmp, Recorded(_greetId), true); else File.Delete(_greetTmp); _greetTmp = null; break;
            case "delete": { string g = Recorded(CleanId(b.Str("id"))); if (File.Exists(g)) File.Delete(g); break; }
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
            try { Tick().GetAwaiter().GetResult(); } catch (Exception ex) { Config.Log("phone-auto: " + ex.GetType().Name + " " + ex.Message); }
            Thread.Sleep(1000);
        }
    }

    private static async Task Tick()
    {
        if (!Active() || HoldSound.On || _handling) { _ringing = null; return; }
        var s = PhoneLine.State();
        if (!s.Connected)
        {
            _ringing = null;
            if (DateTime.UtcNow < _nextConnect) return;
            _nextConnect = DateTime.UtcNow.AddSeconds(20);
            await PhoneLineApi.AutoConnect();
            return;
        }
        if (s.Call != "Incoming") { _ringing = null; return; }
        if (Recorder.Current.Length > 0) { _ringing = null; return; } // הקלטה של שיעור או חברותא: השתקת המיקרופון הייתה פוגעת בה
        _ringing ??= DateTime.UtcNow;
        if ((DateTime.UtcNow - _ringing.Value).TotalSeconds < Config.Get(KWait, 15)) return;
        _ringing = null; if (!Claim()) return;
        try { await Handle(s.Number, GreetAt(Config.GetList(KWindows), DateTime.UtcNow) ?? Config.Get(KDef, "")); } finally { _handling = false; }
    }

    private static bool Claim() { lock (Gate) { if (_handling) return false; return _handling = true; } }

    /// <summary>עונה עכשיו לשיחה שמצלצלת, עם ההודעה שמתאימה לשעה. מחזיר אם יש שיחה כזאת</summary>
    public static bool Now(string greet)
    {
        var s = PhoneLine.State(); if (s.Call != "Incoming" || Recorder.Current.Length > 0 || HoldSound.On || !Claim()) return false;
        if (greet.Length == 0) greet = GreetAt(Config.GetList(KWindows), DateTime.UtcNow) ?? Config.Get(KDef, "");
        if (greet.Length == 0 && Config.Get(KText, "").Length == 0) { Config.Set(KText, NowText); Config.Save(); }
        SafeTask.Run(async () =>
        {
            try { await Handle(s.Number, greet); }
            catch (BridgeException ex) { Tray.Notify(Program.AppName, ex.Message); }
            finally { _handling = false; }
        }, "phone-auto-now");
        return true;
    }
    private const string NowText = "שלום, אני באמצע הלימוד. אפשר להשאיר הודעה אחרי הצליל, ואחזור אליכם.";

    private static bool Talking() => PhoneLine.State().Call == "Talking";

    internal static async Task<bool> Until(Func<bool> f, double seconds, CancellationToken ct)
    {
        for (var end = DateTime.UtcNow.AddSeconds(seconds); DateTime.UtcNow < end && !ct.IsCancellationRequested; await Task.Delay(200)) if (f()) return true;
        return f();
    }

    /// <summary>
    /// הסדר חשוב: המיקרופונים מושתקים לפני המענה, והשיחה עצמה מושתקת מיד אחריו (כל עוד הקול בטלפון, המיקרופון שלו פתוח).
    /// רק כשהקול עבר למחשב והערוץ נפתח, מבטלים את השתקת השיחה: אז אין שום מיקרופון פתוח, ורק ההודעה עוברת.
    /// </summary>
    private static async Task Handle(string number, string greet)
    {
        string file = await GreetingFile(greet); // לפני המענה: אם אין מה להשמיע, לא עונים
        var m = new Message { Id = Guid.NewGuid().ToString("N")[..12], Number = number ?? "", Time = DateTime.Now.ToString("yyyy-MM-dd'T'HH:mm:ss"), File = "", Greet = greet };
        using var take = _take = new CancellationTokenSource(); var ct = take.Token; bool answered = false;
        using var mics = new CallAudio.MicMute();
        try
        {
            var before = CallAudio.List(true).Select(e => e.Id).ToHashSet();
            try { mics.Apply(); } catch (Exception) { throw new Fault_("mic"); }
            PhoneLine.Own();
            if (await PhoneLine.Ask("answer", "answer") != "Succeeded") { PhoneLine.Own(false); return; }
            if (!await Until(Talking, 10, ct)) return;
            answered = true;
            await PhoneLine.Ask("mute", "mute", 10);
            await PhoneLine.Ask("topc", "topc", 12);
            if (!await Until(() => PhoneLine.State().OnPc || !Talking(), 15, ct)) { if (!ct.IsCancellationRequested) throw new Fault_("stuck"); }
            CallAudio.Endpoint ch = null;
            if (Talking() && !ct.IsCancellationRequested && !await Until(() => (ch = CallAudio.PickPhone(CallAudio.List(true), before, PhoneLine.State().Name)) != null || !Talking(), 6, ct) && !ct.IsCancellationRequested) throw new Fault_("channel");
            if (ch != null && Talking() && !ct.IsCancellationRequested)
            {
                try { mics.Apply(ch.Name); } catch (Exception) { throw new Fault_("mic"); }
                if (await PhoneLine.Ask("unmute", "unmute", 10) != "Succeeded" && PhoneLine.State().Muted) throw new Fault_("unmute");
                await Task.Delay(700, CancellationToken.None);
                double peak;
                try { peak = await Task.Run(() => CallAudio.Play(file, ch.Id, ct)); }
                catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidDataException or IOException) { Config.Log("phone-auto play: " + ex.HResult.ToString("X8")); throw new Fault_("play"); }
                if (peak < 0.003 && !ct.IsCancellationRequested) throw new Fault_("silent");
                if (Config.Get(KRecord, true) && Talking() && !ct.IsCancellationRequested && Recorder.Current.Length == 0) await Record(m, ch.Id, ct);
                _last = "ok"; Config.Set(KFaults, 0); Config.Save();
            }
        }
        catch (Fault_ f)
        {
            m.Fault = _last = f.Message; Diag.Add("auto", f.Message);
            Config.Set(KFaults, Config.Get(KFaults, 0) + 1); Config.Save();
        }
        finally
        {
            _take = null;
            // לפני שהמיקרופון חוזר: מנתקים, אלא אם המשתמש לקח את השיחה
            if (answered && Talking() && !ct.IsCancellationRequested) { await PhoneLine.Ask("end", "end", 10); await Until(() => !Talking(), 4, CancellationToken.None); }
            else if (ct.IsCancellationRequested && Talking()) await PhoneLine.Ask("unmute", "unmute", 10);
        }
        if (!answered) return;
        Add(m);
        if (m.Fault.Length > 0) Tray.Notify(Program.AppName, FaultText(m.Fault) + (Config.Get(KFaults, 0) >= MaxFaults ? Lang.T(" המענה האוטומטי הושהה.", " Auto-answer is paused.") : ""));
        else if (!ct.IsCancellationRequested) Tray.Notify(Program.AppName, m.Sec > 0 ? Lang.T("הושארה הודעה בטלפון", "A phone message was left") : Lang.T("המחשב ענה לשיחה. לא הושארה הודעה", "A call was answered. No message was left"));
    }
    private sealed class Fault_ : Exception { public Fault_(string k) : base(k) { } }

    /// <summary>מה השתבש, במילים פשוטות. אותם קודים מוצגים גם ב"אברך"</summary>
    public static string FaultText(string k) => k switch
    {
        "stuck" => Lang.T("ענינו לשיחה, אבל הקול נשאר בטלפון ולא עבר למחשב. ההודעה לא הושמעה.", "The call was answered, but its sound stayed on the phone. The message was not played."),
        "channel" => Lang.T("ענינו לשיחה, אבל Windows לא פתח ערוץ קול לטלפון. ההודעה לא הושמעה.", "The call was answered, but Windows opened no sound channel to the phone. The message was not played."),
        "mic" => Lang.T("אי אפשר היה להשתיק את המיקרופון, ולכן ההודעה לא הושמעה.", "The microphone could not be muted, so the message was not played."),
        _ => Lang.T("ההודעה לא הושמעה למתקשר.", "The message was not played to the caller."),
    };

    private static async Task Record(Message m, string channel, CancellationToken ct)
    {
        string b = Path.Combine(Config.Dir, "beep.wav"); File.WriteAllBytes(b, Beep()); await Task.Run(() => CallAudio.Play(b, channel, ct));
        Directory.CreateDirectory(ChavrutaApi.Folder);
        string f = Path.Combine(ChavrutaApi.Folder, "הודעה " + DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss") + ".wav");
        // רק מה שנשמע במחשב, כלומר המתקשר. המיקרופון לא מוקלט
        Recorder.Start(f, true, false);
        var end = DateTime.UtcNow.AddSeconds(MaxSeconds);
        while (Talking() && DateTime.UtcNow < end && !ct.IsCancellationRequested) await Task.Delay(300);
        var (sec, silent) = Recorder.StopInfo();
        if (silent || sec < 2) { try { File.Delete(f); } catch (IOException) { } } else { m.File = f; m.Sec = sec; }
    }
}
