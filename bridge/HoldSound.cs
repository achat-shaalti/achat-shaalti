using System.Text.Json;

namespace OtzariaBridge;

/// <summary>
/// המתנה עם קול (1.0.22): מי שמחכה בקו שומע מוזיקה, קובץ של המשתמש, או הודעה "אני באמצע ללמוד" ואחריה מוזיקה.
/// זו אינה ההמתנה של הרשת (park): שם הרשת קובעת מה נשמע. כאן השיחה נשארת פתוחה, המיקרופונים מושתקים,
/// והקול מושמע ישר לערוץ של הטלפון, באותה דרך של המענה האוטומטי (CallAudio).
/// את מי שמחכה ממשיכים לשמוע. בחזרה לשיחה כל דבר חוזר למצבו: המיקרופונים, ההשתקה, והקול בטלפון או במחשב.
/// </summary>
public static class HoldSound
{
    private const string KKind = "hold.kind", KText = "hold.text", KFile = "hold.name";
    public const int MaxFileMinutes = 10;
    private const string DefText = "שלום, אני באמצע ללמוד. נשארים על הקו, ואני חוזר אליכם בעוד רגע.";
    private static readonly object Gate = new();
    private static readonly SemaphoreSlim OneFile = new(1, 1);
    private static CancellationTokenSource _stop, _piece;
    private static string[] _list; private static string _kind = ""; private static Task _run = Task.CompletedTask;

    /// <summary>מה נשמע עכשיו: music / learn / file. ריק = אין המתנה עם קול</summary>
    public static string Kind { get { lock (Gate) return _kind; } }
    public static bool On => Kind.Length > 0;
    /// <summary>ברירת המחדל של כפתור ההמתנה. off = ההמתנה של הרשת</summary>
    public static string Default => Clean(Config.Get(KKind, "music"));
    public static string Clean(string k) => k is "music" or "learn" or "file" or "off" ? k : "music";
    private static string MusicFile => Path.Combine(Config.Dir, "hold-music.wav");
    private static string UserFile => Path.Combine(Config.Dir, "hold-file.wav");
    public static bool HasFile => File.Exists(UserFile);

    public static void Register()
    {
        Server.Route("/phone/hold/status", _ => Status());
        Server.Route("/phone/hold/set", b =>
        {
            NotLocked();
            if (b.Str("kind") is { } k) Config.Set(KKind, Clean(k));
            if (b.Str("text") is { } t) Config.Set(KText, PhoneAuto.CleanText(t));
            Config.Save(); return Status();
        });
        Server.Route("/phone/hold/start", async b => { await Start(b.Str("kind")); return Status(); });
        Server.Route("/phone/hold/stop", async _ => { await Stop(); return Status(); });
        Server.Route("/phone/hold/file", async _ => { await PickFile(); return Status(); });
        Server.Route("/phone/hold/test", async b => { NotLocked(); var l = await Files(Clean(b.Str("kind") ?? Default)); await PhoneAuto.Speaker(l[0], 12); return new { played = true }; });
    }

    private static void NotLocked() { if (Kiosk.IsActive) throw new BridgeException("locked", "המחשב נעול. הפעולה אינה זמינה בזמן נעילה", 423); }
    private static object Status() => new { on = Kind, kind = Default, text = Config.Get(KText, DefText), recorded = File.Exists(PhoneAuto.Recorded("hold")), voice = PhoneAuto.HasVoice, file = HasFile ? Config.Get(KFile, "") : "" };

    /// <summary>הקבצים שמושמעים בזה אחר זה, שוב ושוב</summary>
    private static async Task<string[]> Files(string kind)
    {
        string text = Config.Get(KText, DefText); if (text.Length == 0) text = DefText;
        return kind switch
        {
            "file" => HasFile ? new[] { UserFile } : throw new BridgeException("no_file", "עוד לא נבחר קובץ להמתנה", 409),
            "learn" => new[] { await PhoneAuto.SpeechFile("hold", text), Music() },
            _ => new[] { Music() },
        };
    }
    private static string Music() { if (!File.Exists(MusicFile)) { File.WriteAllBytes(MusicFile + ".tmp", Melody()); File.Move(MusicFile + ".tmp", MusicFile, true); } return MusicFile; }

    /// <summary>מנגינה שקטה שחוברה כאן, כדי שלא יהיה צורך ברישיון. ‏16kHz מונו, בתחום שטלפון מעביר</summary>
    public static byte[] Melody()
    {
        const double beat = 0.62; const int rate = Recorder.Rate;
        // צליל (חצאי טונים מ-A4), אורך ברבעים
        (int N, double B)[] tune =
        {
            (-7, 1), (-3, 1), (0, 2), (-2, 1), (-3, 1), (-5, 2), (-7, 1), (-5, 1), (-3, 1), (0, 1), (-2, 4),
            (0, 1), (3, 1), (5, 2), (3, 1), (0, 1), (-2, 2), (-3, 1), (-5, 1), (-2, 1), (-3, 1), (-7, 4),
        };
        int[] bass = { -7, -12, -14, -9, -7, -12, -14, -7 };
        double beats = tune.Sum(t => t.B); int total = (int)((beats * beat + 1.2) * rate); var mix = new double[total];
        void Tone(int semi, double at, double len, double amp)
        {
            double f = 440 * Math.Pow(2, semi / 12.0); int from = (int)(at * rate), n = Math.Min(total - from, (int)((len + 0.9) * rate));
            for (int i = 0; i < n; i++)
            {
                double t = i / (double)rate, env = Math.Min(1, t / 0.03) * Math.Exp(-t * 1.5) * Math.Min(1, (n - i) / (0.05 * rate));
                mix[from + i] += amp * env * (Math.Sin(2 * Math.PI * f * t) + 0.28 * Math.Sin(4 * Math.PI * f * t) + 0.08 * Math.Sin(6 * Math.PI * f * t));
            }
        }
        double p = 0; foreach (var (n, b) in tune) { Tone(n, p * beat, b * beat, 0.16); p += b; }
        for (int i = 0; i < bass.Length && i * 4 < beats; i++) { Tone(bass[i], i * 4 * beat, 2 * beat, 0.08); Tone(bass[i] + 7, (i * 4 + 2) * beat, 2 * beat, 0.05); }
        using var m = new MemoryStream(); Recorder.WriteHeader(m, total * 2L); m.Position = 44;
        foreach (double v in mix) { short s = (short)(Math.Clamp(v, -0.9, 0.9) * 32767); m.WriteByte((byte)s); m.WriteByte((byte)(s >> 8)); }
        return m.ToArray();
    }

    /// <summary>מתחיל, או מחליף באמצע את מה שנשמע. חוזר כשהקול כבר נשמע אצל מי שמחכה</summary>
    public static async Task Start(string kind)
    {
        NotLocked(); kind = Clean(kind ?? Default); if (kind == "off") kind = "music";
        var s = PhoneLine.State();
        if (s.Call != "Talking") throw new BridgeException("no_call", "אין עכשיו שיחה שאפשר להעביר להמתנה", 409);
        if (PhoneAuto.Handling) throw new BridgeException("busy", "המענה האוטומטי מטפל עכשיו בשיחה", 409);
        var files = await Files(kind);
        TaskCompletionSource<string> ready;
        lock (Gate)
        {
            if (_kind.Length > 0) { _kind = kind; _list = files; try { _piece?.Cancel(); } catch (ObjectDisposedException) { } return; }
            _kind = kind; _list = files; _stop = new CancellationTokenSource(); ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var ct = _stop.Token; _run = Task.Run(() => Run(s, ready, ct));
        }
        string bad = await ready.Task;
        if (bad.Length > 0) throw new BridgeException("hold_" + bad, FaultText(bad), 409);
    }

    public static async Task Stop()
    {
        Task r; lock (Gate) { r = _run; try { _stop?.Cancel(); } catch (ObjectDisposedException) { } }
        await Task.WhenAny(r, Task.Delay(15000));
    }

    public static string FaultText(string k) => k switch
    {
        "mic" => Lang.T("אי אפשר היה להשתיק את המיקרופון, ולכן ההמתנה לא הופעלה", "The microphone could not be muted, so hold was not started"),
        "stuck" => Lang.T("הקול נשאר בטלפון ולא עבר למחשב, ולכן אי אפשר להשמיע בהמתנה", "The sound stayed on the phone, so nothing can be played on hold"),
        "ended" => Lang.T("השיחה הסתיימה", "The call ended"),
        _ => Lang.T("לא נמצא ערוץ הקול של הטלפון, ולכן אי אפשר להשמיע בהמתנה", "The phone's sound channel was not found, so nothing can be played on hold"),
    };

    private static bool Talking() => PhoneLine.State().Call == "Talking";

    private static async Task Run(PhoneLine.Snapshot was, TaskCompletionSource<string> ready, CancellationToken stop)
    {
        // כשהשיחה נגמרת הקול נעצר מיד, גם באמצע קובץ
        using var end = CancellationTokenSource.CreateLinkedTokenSource(stop); var ct = end.Token;
        _ = Task.Run(async () => { while (!ct.IsCancellationRequested) { if (!Talking()) { try { end.Cancel(); } catch (ObjectDisposedException) { } return; } await Task.Delay(300); } });
        using var mics = new CallAudio.MicMute();
        try
        {
            var before = was.OnPc ? new HashSet<string>() : CallAudio.List(true).Select(e => e.Id).ToHashSet();
            // הסדר כמו במענה האוטומטי: קודם משתיקים, ורק כשאין מיקרופון פתוח מבטלים את השתקת השיחה
            try { mics.Apply(); } catch (Exception) { throw new Fault("mic"); }
            if (!was.Muted) await PhoneLine.Ask("mute", "mute", 10);
            PhoneLine.Own();
            if (!was.OnPc) { await PhoneLine.Ask("topc", "topc", 12); if (!await PhoneAuto.Until(() => PhoneLine.State().OnPc || !Talking(), 15, ct) && !ct.IsCancellationRequested) throw new Fault("stuck"); }
            CallAudio.Endpoint ch = null;
            await PhoneAuto.Until(() => (ch = CallAudio.PickPhone(CallAudio.List(true), before, PhoneLine.State().Name)) != null || !Talking(), 6, ct);
            if (!Talking()) throw new Fault("ended");
            if (ct.IsCancellationRequested) return;
            if (ch == null) throw new Fault("channel");
            try { mics.Apply(ch.Name); } catch (Exception) { throw new Fault("mic"); }
            if (await PhoneLine.Ask("unmute", "unmute", 10) != "Succeeded" && PhoneLine.State().Muted) throw new Fault("channel");
            ready.TrySetResult("");
            for (int i = 0; !ct.IsCancellationRequested; i++)
            {
                string[] list; CancellationToken pt; CancellationTokenSource piece = CancellationTokenSource.CreateLinkedTokenSource(ct);
                lock (Gate) { list = _list; _piece = piece; pt = piece.Token; }
                try { CallAudio.Play(list[i % list.Length], ch.Id, pt); }
                finally { lock (Gate) { if (!ReferenceEquals(list, _list)) i = -1; _piece = null; } piece.Dispose(); }
                await Task.Delay(400, CancellationToken.None);
            }
        }
        catch (Fault f) { Diag.Add("hold", f.Message); if (!ready.TrySetResult(f.Message)) Tray.Notify(Program.AppName, FaultText(f.Message)); }
        catch (Exception ex)
        {
            Config.Log("hold: " + ex.GetType().Name + " " + ex.HResult.ToString("X8")); Diag.Add("hold", "play");
            if (!ready.TrySetResult("play")) Tray.Notify(Program.AppName, Lang.T("הקול בהמתנה נעצר. מי שמחכה שומע שקט", "The hold sound stopped. The caller hears silence"));
        }
        finally
        {
            ready.TrySetResult("ended");
            try
            {
                if (Talking())
                {
                    // מי שהיה מושתק לפני ההמתנה חוזר מושתק, עוד לפני שהמיקרופונים נפתחים
                    if (was.Muted) await PhoneLine.Ask("mute", "mute", 10); else if (PhoneLine.State().Muted) await PhoneLine.Ask("unmute", "unmute", 10);
                    if (!was.OnPc && PhoneLine.State().OnPc) await PhoneLine.Ask("tophone", "tophone", 12);
                }
            }
            catch (Exception ex) { Config.Log("hold back: " + ex.GetType().Name); }
            mics.Dispose();
            lock (Gate) { _kind = ""; _list = null; _stop?.Dispose(); _stop = null; }
        }
    }
    private sealed class Fault : Exception { public Fault(string k) : base(k) { } }

    /// <summary>המשתמש בוחר קובץ בחלון של המחשב, והוא מומר ל-WAV</summary>
    private static async Task PickFile()
    {
        NotLocked();
        if (!await OneFile.WaitAsync(0)) throw new BridgeException("busy", "חלון הבחירה כבר פתוח במחשב", 409);
        try
        {
            var pick = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            Tray.Invoke(() =>
            {
                try
                {
                    using var top = new Form { TopMost = true, ShowInTaskbar = false, Opacity = 0, StartPosition = FormStartPosition.CenterScreen }; top.Show(); top.Activate();
                    using var d = new OpenFileDialog { Title = Lang.T("מה יישמע בהמתנה", "What plays on hold"), Filter = Lang.T("קובצי שמע", "Audio files") + "|*.mp3;*.wav;*.m4a;*.wma;*.aac;*.flac" };
                    pick.TrySetResult(d.ShowDialog(top) == DialogResult.OK ? d.FileName : "");
                }
                catch (Exception ex) { Config.Log("hold pick: " + ex.GetType().Name); pick.TrySetResult(""); }
            });
            string f = await pick.Task; if (f.Length == 0) return;
            string tmp = UserFile + ".tmp.wav";
            try
            {
                var src = await global::Windows.Storage.StorageFile.GetFileFromPathAsync(f);
                var dir = await global::Windows.Storage.StorageFolder.GetFolderFromPathAsync(Config.Dir);
                var dst = await dir.CreateFileAsync(Path.GetFileName(tmp), global::Windows.Storage.CreationCollisionOption.ReplaceExisting);
                var prof = global::Windows.Media.MediaProperties.MediaEncodingProfile.CreateWav(global::Windows.Media.MediaProperties.AudioEncodingQuality.Low);
                prof.Audio = global::Windows.Media.MediaProperties.AudioEncodingProperties.CreatePcm(Recorder.Rate, 1, 16);
                var t = new global::Windows.Media.Transcoding.MediaTranscoder { TrimStopTime = TimeSpan.Zero };
                var info = await src.Properties.GetMusicPropertiesAsync(); if (info.Duration > TimeSpan.FromMinutes(MaxFileMinutes)) t.TrimStopTime = info.Duration - TimeSpan.FromMinutes(MaxFileMinutes);
                var r = await t.PrepareFileTranscodeAsync(src, dst, prof);
                if (!r.CanTranscode) throw new InvalidDataException(r.FailureReason.ToString());
                await r.TranscodeAsync().AsTask();
                CallAudio.ParseWav(File.ReadAllBytes(tmp)); File.Move(tmp, UserFile, true);
            }
            catch (Exception ex) { Config.Log("hold file: " + ex.GetType().Name + " " + ex.HResult.ToString("X8")); throw new BridgeException("bad_file", "אי אפשר לקרוא את הקובץ. מנסים קובץ אחר, למשל MP3 או WAV", 409); }
            finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { } }
            Config.Set(KFile, Path.GetFileNameWithoutExtension(f)); Config.Set(KKind, "file"); Config.Save();
        }
        finally { OneFile.Release(); }
    }
}
