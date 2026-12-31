// רכיב השיחות של אחת שאלתי. מבוסס על "דיבורית" מאת @YAHBDK, https://gitlab.com/YAHBDK/diburit (Apache 2.0, ר' LICENSE ו-NOTICE).
// השינויים כאן: זהות חבילה וכינוי משלו (AppxManifest.xml), קובץ בנייה, ופקודה אחת שנוספה: forget (שחרור הטלפון לתוכנה אחרת).
// HfpBridge - מפעיל את תפקיד הדיבורית (HFP Hands-Free) המובנה של Windows.
// Windows עצמו מעביר את הקול (SCO) לרמקול ולמיקרופון של המחשב.
// פרוטוקול: פקודות בשורות טקסט ב-stdin, אירועי JSON בשורות ב-stdout.
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.Calls;
using Windows.Devices.Enumeration;
using Windows.Foundation;
using Windows.Security.Authorization.AppCapabilityAccess;

static class AsyncExt
{
    // AsTask המובנה דורש את Windows SDK; זה תחליף קטן שמספיק לנו, עם מגבלת זמן
    public static async Task<T> ToTask<T>(this IAsyncOperation<T> op, int seconds = 45)
    {
        var tcs = new TaskCompletionSource<T>();
        op.Completed = (o, st) =>
        {
            try
            {
                if (st == AsyncStatus.Completed) tcs.TrySetResult(o.GetResults());
                else if (st == AsyncStatus.Canceled) tcs.TrySetCanceled();
                else tcs.TrySetException(o.ErrorCode ?? new Exception("async operation failed"));
            }
            catch (Exception ex) { tcs.TrySetException(ex); }
        };
        if (await Task.WhenAny(tcs.Task, Task.Delay(seconds * 1000)) != tcs.Task)
        {
            try { op.Cancel(); } catch (Exception) { }     // לא להשאיר בקשה תקועה ברקע
            throw new TimeoutException("Windows did not answer in time");
        }
        return await tcs.Task;
    }
}

static class HfpBridge
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern int GetCurrentPackageFullName(ref int length, StringBuilder name);

    static readonly object OutLock = new object();
    static StreamWriter Out;

    static PhoneLineTransportDevice device;
    static PhoneLineWatcher watcher;
    static PhoneLine line;
    static PhoneCall call;
    static string lastCallKey = "";
    static string callId = "";
    static PhoneCall second;            // שיחה נוספת: מצלצלת באמצע שיחה, או מוחזקת בהמתנה
    static string waitKey = "", waitId = "";
    static string lastList = "";       // לאבחון ביומן
    static int together;                // כמה בדיקות ברצף שתי השיחות פעילות יחד
    static bool autoRoute = true;
    static int routeTries;
    static DateTime settled = DateTime.MinValue;        // רגע אחרי החיבור: הטלפון אולי מעביר את הקול בעצמו
    static DateTime remoteSince = DateTime.MinValue;    // ממתי השיחה פעילה והקול לא עובר למחשב
    static bool wasLocal, stuckTold;
    static DateTime nextRoute = DateTime.MinValue;
    static volatile bool soundOnPc;     // יש שיחה פעילה והקול אמור להיות במחשב
    static DateTime nextLinkCheck = DateTime.MinValue;
    static bool linkDown;
    static int noAnswer;                // כמה בדיקות קשר רצופות נשארו בלי תשובה

    static string Esc(string s)
    {
        if (s == null) return "";
        var b = new StringBuilder();
        foreach (char c in s)
        {
            if (c == '"' || c == '\\') b.Append('\\').Append(c);
            else if (c < 32) b.AppendFormat("\\u{0:x4}", (int)c);
            else b.Append(c);
        }
        return b.ToString();
    }

    static void Emit(string ev, params string[] kv)
    {
        var b = new StringBuilder("{\"event\":\"" + Esc(ev) + "\"");
        for (int i = 0; i + 1 < kv.Length; i += 2)
            b.Append(",\"" + Esc(kv[i]) + "\":\"" + Esc(kv[i + 1]) + "\"");
        b.Append("}");
        lock (OutLock) { Out.WriteLine(b.ToString()); Out.Flush(); }
    }

    static string PackageName()
    {
        int len = 0;
        if (GetCurrentPackageFullName(ref len, null) == 15700) return "";
        var sb = new StringBuilder(len);
        return GetCurrentPackageFullName(ref len, sb) == 0 ? sb.ToString() : "";
    }

    static int Main()
    {
        Out = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
        var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        Emit("hello", "package", PackageName(), "os", Environment.OSVersion.Version + " ubr=" + ReadValue(
            Microsoft.Win32.RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "UBR"));

        var gate = new SemaphoreSlim(1, 1);
        var stop = new CancellationTokenSource();
        Task poll = Task.Run(() => PollLoop(gate, stop.Token));

        new Thread(SoundLoop) { IsBackground = true }.Start();

        string text;
        while ((text = input.ReadLine()) != null)   // סגירת התוכנה הראשית סוגרת גם אותנו
        {
            text = text.Trim();
            if (text == "quit") break;
            if (text.Length == 0) continue;
            int sp = text.IndexOf(' ');
            string cmd = sp < 0 ? text : text.Substring(0, sp);
            string arg = sp < 0 ? "" : text.Substring(sp + 1).Trim();
            gate.Wait();
            try { Run(cmd, arg).GetAwaiter().GetResult(); }
            catch (Exception ex)
            {
                Emit("error", "cmd", cmd, "message", ex.Message, "code", "0x" + ex.HResult.ToString("X8"));
            }
            finally { gate.Release(); }
        }
        stop.Cancel();
        try { poll.Wait(3000); } catch (AggregateException) { }
        Release();
        return 0;
    }

    static async Task Run(string cmd, string arg)
    {
        switch (cmd)
        {
            case "list": await ListDevices(); break;
            case "connect":
            case "connect1":                                    // ניסיון שקט ברקע
                try { await Connect(arg, cmd == "connect1" ? 1 : 6); }
                catch (Exception) { Release(); throw; }
                break;
            case "release": Release(); Emit("disconnected"); break;
            case "phonebook": Transfer("phonebook", () =>
            {
                using (var o = new Obex(arg, Obex.PhoneBook))
                    Emit("phonebook", "mac", arg, "data", Convert.ToBase64String(o.ReadPhoneBook()));
            }); break;
            case "calls": Transfer("calls", () =>
            {
                using (var o = new Obex(arg, Obex.PhoneBook))
                    Emit("calls", "mac", arg, "data", Convert.ToBase64String(o.ReadCalls()));
            }); break;
            case "disconnect": Release(true); Emit("disconnected"); break;
            // נוסף ב"אחת שאלתי": ביטול הרישום כדיבורית גם כשהטלפון רחוק או לא מחובר, כדי שתוכנה אחרת תוכל להירשם
            case "forget":
            {
                Release(true);
                string left = "none";
                var d = PhoneLineTransportDevice.FromId(arg);
                if (d != null)
                {
                    try { await d.RequestAccessAsync().ToTask(15); if (d.IsRegistered()) d.UnregisterApp(); left = d.IsRegistered().ToString(); }
                    catch (Exception ex) { left = "0x" + ex.HResult.ToString("X8"); }
                }
                Emit("result", "cmd", "forget", "status", left == "False" || left == "none" ? "Succeeded" : left);
                break;
            }
            case "dial": await Dial(arg); break;
            case "dialmore": await DialMore(arg); break;
            case "answer":
                Report("answer", Need().AcceptIncomingAsync().ToTask());
                break;
            case "end":
                if (Need().Status == PhoneCallStatus.Incoming) Report("reject", call.RejectIncomingAsync().ToTask());
                else Report("end", call.EndAsync().ToTask());
                break;
            case "second": await ToSecond(arg); break;
            case "rejectsecond":
                if (second == null || second.Status != PhoneCallStatus.Incoming) throw new InvalidOperationException("no second call");
                Report("rejectsecond", second.RejectIncomingAsync().ToTask());
                break;
            case "park": await Park(); break;
            case "resume": await Unpark(arg); break;
            case "mute": Report("mute", Need().MuteAsync().ToTask()); break;
            case "unmute": Report("unmute", Need().UnmuteAsync().ToTask()); break;
            case "dtmf": Report("dtmf", Need().SendDtmfKeyAsync(Key(arg), DtmfToneAudioPlayback.DoNotPlay).ToTask()); break;
            case "sound": { var m = new SoundMeter(); m.Refresh(); m.Sample(); Emit("sound", "levels", m.Report()); break; }
            case "topc":
                autoRoute = true; routeTries = 0;
                Report("topc", Need().ChangeAudioDeviceAsync(PhoneCallAudioDevice.LocalDevice).ToTask());
                break;
            case "tophone":
                autoRoute = false;
                Report("tophone", Need().ChangeAudioDeviceAsync(PhoneCallAudioDevice.RemoteDevice).ToTask());
                break;
            default: Emit("error", "cmd", cmd, "message", "unknown command", "code", ""); break;
        }
    }

    static int busy;

    // העברות ארוכות רצות בצד, כדי שאפשר יהיה לענות לשיחה באמצע
    static void Transfer(string name, Action work)
    {
        if (Interlocked.Exchange(ref busy, 1) == 1) { Emit("transfer_failed", "cmd", name, "code", "busy", "message", "busy"); return; }
        new Thread(() =>
        {
            try { work(); }
            catch (Exception ex)
            {
                var se = ex as System.Net.Sockets.SocketException;
                var oe = ex as ObexException;
                Emit("transfer_failed", "cmd", name, "message", ex.Message,
                     "code", se != null ? se.ErrorCode.ToString() : oe != null ? "0x" + oe.Code.ToString("X2") : "");
            }
            finally { Interlocked.Exchange(ref busy, 0); }
        }) { IsBackground = true }.Start();
    }

    static PhoneCall Need()
    {
        if (call == null) throw new InvalidOperationException("no active call");
        return call;
    }

    static void Report(string cmd, Task<PhoneCallOperationStatus> op)
    {
        if (!op.Wait(10000)) { Emit("result", "cmd", cmd, "status", "TimedOut"); return; }
        Emit("result", "cmd", cmd, "status", op.Result.ToString());
    }

    static DtmfKey Key(string s)
    {
        if (s == "*") return DtmfKey.Star;
        if (s == "#") return DtmfKey.Pound;
        if (s.Length == 1 && s[0] >= '0' && s[0] <= '9') return (DtmfKey)(s[0] - '0');
        throw new ArgumentException("bad key");
    }

    static async Task ListDevices()
    {
        string sel = PhoneLineTransportDevice.GetDeviceSelector(PhoneLineTransport.Bluetooth);
        var found = await DeviceInformation.FindAllAsync(sel).ToTask();
        foreach (var d in found) Emit("device", "id", d.Id, "name", d.Name);
        Emit("list_done", "count", found.Count.ToString());
    }

    static async Task Connect(string id, int max)
    {
        Release();
        device = PhoneLineTransportDevice.FromId(id);
        if (device == null) { Emit("connect_failed", "reason", "NoDevice"); return; }

        bool privacyOk = await PhoneCallsAllowed();
        await ReportReachable(id);

        // חובה לפני RegisterApp, אחרת Windows מחזיר Access Denied
        var access = await device.RequestAccessAsync().ToTask(30);
        Emit("step", "name", "RequestAccess", "value", access.ToString());
        if (access != DeviceAccessStatus.Allowed)
        {
            device = null;
            Emit("connect_failed", "reason", privacyOk ? access.ToString() : "PrivacyPhoneCalls");
            return;
        }

        // RegisterApp לא מחזיר תשובה, ולפעמים הרישום נקלט רק אחרי רגע
        bool reg = device.IsRegistered();
        for (int attempt = 1; attempt <= 2 && !reg; attempt++)
        {
            string note = "ok";
            try
            {
                if (attempt > 1) { try { device.UnregisterApp(); } catch (Exception) { } await Task.Delay(500); }
                device.RegisterApp();
            }
            catch (Exception ex) { note = "0x" + ex.HResult.ToString("X8") + " " + ex.Message.Trim(); }
            for (int i = 0; i < 8 && !(reg = device.IsRegistered()); i++) await Task.Delay(500);
            Emit("step", "name", "Register" + attempt, "value", note + ", registered=" + reg);
        }
        if (!reg && !privacyOk) { device = null; Emit("connect_failed", "reason", "PrivacyPhoneCalls"); return; }

        var store = await PhoneCallManager.RequestStoreAsync().ToTask();
        string want = device.DeviceId;
        var ready = new TaskCompletionSource<bool>();
        watcher = store.RequestLineWatcher();
        watcher.LineAdded += async (s, e) =>
        {
            try
            {
                var l = await PhoneLine.FromIdAsync(e.LineId).ToTask();
                if (l == null || l.Transport != PhoneLineTransport.Bluetooth) return;
                Emit("step", "name", "Line", "value", l.DisplayName + " | " + l.TransportDeviceId);
                if (string.Equals(l.TransportDeviceId, want, StringComparison.OrdinalIgnoreCase))
                { line = l; ready.TrySetResult(true); }
            }
            catch (Exception ex) { Emit("error", "cmd", "line", "message", ex.Message, "code", "0x" + ex.HResult.ToString("X8")); }
        };
        watcher.Start();
        // הטלפון לא תמיד עונה בפעם הראשונה. ממשיכים גם אם Windows טוען שלא נרשמנו: הקו עצמו הוא שקובע
        int tries = Math.Min(max, reg ? 6 : 2);
        for (int t = 1; t <= tries && (t == 1 || !ready.Task.IsCompleted); t++)      // לפחות פעם אחת, גם אם הקו כבר רשום
        {
            Emit("attempt", "n", t.ToString(), "of", tries.ToString());
            string result;
            bool ok = false;
            try { ok = await device.ConnectAsync().ToTask(40); result = ok.ToString(); }
            catch (Exception ex) { result = "0x" + ex.HResult.ToString("X8") + " " + ex.Message.Trim(); }
            Emit("step", "name", "Connect" + t, "value", result + ", routing=" + device.AudioRoutingStatus);
            await Task.WhenAny(ready.Task, Task.Delay(ok ? 10000 : max == 1 ? 500 : 5000));
        }
        // הקו יכול להיות רשום ב-Windows גם כשהטלפון רחוק. ברקע מודיעים "מחובר" רק כשהוא באמת כאן
        settled = DateTime.UtcNow.AddMilliseconds(600);
        if (ready.Task.IsCompleted && (max > 1 || await LinkState() == 1)) Emit("connected", "network", line.NetworkName);
        else { Release(); Emit("connect_failed", "reason", WindowsCallingBug() ? "WindowsBug" : reg ? "NoLine" : "NotRegistered"); }
    }

    // לפי מפתח תוכנה דומה: KB5135566 קלקל שיחות בלוטוס, ו-KB5143899 (מספר משנה 10253) תיקן
    static bool WindowsCallingBug()
    {
        int ubr, build = Environment.OSVersion.Version.Build;
        int.TryParse(ReadValue(Microsoft.Win32.RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "UBR"), out ubr);
        return (build == 26100 || build == 26200 || build == 26300) && ubr >= 10248 && ubr < 10253;
    }

    // RequestAccessAsync עלול להחזיר Allowed גם כשהרשאת "שיחות טלפון" חסומה, ואז הרישום נכשל בשקט
    static async Task<bool> PhoneCallsAllowed()
    {
        const string key = @"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\phoneCall";
        string machine = ReadValue(Microsoft.Win32.RegistryHive.LocalMachine, key);
        string user = ReadValue(Microsoft.Win32.RegistryHive.CurrentUser, key);
        string app = "?";
        try
        {
            var cap = AppCapability.Create("phoneCall");
            var st = cap.CheckAccess();
            if (st == AppCapabilityAccessStatus.UserPromptRequired) st = await cap.RequestAccessAsync().ToTask(30);
            app = st.ToString();
        }
        catch (Exception ex) { app = "0x" + ex.HResult.ToString("X8"); }
        Emit("step", "name", "PhoneCallsPrivacy", "value", "machine=" + machine + " user=" + user + " app=" + app);
        return machine != "Deny" && user != "Deny" && !app.StartsWith("Denied");
    }

    // לאבחון: האם הטלפון דלוק, מצומד ומחובר בכלל
    static async Task ReportReachable(string id)
    {
        string v;
        try
        {
            var m = System.Text.RegularExpressions.Regex.Match(id, "([0-9A-Fa-f]{12})_C");
            var bt = await Windows.Devices.Bluetooth.BluetoothDevice.FromBluetoothAddressAsync(
                Convert.ToUInt64(m.Groups[1].Value, 16)).ToTask(10);
            v = bt == null ? "not found" : "paired=" + bt.DeviceInformation.Pairing.IsPaired + " status=" + bt.ConnectionStatus;
            if (bt != null) bt.Dispose();
        }
        catch (Exception ex) { v = "0x" + ex.HResult.ToString("X8"); }
        Emit("step", "name", "Bluetooth", "value", v);
    }

    static string ReadValue(Microsoft.Win32.RegistryHive hive, string path, string name = "Value")
    {
        try
        {
            using (var b = Microsoft.Win32.RegistryKey.OpenBaseKey(hive, Microsoft.Win32.RegistryView.Registry64))
            using (var k = b.OpenSubKey(path))
                return k == null ? "none" : Convert.ToString(k.GetValue(name) ?? "none");
        }
        catch (Exception) { return "error"; }
    }

    static async Task Dial(string number)
    {
        if (line == null) throw new InvalidOperationException("not connected");
        var r = await line.DialWithResultAsync(number, number).ToTask();
        Emit("result", "cmd", "dial", "status", r.DialCallStatus.ToString());
        if (r.DialedCall != null) call = r.DialedCall;
    }

    // מחייג באמצע שיחה: הנוכחית עוברת להמתנה, ואם החיוג לא מצליח חוזרים אליה
    static async Task DialMore(string number)
    {
        if (line == null) throw new InvalidOperationException("not connected");
        string current = call != null && call.Status == PhoneCallStatus.Talking ? call.CallId : "", note = "", status;
        if (current != "")
        {
            string held = await Ask(call.HoldAsync());
            note = "hold=" + held;
            for (int i = 0; i < 8 && held == "Succeeded"; i++)
            {
                var c = await Find(current);
                if (c == null || c.Status != PhoneCallStatus.Talking) break;
                await Task.Delay(300);
            }
        }
        try
        {
            var r = await line.DialWithResultAsync(number, number).ToTask();
            status = r.DialCallStatus.ToString();
            if (status == "Succeeded" && r.DialedCall != null) call = r.DialedCall;
        }
        catch (Exception ex) { status = "0x" + ex.HResult.ToString("X8"); }
        if (status != "Succeeded" && current != "")
        {
            var c = await Find(current);
            if (c != null && c.Status == PhoneCallStatus.Held) note += " back=" + await Ask(c.ResumeFromHoldAsync());
        }
        Emit("result", "cmd", "dialmore", "status", status, "note", note);
    }

    static async Task PollLoop(SemaphoreSlim gate, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(400);
            if (line == null || !gate.Wait(0)) continue;
            bool failed = false;
            try { await CheckLink(); if (!linkDown) await PollCalls(); }
            catch (Exception ex) { failed = true; Emit("error", "cmd", "poll", "message", ex.Message, "code", "0x" + ex.HResult.ToString("X8")); }
            finally { gate.Release(); }
            if (failed) await Task.Delay(2000);         // אחרי השחרור, כדי ש"ענה" לא יחכה
        }
    }

    // 1 = הטלפון מחובר, 0 = לא, 1- = אין תשובה, למשל כשהבלוטוס במחשב כבוי
    static async Task<int> LinkState()
    {
        var m = System.Text.RegularExpressions.Regex.Match(device.DeviceId, "([0-9A-Fa-f]{12})_C");
        if (!m.Success) return 1;
        try
        {
            using (var bt = await Windows.Devices.Bluetooth.BluetoothDevice.FromBluetoothAddressAsync(
                Convert.ToUInt64(m.Groups[1].Value, 16)).ToTask(10))
                return bt == null ? -1 : bt.ConnectionStatus == Windows.Devices.Bluetooth.BluetoothConnectionStatus.Connected ? 1 : 0;
        }
        catch (Exception) { return -1; }
    }

    // הטלפון מתנתק לפעמים לבד. בודקים כל 5 שניות ומחברים שוב. אם זה לא מצליח תוך כמה שניות, התוכנה הראשית מתחילה חיבור חדש
    static async Task CheckLink()
    {
        if (DateTime.UtcNow < nextLinkCheck) return;
        nextLinkCheck = DateTime.UtcNow.AddSeconds(5);
        int state = await LinkState();
        noAnswer = state < 0 ? noAnswer + 1 : 0;
        if (state < 0 && (call != null || noAnswer < 2)) return;        // תשובה חסרה אחת לא מנתקת, ובוודאי לא שיחה
        if (state == 1 && !linkDown)
        {
            try { var fresh = await PhoneLine.FromIdAsync(line.Id).ToTask(8); if (fresh != null) line = fresh; }
            catch (Exception ex) { Emit("step", "name", "LineRefresh", "value", "0x" + ex.HResult.ToString("X8")); }
            return;
        }
        if (!linkDown)
        {
            linkDown = true;
            lastCallKey = ""; callId = ""; call = null; second = null; waitId = waitKey = ""; soundOnPc = false;
            Emit("link", "state", "lost");
        }
        bool ok = false;
        string r;
        try { ok = await device.ConnectAsync().ToTask(15); r = ok.ToString(); }
        catch (Exception ex) { r = "0x" + ex.HResult.ToString("X8"); }
        Emit("step", "name", "Reconnect", "value", r + ", link=" + state);
        // הטלפון יכול להתחבר ל-Windows גם בלי השיחות, לכן "חזר" רק אחרי חיבור שהצליח
        if (ok && await LinkState() == 1) { linkDown = false; Emit("link", "state", "back"); }
        nextLinkCheck = DateTime.UtcNow.AddSeconds(ok ? 1 : 5);
    }

    // בדקה הראשונה של כל שיחה: רושם ביומן אם באמת עובר קול, ואחרי 10 שניות מודיע
    static void SoundLoop()
    {
        while (true)
        {
            Thread.Sleep(200);
            if (!soundOnPc) continue;
            try
            {
                var m = new SoundMeter();
                bool told = false;
                for (int i = 0; i < 1200 && soundOnPc; i++)
                {
                    if (i % 40 == 0) m.Refresh();
                    m.Sample();
                    Thread.Sleep(50);
                    if (i % 40 == 39) Emit("sound", "levels", m.Report());
                    if (!told && (i >= 200 || m.Verdict() == "Heard"))
                    {
                        told = true;
                        Emit("soundcheck", "result", m.Verdict(), "phone_channel", m.HasPhoneChannel.ToString());
                    }
                }
            }
            catch (Exception ex) { Emit("error", "cmd", "sound", "message", ex.Message, "code", "0x" + ex.HResult.ToString("X8")); }
            while (soundOnPc) Thread.Sleep(200);
        }
    }

    static string Routing()
    {
        try { return device == null ? "" : device.AudioRoutingStatus.ToString(); } catch (Exception) { return "?"; }
    }

    static async Task PollCalls()
    {
        var res = await line.GetAllActivePhoneCallsAsync().ToTask();
        if (res.OperationStatus != PhoneLineOperationStatus.Succeeded) return;
        string list = List(res.AllActivePhoneCalls);
        if (list != lastList) { lastList = list; Emit("seen", "calls", list); }
        PhoneCall best = null;
        foreach (var c in res.AllActivePhoneCalls)
            if (Live(c) && (best == null || Rank(c) < Rank(best) || Rank(c) == Rank(best) && c.CallId == callId)) best = c;

        await PollSecond(res.AllActivePhoneCalls, best);
        if (best == null)
        {
            if (lastCallKey != "")
            {
                string seen = "";       // לאבחון: האם Windows אומר שהשיחה הסתיימה, או שאיבד אותה
                foreach (var c in res.AllActivePhoneCalls) seen += c.Status + " ";
                Emit("call", "status", "Ended", "number", "", "audio", "", "seen", seen.Trim(), "routing", Routing());
            }
            lastCallKey = ""; callId = ""; call = null; soundOnPc = false;
            return;
        }
        call = best;
        // שיחה שנענתה עכשיו: מותר לנסות שוב אחרי שנייה
        if (best.Status == PhoneCallStatus.Talking && !lastCallKey.StartsWith(best.CallId + "Talking"))
            nextRoute = DateTime.UtcNow.AddSeconds(routeTries == 0 ? 0 : 1);
        if (best.CallId != callId) { callId = best.CallId; routeTries = 0; nextRoute = settled; autoRoute = true; wasLocal = stuckTold = false; remoteSince = DateTime.MinValue; }

        var info = await best.GetPhoneCallInfoAsync().ToTask();
        string number = info == null ? "" : info.PhoneNumber;
        string dir = info == null ? "" : info.CallDirection.ToString();
        string key = callId + best.Status + best.AudioDevice + number + best.IsMuted;
        if (key != lastCallKey)
        {
            lastCallKey = key;
            Emit("call", "id", callId, "status", best.Status.ToString(), "number", number, "direction", dir,
                 "audio", best.AudioDevice.ToString(), "muted", best.IsMuted.ToString());
        }

        soundOnPc = best.Status == PhoneCallStatus.Talking && best.AudioDevice == PhoneCallAudioDevice.LocalDevice;

        // הבקשות מאושרות והקול לא זז: מודיעים פעם אחת
        if (soundOnPc) wasLocal = true;
        if (best.Status != PhoneCallStatus.Talking || soundOnPc || !autoRoute) remoteSince = DateTime.MinValue;
        else if (remoteSince == DateTime.MinValue) remoteSince = DateTime.UtcNow;
        else if (!wasLocal && !stuckTold && routeTries >= 2 && (DateTime.UtcNow - remoteSince).TotalSeconds > 5)
        {
            stuckTold = true;
            Emit("soundstuck", "tries", routeTries.ToString());
        }

        // לב התיקון: אם הקול נשאר בטלפון, להעביר אותו למחשב
        bool live = best.Status == PhoneCallStatus.Talking || best.Status == PhoneCallStatus.Dialing;
        if (autoRoute && live && best.AudioDevice != PhoneCallAudioDevice.LocalDevice
            && routeTries < 6 && DateTime.UtcNow >= nextRoute)
        {
            routeTries++;
            nextRoute = DateTime.UtcNow.AddSeconds(5);     // בקשה נוספת באמצע ההעברה עלולה להפיל את השיחה
            var st = await best.ChangeAudioDeviceAsync(PhoneCallAudioDevice.LocalDevice).ToTask();
            Emit("result", "cmd", "autoroute", "status", st.ToString(), "try", routeTries.ToString(), "routing", Routing());
        }
    }

    static bool Live(PhoneCall c) { return c.Status != PhoneCallStatus.Ended && c.Status != PhoneCallStatus.Lost; }

    static int Rank(PhoneCall c)        // מי השיחה הראשית כשיש כמה
    {
        return c.Status == PhoneCallStatus.Talking ? 0 : c.Status == PhoneCallStatus.Dialing ? 1 : c.Status == PhoneCallStatus.Held ? 2 : 3;
    }

    // מודיע על השיחה השנייה. on = מצלצלת, held = בהמתנה, joined = שתיהן פעילות יחד, taken = היא הראשית עכשיו, gone = הסתיימה
    static async Task PollSecond(IReadOnlyList<PhoneCall> all, PhoneCall best)
    {
        PhoneCall other = null, also = null;
        if (best != null)
            foreach (var c in all)
            {
                if (c.CallId == best.CallId) continue;
                if (c.Status == PhoneCallStatus.Incoming || c.Status == PhoneCallStatus.Held && other == null) other = c;
                else if (c.Status == PhoneCallStatus.Talking && best.Status == PhoneCallStatus.Talking) also = c;
            }
        together = also == null ? 0 : together + 1;
        if (other == null && also != null)
        {
            if (together < 3) return;       // ברגע של מעבר בין שיחות שתיהן יכולות להיראות פעילות
            other = also;
        }
        if (waitId != "" && (other == null || other.CallId != waitId))
        {
            bool alive = false;
            foreach (var c in all) if (c.CallId == waitId && Live(c)) alive = true;
            waitId = waitKey = "";
            Emit("waiting", "state", alive ? "taken" : "gone");
        }
        second = other;
        if (other == null) return;
        var info = await other.GetPhoneCallInfoAsync().ToTask();
        string number = info == null ? "" : info.PhoneNumber, state = other.Status == PhoneCallStatus.Incoming ? "on" : other.Status == PhoneCallStatus.Held ? "held" : "joined";
        string key = other.CallId + state + number;
        if (key == waitKey) return;
        waitId = other.CallId; waitKey = key;
        Emit("waiting", "id", other.CallId, "state", state, "number", number);
    }

    static async Task<PhoneCall> Find(string id)
    {
        var res = await line.GetAllActivePhoneCallsAsync().ToTask(10);
        if (res.OperationStatus == PhoneLineOperationStatus.Succeeded)
            foreach (var c in res.AllActivePhoneCalls) if (c.CallId == id && Live(c)) return c;
        return null;
    }

    static async Task<bool> Talks(string id, int times)
    {
        for (int i = 1; ; i++)
        {
            var c = await Find(id);
            if (c == null) return false;
            if (c.Status == PhoneCallStatus.Talking) return true;
            if (i >= times) return false;
            await Task.Delay(300);
        }
    }

    static async Task<string> Ask(IAsyncOperation<PhoneCallOperationStatus> op)
    {
        try { return (await op.ToTask(10)).ToString(); }
        catch (Exception ex) { return "0x" + ex.HResult.ToString("X8"); }
    }

    static IAsyncOperation<PhoneCallOperationStatus> Take(PhoneCall c)
    {
        return c.Status == PhoneCallStatus.Incoming ? c.AcceptIncomingAsync() : c.ResumeFromHoldAsync();
    }

    // עונה, משתיק את המיקרופון ומעביר להמתנה. את מה שהצד השני שומע בהמתנה משמיעה חברת הטלפון.
    // kind: held = בהמתנה, muted = הטלפון סירב להמתנה והמיקרופון מושתק, open = לא זה ולא זה
    static async Task Park()
    {
        var c = Need();
        string id = c.CallId;
        if (c.Status == PhoneCallStatus.Incoming)
        {
            string took = await Ask(c.AcceptIncomingAsync());
            if (took != "Succeeded") { Emit("result", "cmd", "park", "status", took); return; }
        }
        string mute = await Ask(c.MuteAsync());         // מיד, כדי שלא ישמעו את החדר
        bool talks = await Talks(id, 10);
        c = await Find(id) ?? c;
        if (mute != "Succeeded") mute = await Ask(c.MuteAsync());
        string hold = await Ask(c.HoldAsync());
        Emit("result", "cmd", "park", "status", "Succeeded", "kind", hold == "Succeeded" ? "held" : mute == "Succeeded" ? "muted" : "open",
             "note", "talks=" + talks + " mute=" + mute + " hold=" + hold);
    }

    static async Task Unpark(string kind)
    {
        var c = Need();
        string back = "Succeeded", note = "was=" + c.Status;
        if (kind == "held" || c.Status == PhoneCallStatus.Held)
        {
            back = await Ask(c.ResumeFromHoldAsync());
            if (back != "Succeeded" && await Talks(c.CallId, 2)) { note += " resume=" + back; back = "Succeeded"; }
        }
        string open = back == "Succeeded" ? await Ask(c.UnmuteAsync()) : "";
        Emit("result", "cmd", "resume", "status", back, "note", note + " unmute=" + open);
        if (open != "" && open != "Succeeded") Emit("result", "cmd", "unmute", "status", open);
    }

    // עונה לשיחה הממתינה, או חוזר לשיחה שבהמתנה. הנוכחית עוברת להמתנה ולא מתנתקת.
    // מבקשים מהטלפון פעם אחת בלבד: יש טלפון שמחליף ולא מודיע על כך, ובקשה נוספת הייתה מחליפה בחזרה.
    // seen=same: הטלפון אישר, אבל ב-Windows לא השתנה כלום. התוכנה הראשית מחליפה אז את השמות בעצמה.
    // arg: "quick" כשידוע שהטלפון לא מודיע. אחרי החלפה כזאת Windows כבר לא שולח בקשות נוספות.
    static async Task ToSecond(string arg)
    {
        bool quick = arg == "quick";
        PhoneCall target = second ?? (call != null && call.Status == PhoneCallStatus.Held ? call : null);
        if (target == null) throw new InvalidOperationException("no second call");
        string id = target.CallId, kind = target.Status.ToString(), current = second != null && call != null ? call.CallId : "";
        var clock = System.Diagnostics.Stopwatch.StartNew();
        string take = await Ask(Take(target)), note = "take=" + take + " ms=" + clock.ElapsedMilliseconds;
        bool ok = await Talks(id, kind == "Incoming" ? 8 : quick ? 1 : 4);
        var active = ok || take == "Succeeded" || current == "" ? null : await Find(current);
        if (active != null && active.Status == PhoneCallStatus.Talking)      // הטלפון סירב: קודם להעביר את הנוכחית להמתנה
        {
            note += " hold=" + await Ask(active.HoldAsync());
            target = await Find(id);
            if (target != null) { take = await Ask(Take(target)); note += " again=" + take; ok = await Talks(id, 8); }
            active = ok || take == "Succeeded" ? null : await Find(current);
            if (active != null && active.Status == PhoneCallStatus.Held) note += " back=" + await Ask(active.ResumeFromHoldAsync());
        }
        Emit("result", "cmd", "second", "status", ok || take == "Succeeded" ? "Succeeded" : "OtherFailure",
             "kind", kind, "seen", ok ? "changed" : "same", "note", note + " all=" + await All());
    }

    // כל השיחות כמו ש-Windows רואה אותן, ליומן
    static async Task<string> All()
    {
        var res = await line.GetAllActivePhoneCallsAsync().ToTask(10);
        if (res.OperationStatus != PhoneLineOperationStatus.Succeeded) return res.OperationStatus.ToString();
        string s = List(res.AllActivePhoneCalls) + " direct=";
        foreach (var c in res.AllActivePhoneCalls)      // אולי כאן המצב מעודכן יותר מאשר ברשימה
        {
            try { var x = PhoneCall.GetFromId(c.CallId); s += c.CallId + ":" + (x == null ? "-" : x.Status.ToString()) + " "; }
            catch (Exception ex) { s += "0x" + ex.HResult.ToString("X8") + " "; }
        }
        return s.Trim();
    }

    static string List(IReadOnlyList<PhoneCall> all)
    {
        string s = "";
        foreach (var c in all) s += c.CallId + ":" + c.Status + " ";
        return s.Trim();
    }

    // הרישום כדיבורית נשאר גם בין ניסיונות וגם אחרי סגירה. מבטלים אותו רק כשהמשתמש לוחץ "נתק"
    static void Release(bool forget = false)
    {
        if (watcher != null) { try { watcher.Stop(); } catch (Exception) { } watcher = null; }
        line = null; call = null; lastCallKey = ""; callId = ""; second = null; waitId = waitKey = ""; noAnswer = 0; soundOnPc = false; linkDown = false;
        if (device != null)
        {
            if (forget) try { if (device.IsRegistered()) device.UnregisterApp(); } catch (Exception) { }
            device = null;
        }
    }
}
