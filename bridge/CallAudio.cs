using System.Runtime.InteropServices;
using System.Text.Json;

namespace OtzariaBridge;

/// <summary>
/// הקול של המענה האוטומטי: ההודעה מושמעת ישירות לערוץ של הטלפון, והמיקרופונים של המחשב מושתקים כל הזמן הזה.
/// WHY: כששיחת Bluetooth עוברת למחשב, Windows פותח לטלפון התקן השמעה משלו (‏"Hands-Free"). מה שמושמע בו הוא מה שהמתקשר שומע.
/// עד 1.0.20 ההודעה הושמעה ברמקול, והגיעה למתקשר רק דרך המיקרופון, יחד עם כל מה שנשמע בחדר.
/// </summary>
public static class CallAudio
{
    public sealed record Endpoint(string Id, string Name);

    /// <summary>הערוץ של הטלפון מבין התקני ההשמעה: לפי שם הטלפון, ואם אין — ההתקן היחיד שהופיע רק עם השיחה. לא בטוח = null</summary>
    public static Endpoint PickPhone(IEnumerable<Endpoint> now, ICollection<string> before, string phone)
    {
        var hf = now.Where(e => e.Name.Contains("Hands-Free", StringComparison.OrdinalIgnoreCase) || e.Name.Contains("Hands Free", StringComparison.OrdinalIgnoreCase)).ToList();
        if (!string.IsNullOrWhiteSpace(phone))
        {
            var byName = hf.Where(e => Device(e.Name).Contains(phone.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
            if (byName.Count == 1) return byName[0];
            if (byName.Count > 1) hf = byName;
        }
        var fresh = hf.Where(e => !before.Contains(e.Id)).ToList();
        return fresh.Count == 1 ? fresh[0] : null;
    }

    /// <summary>שם המכשיר מתוך שם ההתקן: "Headset (Nokia Hands-Free AG Audio)" ← "Nokia Hands-Free AG Audio"</summary>
    public static string Device(string name)
    {
        int a = name.IndexOf('('), b = name.LastIndexOf(')');
        return a >= 0 && b > a ? name[(a + 1)..b].Trim() : name.Trim();
    }

    public static List<Endpoint> List(bool render)
    {
        var l = new List<Endpoint>();
        var en = Enumerator();
        try
        {
            Check(en.EnumAudioEndpoints(render ? 0 : 1, 1, out var all));
            Check(all.GetCount(out int n));
            for (int i = 0; i < n; i++)
                try { Check(all.Item(i, out var d)); Check(d.GetId(out string id)); l.Add(new(id, NameOf(d))); Marshal.ReleaseComObject(d); }
                catch (Exception ex) when (ex is COMException or InvalidCastException) { } // התקן שנעלם באמצע
            Marshal.ReleaseComObject(all);
        }
        finally { Marshal.ReleaseComObject(en); }
        return l;
    }

    // ------------------------------------------------------------ השתקת המיקרופונים

    private const string KMuted = "auto.mics";

    /// <summary>
    /// משתיק את כל המיקרופונים של המחשב, ומחזיר רק את אלה שהוא עצמו השתיק. הרשימה נשמרת לפני ההשתקה,
    /// ולכן גם אחרי קריסה או כיבוי באמצע שיחה הם חוזרים (RestoreMics, בעליית הגשר).
    /// </summary>
    public sealed class MicMute : IDisposable
    {
        private static readonly object Gate = new();
        private bool _done;
        public int Count { get; private set; }

        /// <summary>אפשר לקרוא שוב באמצע: מיקרופון שחובר בינתיים. phone: ההתקן של הטלפון, שממנו נשמע המתקשר, ואותו לא משתיקים</summary>
        public void Apply(string phone = null)
        {
            lock (Gate)
            {
                if (_done) return;
                var saved = Config.GetList(KMuted).ToList();
                foreach (var e in List(false))
                {
                    if (phone != null && string.Equals(Device(e.Name), Device(phone), StringComparison.OrdinalIgnoreCase)) continue;
                    if (saved.Contains(e.Id)) continue;
                    try
                    {
                        if (GetMute(e.Id)) continue; // המשתמש השתיק בעצמו: לא נוגעים, וגם לא מחזירים
                        saved.Add(e.Id); Save(saved);
                        SetMute(e.Id, true); Count++;
                    }
                    catch (Exception ex) { saved.Remove(e.Id); Save(saved); Config.Log("mic mute: " + ex.GetType().Name + " " + ex.HResult.ToString("X8")); throw; }
                }
            }
        }

        public void Dispose() { lock (Gate) { if (_done) return; _done = true; Restore(); } }
        internal static void Restore()
        {
            lock (Gate)
            {
                var left = new List<string>();
                foreach (string id in Config.GetList(KMuted))
                    try { SetMute(id, false); }
                    catch (Exception ex) { left.Add(id); Config.Log("mic restore: " + ex.HResult.ToString("X8")); } // מיקרופון שנותק: ננסה בעלייה הבאה
                Save(left);
            }
        }
        private static void Save(List<string> l) { var a = new System.Text.Json.Nodes.JsonArray(); foreach (string s in l) a.Add(s); Config.Set(KMuted, a); Config.Save(); }
    }

    public static void RestoreMics() { try { if (Config.GetList(KMuted).Length > 0) MicMute.Restore(); } catch (Exception ex) { Config.Log("mic restore: " + ex.Message); } }

    private static T Volume<T>(string id, Func<IAudioEndpointVolume, T> f)
    {
        var en = Enumerator(); IMMDevice d = null; object o = null;
        try { Check(en.GetDevice(id, out d)); var iid = typeof(IAudioEndpointVolume).GUID; Check(d.Activate(ref iid, 23, IntPtr.Zero, out o)); return f((IAudioEndpointVolume)o); }
        finally { if (o != null) Marshal.ReleaseComObject(o); if (d != null) Marshal.ReleaseComObject(d); Marshal.ReleaseComObject(en); }
    }
    private static bool GetMute(string id) => Volume(id, v => { Check(v.GetMute(out int m)); return m != 0; });
    private static void SetMute(string id, bool on) => Volume(id, v => { var g = Guid.Empty; Check(v.SetMute(on ? 1 : 0, ref g)); return 0; });

    // ------------------------------------------------------------ השמעה להתקן מסוים

    /// <summary>הפורמט והדגימות של WAV PCM ‏16 ביט. כל קובץ אחר: שגיאה</summary>
    public static (int Rate, int Channels, int From, int Bytes) ParseWav(byte[] b)
    {
        static bool Is(byte[] x, int at, string s) => at + 4 <= x.Length && System.Text.Encoding.ASCII.GetString(x, at, 4) == s;
        if (!Is(b, 0, "RIFF") || !Is(b, 8, "WAVE")) throw new InvalidDataException("not a wav");
        int rate = 0, ch = 0, p = 12;
        while (p + 8 <= b.Length)
        {
            int n = BitConverter.ToInt32(b, p + 4);
            if (Is(b, p, "fmt ") && p + 24 <= b.Length)
            {
                if (BitConverter.ToInt16(b, p + 22) != 16) throw new InvalidDataException("not 16 bit");
                ch = BitConverter.ToInt16(b, p + 10); rate = BitConverter.ToInt32(b, p + 12);
            }
            else if (Is(b, p, "data"))
            {
                if (rate <= 0 || ch is < 1 or > 2) throw new InvalidDataException("no format");
                int from = p + 8, len = n < 0 || n > b.Length - from ? b.Length - from : n;
                return (rate, ch, from, len / (2 * ch) * 2 * ch);
            }
            if (n < 0) break;
            p += 8 + n + (n & 1);
        }
        throw new InvalidDataException("no data");
    }

    /// <summary>משמיע קובץ להתקן אחד, עד הסוף. מחזיר את השיא שנשלח (0–1): אפס פירושו שלא נשלח קול</summary>
    public static double Play(string file, string endpoint, CancellationToken ct)
    {
        byte[] w = File.ReadAllBytes(file); var (rate, ch, from, bytes) = ParseWav(w);
        int frame = 2 * ch, total = bytes / frame, sent = 0, peak = 0;
        var en = Enumerator(); IMMDevice d = null; object oc = null, or = null; IntPtr fmt = IntPtr.Zero;
        try
        {
            Check(en.GetDevice(endpoint, out d));
            var iid = typeof(IAudioClient).GUID; Check(d.Activate(ref iid, 23, IntPtr.Zero, out oc)); var c = (IAudioClient)oc;
            fmt = Marshal.AllocHGlobal(18);
            Marshal.WriteInt16(fmt, 0, 1); Marshal.WriteInt16(fmt, 2, (short)ch); Marshal.WriteInt32(fmt, 4, rate); Marshal.WriteInt32(fmt, 8, rate * frame);
            Marshal.WriteInt16(fmt, 12, (short)frame); Marshal.WriteInt16(fmt, 14, 16); Marshal.WriteInt16(fmt, 16, 0);
            Check(c.Initialize(0, 0x80000000 | 0x08000000, 5_000_000, 0, fmt, IntPtr.Zero)); // המרת פורמט אוטומטית
            Check(c.GetBufferSize(out uint size));
            iid = typeof(IAudioRenderClient).GUID; Check(c.GetService(ref iid, out or)); var r = (IAudioRenderClient)or;
            bool started = false;
            while (sent < total && !ct.IsCancellationRequested)
            {
                Check(c.GetCurrentPadding(out uint pad));
                int n = (int)Math.Min(size - pad, total - sent);
                if (n > 0)
                {
                    Check(r.GetBuffer((uint)n, out IntPtr p));
                    int at = from + sent * frame;
                    Marshal.Copy(w, at, p, n * frame);
                    for (int i = at; i < at + n * frame; i += 2) peak = Math.Max(peak, Math.Abs((int)BitConverter.ToInt16(w, i)));
                    Check(r.ReleaseBuffer((uint)n, 0));
                    sent += n;
                }
                if (!started) { Check(c.Start()); started = true; }
                Thread.Sleep(40);
            }
            // מחכים שמה שבחוצץ יושמע
            for (int i = 0; i < 40 && !ct.IsCancellationRequested; i++) { Check(c.GetCurrentPadding(out uint pad)); if (pad == 0) break; Thread.Sleep(40); }
            Check(c.Stop());
        }
        finally
        {
            if (fmt != IntPtr.Zero) Marshal.FreeHGlobal(fmt);
            foreach (object o in new[] { or, oc, d, en }) if (o != null) Marshal.ReleaseComObject(o);
        }
        return peak / 32768.0;
    }

    // ------------------------------------------------------------ Core Audio

    private static IMMDeviceEnumerator Enumerator() => (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")));
    private static void Check(int hr) { if (hr < 0) Marshal.ThrowExceptionForHR(hr); }

    private static string NameOf(IMMDevice d)
    {
        if (d.OpenPropertyStore(0, out var s) < 0) return "";
        try
        {
            var k = new PropKey { Id = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), Pid = 14 }; // PKEY_Device_FriendlyName
            if (s.GetValue(ref k, out var v) < 0) return "";
            string name = v.Type == 31 ? Marshal.PtrToStringUni(v.Data) : "";
            PropVariantClear(ref v);
            return name ?? "";
        }
        finally { Marshal.ReleaseComObject(s); }
    }

    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropVariant v);
    [StructLayout(LayoutKind.Sequential)] private struct PropKey { public Guid Id; public int Pid; }
    [StructLayout(LayoutKind.Sequential)] private struct PropVariant { public short Type; public short A, B, C; public IntPtr Data, Data2; }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, uint mask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection { [PreserveSig] int GetCount(out int n); [PreserveSig] int Item(int i, out IMMDevice d); }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint clsCtx, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore s);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out int state);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore { [PreserveSig] int GetCount(out int n); [PreserveSig] int GetAt(int i, out PropKey k); [PreserveSig] int GetValue(ref PropKey k, out PropVariant v); }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr n);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr n);
        [PreserveSig] int GetChannelCount(out uint n);
        [PreserveSig] int SetMasterVolumeLevel(float db, ref Guid ctx);
        [PreserveSig] int SetMasterVolumeLevelScalar(float v, ref Guid ctx);
        [PreserveSig] int GetMasterVolumeLevel(out float db);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float v);
        [PreserveSig] int SetChannelVolumeLevel(uint ch, float db, ref Guid ctx);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint ch, float v, ref Guid ctx);
        [PreserveSig] int GetChannelVolumeLevel(uint ch, out float db);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint ch, out float v);
        [PreserveSig] int SetMute(int mute, ref Guid ctx);
        [PreserveSig] int GetMute(out int mute);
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

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioRenderClient { [PreserveSig] int GetBuffer(uint frames, out IntPtr data); [PreserveSig] int ReleaseBuffer(uint frames, uint flags); }
}
