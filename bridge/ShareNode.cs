using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace OtzariaBridge;

/// <summary>מה שהליבה צריכה מהמחשב: אחסון מוצפן, יומן, תיקייה, והודעה על מה שהגיע. כך היא נבדקת גם בלי Windows</summary>
public interface IShareHost
{
    byte[] Load(string name);
    void Save(string name, byte[] data);
    void Remove(string name);
    void Log(string s);
    /// <summary>המחשב נעול, ולכן השיתוף מושהה</summary>
    bool Paused { get; }
    /// <summary>המשתמש עובד בלי אינטרנט: אין חיבור מרחוק</summary>
    bool Offline { get; }
    string InboxDir { get; }
    void Arrived(ShareMsg m, string who);
    void PairAsked(string name, string code);
    void PairEnded(bool ok, string name);
}

public sealed class ShareFriend
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("kol")] public string Kol { get; set; } = "";
    /// <summary>סוד משותף מהחיבור הראשון. משמש רק לזיהוי בגילוי, ולא להצפנה</summary>
    [JsonPropertyName("sec")] public string Secret { get; set; } = "";
    [JsonPropertyName("blocked")] public bool Blocked { get; set; }
    [JsonPropertyName("last")] public long Last { get; set; }
    /// <summary>תמונה קטנה (JPEG, base64) שהחבר בחר, או ריק</summary>
    [JsonPropertyName("img")] public string Img { get; set; } = "";
}
public sealed class ShareFile
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("sha")] public string Sha { get; set; } = "";
    /// <summary>הקובץ במחשב הזה: אצל השולח המקור, ואצל המקבל התוצאה. לא יוצא מהמחשב</summary>
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    /// <summary>new / wanted / got / no / fail</summary>
    [JsonPropertyName("state")] public string State { get; set; } = "new";
    [JsonPropertyName("done")] public long Done { get; set; }
}
public sealed class ShareMsg
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    /// <summary>text / q / a / chidush / file, ובלי תצוגה: close / no / got / me (תמונה וכולל, מגרסה 2)</summary>
    [JsonPropertyName("kind")] public string Kind { get; set; } = "text";
    [JsonPropertyName("text")] public string Text { get; set; } = "";
    [JsonPropertyName("re")] public string Re { get; set; } = "";
    [JsonPropertyName("quote")] public string Quote { get; set; } = "";
    [JsonPropertyName("refs")] public List<ShareRef> Refs { get; set; } = new();
    [JsonPropertyName("time")] public long Time { get; set; }
    [JsonPropertyName("g")] public string Group { get; set; } = "";
    [JsonPropertyName("gn")] public string GroupName { get; set; } = "";
    [JsonPropertyName("gm")] public List<string> GroupIds { get; set; } = new();
    [JsonPropertyName("file")] public ShareFile File { get; set; }
    [JsonPropertyName("img")] public string Img { get; set; } = "";
    // ---- רק במחשב הזה
    [JsonPropertyName("peer")] public string Peer { get; set; } = "";
    [JsonPropertyName("out")] public bool Out { get; set; }
    /// <summary>למי נשלח, והאם אישר שקיבל</summary>
    [JsonPropertyName("to")] public Dictionary<string, bool> To { get; set; } = new();
    /// <summary>התשובה שהתקבלה. ריק = השאלה פתוחה</summary>
    [JsonPropertyName("best")] public string Best { get; set; } = "";
    [JsonPropertyName("read")] public bool Read { get; set; }
    /// <summary>כבר הוצג בחלונית</summary>
    [JsonPropertyName("shown")] public bool Shown { get; set; }
}
/// <summary>מראה מקום: ספר, מקום בכתב, אינדקס וקטע קצר</summary>
public sealed class ShareRef
{
    [JsonPropertyName("b")] public string B { get; set; } = "";
    [JsonPropertyName("r")] public string R { get; set; } = "";
    [JsonPropertyName("i")] public int I { get; set; }
    [JsonPropertyName("x")] public string X { get; set; } = "";
    [JsonPropertyName("t")] public string T { get; set; } = "";
}
public sealed class ShareGroup
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("ids")] public List<string> Ids { get; set; } = new();
}
public sealed class ShareState
{
    [JsonPropertyName("on")] public bool On { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("kol")] public string Kol { get; set; } = "";
    /// <summary>עד מתי גלוי גם למי שאינו חבר (שניות מ-1970)</summary>
    [JsonPropertyName("until")] public long VisibleUntil { get; set; }
    [JsonPropertyName("bt")] public bool Bt { get; set; }
    /// <summary>גם מרחוק, דרך שרת ממסר (ShareRelay)</summary>
    [JsonPropertyName("net")] public bool Net { get; set; }
    [JsonPropertyName("img")] public string Img { get; set; } = "";
    [JsonPropertyName("popup")] public bool Popup { get; set; } = true;
    [JsonPropertyName("seder")] public bool InSeder { get; set; }
    [JsonPropertyName("friends")] public List<ShareFriend> Friends { get; set; } = new();
    [JsonPropertyName("groups")] public List<ShareGroup> Groups { get; set; } = new();
    [JsonPropertyName("msgs")] public List<ShareMsg> Msgs { get; set; } = new();
}

/// <summary>
/// "שיתוף חידושים" (1.0.23): מחשב מול מחשב, בלי שרת ובלי אינטרנט. הפרוטוקול ומודל האיומים: docs/SHARE_PROTOCOL.md.
/// מאזין נפרד לגמרי מ-Server (שנשאר על 127.0.0.1): אין ממנו שום דרך לפעולות האחרות של הגשר.
/// ההצפנה היא TLS הדדי של .NET, עם מפתח קבוע לכל מחשב. מי שאינו חבר מאושר מגיע רק לשלב החיבור, ורק כשהמשתמש גלוי.
/// </summary>
public sealed class ShareNode : IDisposable
{
    public const int UdpPort = 47930, TcpPort = 47931, MaxText = 12000, MaxFrame = 512 * 1024, Chunk = 128 * 1024, MaxMsgs = 20000;
    public const long MaxFile = 4L * 1024 * 1024 * 1024, MaxChidush = 30L * 1024 * 1024;
    /// <summary>חידוש גדול מזה, וכל קובץ, מחכים לחיבור קרוב: שרת הממסר משותף</summary>
    public const long RemoteMax = 2L * 1024 * 1024;
    private const int MaxSessions = 12, NearSeconds = 25, Version = 2;
    /// <summary>סיומות שלא נשלחות ולא מתקבלות: קבצים ש-Windows מפעיל</summary>
    private static readonly HashSet<string> Banned = new(StringComparer.OrdinalIgnoreCase) { "exe", "com", "bat", "cmd", "msi", "msp", "mst", "msix", "msixbundle", "appx", "appxbundle", "appinstaller", "scr", "pif", "cpl", "dll", "sys", "ocx", "drv", "js", "jse", "vbs", "vbe", "wsf", "wsh", "ws", "wsc", "sct", "hta", "ps1", "psm1", "psd1", "ps1xml", "reg", "lnk", "url", "website", "inf", "jar", "jnlp", "gadget", "application", "chm", "hlp", "iso", "img", "vhd", "vhdx", "scf", "library-ms", "search-ms", "settingcontent-ms", "theme", "themepack", "diagcab", "xll", "docm", "dotm", "xlsm", "xltm", "xlam", "pptm", "potm", "ppam", "ppsm", "sldm", "msc", "job", "py", "pyw", "rb", "pl", "html", "htm", "mht", "mhtml", "svg", "otzplugin" };
    public static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, TypeInfoResolver = new DefaultJsonTypeInfoResolver(), MaxDepth = 16 };

    private sealed class Route { public string Via = ""; public Func<CancellationToken, Task<Stream>> Open; public long Tick; public IPEndPoint Udp; }
    private sealed class Stranger { public string Key = "", Name = "", Via = ""; public Func<CancellationToken, Task<Stream>> Open; public long Tick; }
    private sealed class PairTry { public string Name = "", Kol = "", Code = "", Id = ""; public string State = "wait"; public bool Mine; public TaskCompletionSource<bool> Answer = new(TaskCreationOptions.RunContinuationsAsynchronously); }

    private readonly IShareHost _host; private readonly int _udp, _tcp; private readonly Func<IEnumerable<IPEndPoint>> _targets;
    private readonly object _gate = new(); private ShareState _s; private X509Certificate2 _cert; private string _id = "";
    private readonly Dictionary<string, List<Route>> _routes = new(); private readonly Dictionary<string, Stranger> _near = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _busy = new(); private readonly ConcurrentDictionary<string, long> _retry = new(); private readonly HashSet<string> _callMe = new();
    private readonly Dictionary<string, long> _refused = new(); private int _sessions;
    private CancellationTokenSource _run; private UdpClient _u; private TcpListener _l; private int _port; private PairTry _pair; private string _pairMsg = ""; private readonly IShareRelay _relay; private ShareHub _hub; private CancellationTokenSource _hubRun; private long _page = -1000, _greeted = -1000; private (string Code, bool Host, long Until) _invite;

    /// <summary>targets: לאן לשלוח את אות הגילוי. null = שידור לכל הרשתות המקומיות</summary>
    public ShareNode(IShareHost host, int udp = UdpPort, int tcp = TcpPort, Func<IEnumerable<IPEndPoint>> targets = null, IShareRelay relay = null) { _relay = relay; _host = host; _udp = udp; _tcp = tcp; _targets = targets ?? Broadcasts; }

    public string Id { get { lock (_gate) { Ready(); return _id; } } }
    public int Port => _port;
    private static long Tick => Environment.TickCount64 / 1000;
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private bool Visible => _s.VisibleUntil > Now;

    // ------------------------------------------------------------ מצב
    private ShareState S { get { Ready(); return _s; } }
    private void Ready()
    {
        if (_s != null && _cert != null) return;
        if (_s == null) { try { var b = _host.Load("share.dat"); _s = b == null ? new() : JsonSerializer.Deserialize<ShareState>(b, Json) ?? new(); } catch (JsonException) { _host.Log("share: state"); _s = new(); } }
        byte[] k = _host.Load("share.key");
        if (k != null) try { _cert = Open(k); } catch (CryptographicException) { _host.Log("share: key"); }
        if (_cert == null)
        {
            using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var req = new CertificateRequest("CN=avrech-share", ec, HashAlgorithmName.SHA256);
            req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1"), new("1.3.6.1.5.5.7.3.2") }, false));
            using var c = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddYears(50));
            byte[] p = c.Export(X509ContentType.Pfx); _host.Save("share.key", p); _cert = Open(p);
        }
        _id = Fingerprint(_cert);
    }
    // Schannel אינו עובד עם מפתח זמני (EphemeralKeySet), ולכן טעינה רגילה בחשבון המשתמש
    private static X509Certificate2 Open(byte[] pfx) => new(pfx, (string)null, OperatingSystem.IsWindows() ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.DefaultKeySet);
    /// <summary>הזהות של מחשב: SHA-256 של המפתח הציבורי</summary>
    public static string Fingerprint(X509Certificate2 c) => Convert.ToHexString(SHA256.HashData(c.PublicKey.ExportSubjectPublicKeyInfo())).ToLowerInvariant();
    private void Store() => _host.Save("share.dat", JsonSerializer.SerializeToUtf8Bytes(_s, Json));

    /// <summary>טקסט בלבד: בלי תווי בקרה ובלי תווי כיוון שיכולים להטעות בשם</summary>
    public static string Clean(string t, int max, bool lines = false)
    {
        var b = new StringBuilder();
        foreach (var r in (t ?? "").EnumerateRunes())
        {
            int v = r.Value; if (v is >= 0x202A and <= 0x202E or >= 0x2066 and <= 0x2069 or 0xFEFF) continue;
            if (Rune.IsControl(r)) { if (v is '\n' or '\t') b.Append(lines ? (char)v : ' '); continue; }
            if (b.Length + r.Utf16SequenceLength > max) break; b.Append(r.ToString());
        }
        return b.ToString().Trim();
    }
    /// <summary>שם קובץ בטוח: בלי נתיב, בלי שמות שמורים, ובלי נקודה או רווח בסוף. סיומת אסורה = null</summary>
    public static string FileNameOf(string n)
    {
        n = Clean(n, 4000); int at = n.LastIndexOfAny(new[] { '/', '\\' }); if (at >= 0) n = n[(at + 1)..];
        n = new string(n.Select(c => "<>:\"|?*".Contains(c) ? '-' : c).ToArray()).Trim().TrimEnd('.', ' ').TrimStart('.');
        if (n.Length == 0) return null; string ext = Path.GetExtension(n).TrimStart('.').Trim(), stem = Path.GetFileNameWithoutExtension(n);
        if (Banned.Contains(ext)) return null;
        if (System.Text.RegularExpressions.Regex.IsMatch(stem.Split('.')[0].Trim(), @"^(con|prn|aux|nul|com\d|lpt\d|conin\$|conout\$)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) n = "_" + n;
        if (n.Length > 120) n = stem[..Math.Min(stem.Length, 110 - Math.Min(ext.Length, 10))].Trim() + (ext.Length > 0 ? "." + ext[..Math.Min(ext.Length, 10)] : "");
        return n;
    }
    public static bool IsId(string s) => s != null && System.Text.RegularExpressions.Regex.IsMatch(s, @"^[0-9a-f]{12,64}\z");
    private static string NewId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();

    public T Read<T>(Func<ShareState, T> f) { lock (_gate) return f(S); }
    public void Change(Action<ShareState> f) { bool on; lock (_gate) { f(S); Store(); on = _s.On; } if (on) { Start(); Remote(); } else Stop(); }

    // ------------------------------------------------------------ הפעלה
    public void Start()
    {
        lock (_gate)
        {
            if (_run != null || !S.On) return; var run = new CancellationTokenSource();
            try { _l = new TcpListener(IPAddress.Any, _tcp); _l.Start(8); }
            catch (SocketException) { _l = new TcpListener(IPAddress.Any, 0); _l.Start(8); }
            _port = ((IPEndPoint)_l.LocalEndpoint).Port;
            try { _u = new UdpClient(AddressFamily.InterNetwork); _u.Client.Bind(new IPEndPoint(IPAddress.Any, _udp)); _u.EnableBroadcast = true; }
            catch (SocketException) { _host.Log("share: udp"); _u?.Dispose(); _u = null; }
            _run = run; var l = _l; var u = _u;
            _ = Task.Run(() => Accept(l, run.Token)); if (u != null) _ = Task.Run(() => Listen(u, run.Token)); _ = Task.Run(() => Loop(run.Token));
        }
        Remote();
    }
    public void Stop() { lock (_gate) { if (_run == null) return; _run.Cancel(); _run = null; _hubRun?.Cancel(); _hubRun = null; _hub = null; _invite = default; _l?.Stop(); _u?.Dispose(); _u = null; _routes.Clear(); _near.Clear(); _callMe.Clear(); _pair?.Answer.TrySetResult(false); } }
    public void Dispose() { Stop(); _cert?.Dispose(); }

    private async Task Loop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { if (!_host.Paused) { Shout(); Pump(ct); } } catch (Exception ex) when (ex is not OutOfMemoryException) { _host.Log("share loop: " + ex.GetType().Name); }
            try { await Task.Delay(4000, ct); } catch (OperationCanceledException) { return; }
        }
    }

    // ------------------------------------------------------------ גילוי
    private static IEnumerable<IPEndPoint> Broadcasts()
    {
        foreach (var n in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
        {
            if (n.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up || n.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;
            foreach (var a in n.GetIPProperties().UnicastAddresses)
            {
                if (a.Address.AddressFamily != AddressFamily.InterNetwork || !IsLocal(a.Address)) continue;
                byte[] ip = a.Address.GetAddressBytes(), m = a.IPv4Mask.GetAddressBytes(); if (m.All(x => x == 0)) continue;
                for (int i = 0; i < 4; i++) ip[i] |= (byte)~m[i]; yield return new IPEndPoint(new IPAddress(ip), UdpPort);
            }
        }
    }
    /// <summary>רק כתובות של רשת מקומית. כתובת מהאינטרנט נדחית לפני שנקרא ממנה משהו</summary>
    public static bool IsLocal(IPAddress a)
    {
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4(); if (IPAddress.IsLoopback(a)) return true; if (a.AddressFamily == AddressFamily.InterNetworkV6) return a.IsIPv6LinkLocal || a.IsIPv6UniqueLocal;
        byte[] b = a.GetAddressBytes(); return b[0] == 10 || b[0] == 192 && b[1] == 168 || b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 169 && b[1] == 254;
    }
    private static string Tag(ShareFriend f, string from, string nonce, int port) => Convert.ToBase64String(HMACSHA256.HashData(Convert.FromBase64String(f.Secret), Encoding.UTF8.GetBytes("beacon|" + from + "|" + nonce + "|" + port)).AsSpan(0, 9));
    /// <summary>האות: לחברים בלבד, סימן שמשתנה בכל פעם ורק החבר מזהה. השם והמזהה נשלחים רק כשהמשתמש גלוי</summary>
    private byte[] Beacon(bool reply, string call)
    {
        lock (_gate)
        {
            string n = Convert.ToBase64String(RandomNumberGenerator.GetBytes(9)); var o = new Dictionary<string, object> { ["a"] = "avrech", ["v"] = 1, ["p"] = _port, ["n"] = n };
            o["t"] = S.Friends.Where(f => !f.Blocked).OrderByDescending(f => f.Last).Take(60).Select(f => Tag(f, _id, n, _port)).ToArray();
            if (Visible) { o["id"] = _id; o["m"] = _s.Name; } if (reply) o["r"] = 1;
            if (call != null && _s.Friends.FirstOrDefault(f => f.Id == call) is { } c) o["c"] = Tag(c, "call" + _id, n, _port);
            return JsonSerializer.SerializeToUtf8Bytes(o, Json);
        }
    }
    private void Shout()
    {
        var u = _u; if (u == null) return; byte[] b = Beacon(false, null); List<(IPEndPoint, string)> direct;
        foreach (var t in _targets()) try { u.Send(b, b.Length, t); } catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
        // מי שחומת האש שלו חוסמת: מבקשים ממנו שיתחבר הוא
        lock (_gate) direct = _callMe.SelectMany(id => _routes.TryGetValue(id, out var l) ? l.Where(r => r.Udp != null).Select(r => (r.Udp, id)) : Array.Empty<(IPEndPoint, string)>()).ToList();
        foreach (var (e, id) in direct) { byte[] d = Beacon(true, id); try { u.Send(d, d.Length, e); } catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { } }
    }
    private async Task Listen(UdpClient u, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult r; try { r = await u.ReceiveAsync(ct); } catch (SocketException) { try { await Task.Delay(200, ct); } catch (OperationCanceledException) { return; } continue; } catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { return; }
            try { if (!_host.Paused && Hear(r.Buffer, r.RemoteEndPoint)) { byte[] b = Beacon(true, null); u.Send(b, b.Length, r.RemoteEndPoint); } } catch (Exception ex) when (ex is JsonException or FormatException or SocketException or ObjectDisposedException or InvalidOperationException) { }
        }
    }
    /// <summary>מעבד אות. true: מכירים אותו, וצריך להשיב לו כדי שגם הוא ימצא אותנו</summary>
    public bool Hear(byte[] data, IPEndPoint from)
    {
        if (data.Length > 1400 || !IsLocal(from.Address)) return false; using var d = JsonDocument.Parse(data); var b = d.RootElement;
        if (b.ValueKind != JsonValueKind.Object || Str(b, "a") != "avrech") return false; int port = (int)Num(b, "p"); string n = Str(b, "n"), id = Str(b, "id"); if (port is < 1 or > 65535 || n.Length > 40) return false;
        var to = new IPEndPoint(from.Address, port); Func<CancellationToken, Task<Stream>> open = ct => Dial(to, ct); bool reply = Num(b, "r") != 1; string call = null; bool known = false;
        lock (_gate)
        {
            if (id == Id) return false;
            var tags = b.TryGetProperty("t", out var ts) && ts.ValueKind == JsonValueKind.Array ? ts.EnumerateArray().Take(64).Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()).ToHashSet() : new();
            foreach (var f in S.Friends) if (!f.Blocked && tags.Contains(Tag(f, f.Id, n, port))) { AddRoute(f.Id, "lan", open, from); f.Last = Now; known = true; if (Str(b, "c") == Tag(f, "call" + f.Id, n, port)) call = f.Id; break; }
            if (!known && IsId(id) && id.Length == 64 && !_s.Friends.Any(f => f.Id == id)) { string nm = Clean(Str(b, "m"), 40); if (nm.Length > 0 && (_near.Count < 60 || _near.ContainsKey("lan:" + id))) { _near["lan:" + id] = new Stranger { Key = "lan:" + id, Name = nm, Via = "lan", Open = open, Tick = Tick }; known = true; } }
        }
        if (call != null && _run is { } run) { Sync(call, "m", run.Token, true); Sync(call, "f", run.Token, true); }
        return known && reply;
    }
    private void AddRoute(string id, string via, Func<CancellationToken, Task<Stream>> open, IPEndPoint udp) { if (!_routes.TryGetValue(id, out var l)) _routes[id] = l = new(); l.RemoveAll(r => r.Via == via); l.Add(new Route { Via = via, Open = open, Tick = Tick, Udp = udp }); l.Sort((a, b) => Rank(a.Via) - Rank(b.Via)); }
    private static int Life(string via) => via == "lan" ? NearSeconds : via == "net" ? 75 : 150;
    private static int Rank(string via) => via == "lan" ? 0 : via == "bt" ? 1 : 2;
    private List<Route> RoutesOf(string id) { lock (_gate) return _routes.TryGetValue(id, out var l) ? l.Where(r => Tick - r.Tick < Life(r.Via)).ToList() : new(); }
    private static async Task<Stream> Dial(IPEndPoint to, CancellationToken ct)
    {
        var c = new TcpClient(to.AddressFamily) { NoDelay = true }; try { using var t = CancellationTokenSource.CreateLinkedTokenSource(ct); t.CancelAfter(5000); await c.ConnectAsync(to, t.Token); return new OwnedStream(c); } catch { c.Dispose(); throw; }
    }
    private sealed class OwnedStream : NetworkStream { private readonly TcpClient _c; public OwnedStream(TcpClient c) : base(c.Client, false) => _c = c; protected override void Dispose(bool d) { base.Dispose(d); if (d) _c.Dispose(); } }

    /// <summary>דרך נוספת (Bluetooth) אל מחשב שעוד לא ידוע מי הוא: מתחברים, ולפי המפתח יודעים אם זה חבר</summary>
    public async Task Probe(string key, string name, string via, Func<CancellationToken, Task<Stream>> open, CancellationToken ct)
    {
        await using var c = await Connect(open, via, ct); string who = c.Peer; bool friend; lock (_gate) { friend = S.Friends.Any(f => f.Id == who && !f.Blocked); if (friend) AddRoute(who, via, open, null); else if (!_s.Friends.Any(f => f.Id == who)) _near[key] = new Stranger { Key = key, Name = Clean(name, 40), Via = via, Open = open, Tick = Tick + 120 }; }
        if (friend) await Client(c, who, "m", ct);
    }

    // ------------------------------------------------------------ ערוץ מוצפן
    private sealed class Conn : IAsyncDisposable
    {
        public SslStream T; public string Peer = "", Via = ""; public long V = 1; private readonly byte[] _h = new byte[5]; public int Max = 4096; private readonly SemaphoreSlim _w = new(1, 1);
        public ValueTask DisposeAsync() => T.DisposeAsync();
        public async Task Send(object o, CancellationToken ct) { byte[] b = JsonSerializer.SerializeToUtf8Bytes(o, o.GetType(), Json); await Raw(0, b, ct); }
        public async Task Raw(byte type, ReadOnlyMemory<byte> b, CancellationToken ct)
        {
            using var t = CancellationTokenSource.CreateLinkedTokenSource(ct); t.CancelAfter(60000); await _w.WaitAsync(t.Token);
            try { byte[] h = new byte[5]; BinaryPrimitives.WriteInt32BigEndian(h, b.Length); h[4] = type; await T.WriteAsync(h, t.Token); await T.WriteAsync(b, t.Token); await T.FlushAsync(t.Token); } finally { _w.Release(); }
        }
        public async Task<(byte Type, byte[] Data)> Read(int ms, CancellationToken ct)
        {
            using var t = CancellationTokenSource.CreateLinkedTokenSource(ct); t.CancelAfter(ms); await T.ReadExactlyAsync(_h, t.Token);
            int n = BinaryPrimitives.ReadInt32BigEndian(_h); if (n < 0 || n > Max || _h[4] > 1) throw new InvalidDataException("frame"); var b = new byte[n]; await T.ReadExactlyAsync(b, t.Token); return (_h[4], b);
        }
        public async Task<JsonElement> Msg(int ms, CancellationToken ct) { var (y, b) = await Read(ms, ct); if (y != 0) throw new InvalidDataException("type"); using var d = JsonDocument.Parse(b, new JsonDocumentOptions { MaxDepth = 16 }); if (d.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("json"); return d.RootElement.Clone(); }
    }
    private static string Str(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : "";
    private static long Num(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long x) ? x : 0;

    // כל תעודה מתקבלת בלחיצת היד, והזהות נבדקת מיד אחריה לפי טביעת האצבע: מי שאינו חבר נדחה לפני שנקרא ממנו תוכן
    private async Task<Conn> Secure(Stream raw, bool server, string via, CancellationToken ct)
    {
        X509Certificate2 mine; lock (_gate) { Ready(); mine = _cert; }
        var s = new SslStream(raw, false, (_, c, _, _) => c != null);
        try
        {
            using var t = CancellationTokenSource.CreateLinkedTokenSource(ct); t.CancelAfter(via == "net" ? 40000 : 15000); const SslProtocols P = SslProtocols.Tls12 | SslProtocols.Tls13;
            if (server) await s.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = mine, ClientCertificateRequired = true, EnabledSslProtocols = P, CertificateRevocationCheckMode = X509RevocationMode.NoCheck, AllowRenegotiation = false }, t.Token);
            else await s.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "avrech-share", ClientCertificates = new X509CertificateCollection { mine }, LocalCertificateSelectionCallback = (_, _, _, _, _) => mine, EnabledSslProtocols = P, CertificateRevocationCheckMode = X509RevocationMode.NoCheck, AllowRenegotiation = false }, t.Token);
            if (s.RemoteCertificate == null) throw new AuthenticationException("no certificate"); using var rc = new X509Certificate2(s.RemoteCertificate); string fp = Fingerprint(rc);
            if (fp == Id) throw new AuthenticationException("self"); return new Conn { T = s, Peer = fp, Via = via };
        }
        catch { await s.DisposeAsync(); throw; }
    }
    private async Task<Conn> Connect(Func<CancellationToken, Task<Stream>> open, string via, CancellationToken ct) => await Secure(await open(ct), false, via, ct);

    private async Task Accept(TcpListener l, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient c; try { c = await l.AcceptTcpClientAsync(ct); } catch (SocketException) when (!ct.IsCancellationRequested) { try { await Task.Delay(200, ct); } catch (OperationCanceledException) { return; } continue; } catch { return; }
            if (!IsLocal(((IPEndPoint)c.Client.RemoteEndPoint).Address)) { c.Dispose(); continue; }
            c.NoDelay = true; _ = Task.Run(() => Serve(new OwnedStream(c), ct));
        }
    }
    /// <summary>חיבור נכנס, מהרשת או מ-Bluetooth</summary>
    public async Task Serve(Stream raw, CancellationToken ct, string via = "")
    {
        int n = Interlocked.Increment(ref _sessions);
        try
        {
            if (_host.Paused || n > MaxSessions) { raw.Dispose(); return; }
            await using var c = await Secure(raw, true, via, ct); var h = await c.Msg(30000, ct); c.V = Num(h, "v"); string p = Str(h, "p"); if (Str(h, "op") != "hello") return;
            if (p == "pair") { await PairServer(c, h, ct); return; }
            ShareFriend f; lock (_gate) f = S.Friends.FirstOrDefault(x => x.Id == c.Peer && !x.Blocked);
            if (f == null || p is not ("m" or "f")) { await c.Send(new { op = "no" }, ct); return; }
            c.Max = MaxFrame; lock (_gate) f.Last = Now; await c.Send(new { op = "ok", v = Version }, ct); await Take(c, f.Id, ct); await Give(c, f.Id, p, ct);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { if (ex is not (IOException or OperationCanceledException or AuthenticationException)) _host.Log("share in: " + ex.GetType().Name); }
        finally { Interlocked.Decrement(ref _sessions); }
    }
    private async Task Client(Conn c, string id, string p, CancellationToken ct)
    {
        await c.Send(new { op = "hello", v = Version, p }, ct); c.Max = MaxFrame; var h = await c.Msg(30000, ct); if (Str(h, "op") != "ok") return; c.V = Math.Max(1, Num(h, "v")); await Give(c, id, p, ct); await Take(c, id, ct);
    }

    // ------------------------------------------------------------ שליחה
    private void Pump(CancellationToken ct)
    {
        List<string> ids; lock (_gate) { ids = S.Friends.Where(f => !f.Blocked).Select(f => f.Id).ToList(); foreach (var k in _near.Where(x => Tick - x.Value.Tick > NearSeconds).Select(x => x.Key).ToList()) _near.Remove(k); }
        foreach (string id in ids) { if (RoutesOf(id).Count == 0) continue; if (Pending(id).Count > 0) Sync(id, "m", ct); if (Wanted(id).Any(m => RoutesOf(id).Any(r => Fits(m, r.Via)))) Sync(id, "f", ct); }
    }
    private List<ShareMsg> Pending(string id) { lock (_gate) return S.Msgs.Where(m => m.Out && m.To.TryGetValue(id, out bool ok) && !ok).ToList(); }
    private List<ShareMsg> Wanted(string id) { lock (_gate) return S.Msgs.Where(m => !m.Out && m.Peer == id && m.File is { State: "wanted" }).ToList(); }
    private static bool Fits(ShareMsg m, string via) => via != "net" || m.Kind == "chidush" && m.File.Size <= RemoteMax;
    private static bool Ctl(string kind) => kind is "close" or "no" or "got" or "me";
    private void Sync(string id, string p, CancellationToken ct, bool force = false)
    {
        string k = id + p; if (!force && _retry.TryGetValue(k, out long at) && Tick < at) return; var g = _busy.GetOrAdd(k, _ => new SemaphoreSlim(1, 1)); if (!g.Wait(0)) return;
        _ = Task.Run(async () =>
        {
            bool ok = false;
            try
            {
                foreach (var r in RoutesOf(id))
                    try { await using var c = await Connect(r.Open, r.Via, ct); if (c.Peer != id) continue; ok = true; await Client(c, id, p, ct); break; }
                    catch (Exception ex) when (ex is not OutOfMemoryException) { if (ct.IsCancellationRequested) return; if (ex is not (IOException or SocketException or OperationCanceledException)) _host.Log("share out: " + ex.GetType().Name); if (r.Via == "net" && !ok) lock (_gate) if (_routes.TryGetValue(id, out var rl)) rl.Remove(r); if (ok) break; }
            }
            finally { lock (_gate) if (ok) _callMe.Remove(id); else if (RoutesOf(id).Count > 0) _callMe.Add(id); _retry[k] = Tick + (ok ? 3 : 12); g.Release(); }
        }, CancellationToken.None);
    }
    /// <summary>התור שלי בשיחה: מוסר הודעות שמחכות, או מבקש קבצים שאישרתי</summary>
    private async Task Give(Conn c, string id, string p, CancellationToken ct)
    {
        if (p == "m") foreach (var m in Pending(id))
            {
                if (m.Kind == "me" && c.V < 2) { lock (_gate) { _s.Msgs.Remove(m); Store(); } continue; }
                object f = m.File == null ? null : new { name = m.File.Name, size = m.File.Size, sha = m.File.Sha };
                await c.Send(new { op = "msg", m = new { id = m.Id, kind = m.Kind, text = m.Text, re = m.Re, quote = m.Quote, refs = m.Refs, time = m.Time, g = m.Group, gn = m.GroupName, gm = m.GroupIds, file = f, best = m.Best, img = m.Img } }, ct);
                var a = await c.Msg(30000, ct); if (Str(a, "op") != "ack" || Str(a, "id") != m.Id) throw new InvalidDataException("ack");
                lock (_gate) { m.To[id] = true; if (Ctl(m.Kind) && m.To.Values.All(x => x)) _s.Msgs.Remove(m); Store(); }
            }
        else foreach (var m in Wanted(id).Where(m => Fits(m, c.Via))) await Fetch(c, m, ct);
        await c.Send(new { op = "turn" }, ct);
    }
    private async Task Take(Conn c, string id, CancellationToken ct)
    {
        while (true)
        {
            var o = await c.Msg(90000, ct); switch (Str(o, "op"))
            {
                case "turn": return;
                case "msg": { var m = Parse(o.GetProperty("m"), id); if (m == null) throw new InvalidDataException("msg"); Receive(m); await c.Send(new { op = "ack", id = m.Id }, ct); break; }
                case "get": await Serve(c, id, Str(o, "id"), Num(o, "off"), ct); break;
                default: throw new InvalidDataException("op");
            }
        }
    }

    // ------------------------------------------------------------ קבלה
    private static readonly HashSet<string> Kinds = new() { "text", "q", "a", "chidush", "file", "close", "no", "got", "me" };
    /// <summary>הודעה מהצד השני. כל שדה נבדק ומנוקה. null = לא תקינה</summary>
    public static ShareMsg Parse(JsonElement e, string from)
    {
        if (e.ValueKind != JsonValueKind.Object) return null; string id = Str(e, "id"), kind = Str(e, "kind"), re = Str(e, "re"), g = Str(e, "g"), best = Str(e, "best"); if (!IsId(id) || !Kinds.Contains(kind)) return null;
        var m = new ShareMsg { Id = id, Kind = kind, Peer = from, Text = Clean(Str(e, "text"), MaxText, true), Quote = Clean(Str(e, "quote"), 600, true), Re = IsId(re) ? re : "", Best = IsId(best) ? best : "", Group = IsId(g) ? g : "", Time = Math.Min(Num(e, "time"), Now + 60) };
        if (kind == "me") m.Img = Image(Str(e, "img")); if (m.Time < 1600000000) m.Time = Now;
        if (m.Group.Length > 0) { m.GroupName = Clean(Str(e, "gn"), 60); if (e.TryGetProperty("gm", out var gm) && gm.ValueKind == JsonValueKind.Array) m.GroupIds = gm.EnumerateArray().Take(60).Where(x => x.ValueKind == JsonValueKind.String && IsId(x.GetString())).Select(x => x.GetString()).Distinct().ToList(); if (m.GroupName.Length == 0) return null; }
        if (e.TryGetProperty("refs", out var rs) && rs.ValueKind == JsonValueKind.Array) m.Refs = rs.EnumerateArray().Take(40).Select(RefOf).Where(r => r != null).ToList();
        if (kind is "file" or "chidush")
        {
            if (!e.TryGetProperty("file", out var f) || f.ValueKind != JsonValueKind.Object) return null; string n = FileNameOf(Str(f, "name")), sha = Str(f, "sha"); long size = Num(f, "size");
            if (n == null || sha.Length != 64 || !IsId(sha) || size <= 0 || size > (kind == "chidush" ? MaxChidush : MaxFile)) return null; m.File = new ShareFile { Name = n, Size = size, Sha = sha };
        }
        else if (kind is ("text" or "q" or "a") && m.Text.Length == 0) return null;
        return m;
    }
    /// <summary>תמונת פרופיל: JPEG קטן בלבד. כל דבר אחר = בלי תמונה</summary>
    public static string Image(string b64) { if (string.IsNullOrEmpty(b64) || b64.Length > 32000) return ""; byte[] b = B64(b64); return b.Length > 100 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF ? Convert.ToBase64String(b) : ""; }
    public static ShareRef RefOf(JsonElement r) { if (r.ValueKind != JsonValueKind.Object) return null; string b = Clean(Str(r, "b"), 160); return b.Length == 0 ? null : new ShareRef { B = b, R = Clean(Str(r, "r"), 200), I = (int)Math.Clamp(Num(r, "i"), 0, 10_000_000), X = Clean(Str(r, "x"), 400, true), T = Clean(Str(r, "t"), 200) }; }
    private void Receive(ShareMsg m)
    {
        string who; bool show;
        lock (_gate)
        {
            var f = S.Friends.FirstOrDefault(x => x.Id == m.Peer); if (f == null || _s.Msgs.Any(x => x.Id == m.Id)) return; who = f.Name;
            if (m.Kind == "me") { f.Img = m.Img; f.Kol = Clean(m.Text, 60); Store(); return; }
            if (m.Kind == "close") { if (Same(m) is { Kind: "q" } q) q.Best = m.Best.Length > 0 ? m.Best : "done"; Store(); return; }
            if (m.Kind is "no" or "got") { if (Same(m) is { Out: true, File: not null } x) x.File.State = m.Kind; Store(); return; }
            m.Best = "";
            if (m.Group.Length > 0)
            {
                // רק מי שכבר בחבורה כותב בה, ורק מי שיצר אותה אצלנו לראשונה קובע את החברים
                var g = _s.Groups.FirstOrDefault(x => x.Id == m.Group);
                if (g == null) { if (_s.Groups.Count >= 60) m.Group = ""; else _s.Groups.Add(new ShareGroup { Id = m.Group, Name = m.GroupName, Ids = m.GroupIds.Append(m.Peer).Where(i => i != _id).Distinct().ToList() }); }
                else if (!g.Ids.Contains(m.Peer)) { m.Group = ""; }
            }
            _s.Msgs.Add(m); if (_s.Msgs.Count > MaxMsgs) _s.Msgs.RemoveRange(0, _s.Msgs.Count - MaxMsgs); show = _s.Popup; Store();
        }
        if (show) _host.Arrived(m, who);
    }
    // ההודעה שאליה מתייחסים, ורק אם היא באמת מהשיחה עם אותו חבר
    private ShareMsg Same(ShareMsg m) => _s.Msgs.FirstOrDefault(x => x.Id == m.Re && (x.Peer == m.Peer || x.To.ContainsKey(m.Peer)));

    // ------------------------------------------------------------ קבצים
    private async Task Serve(Conn c, string id, string mid, long off, CancellationToken ct)
    {
        ShareMsg m; lock (_gate) m = S.Msgs.FirstOrDefault(x => x.Id == mid && x.Out && x.File != null && x.To.ContainsKey(id)); Stream s = null;
        try
        {
            if (m != null && off >= 0 && off <= m.File.Size) try { s = m.Kind == "chidush" ? _host.Load("share-" + m.Id + ".dat") is { } b ? new MemoryStream(b, false) : null : new FileStream(m.File.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
            if (s != null && !Fits(m, c.Via)) throw new InvalidDataException("remote size"); if (s == null || s.Length != m.File.Size) { await c.Send(new { op = "gone" }, ct); return; }
            await c.Send(new { op = "data", off }, ct); s.Position = off; var buf = new byte[Chunk]; int n; while ((n = await s.ReadAsync(buf, ct)) > 0) await c.Raw(1, buf.AsMemory(0, n), ct);
        }
        finally { s?.Dispose(); }
    }
    private async Task Fetch(Conn c, ShareMsg m, CancellationToken ct)
    {
        string part = Path.Combine(_host.InboxDir, "." + m.Id + ".part"); Directory.CreateDirectory(_host.InboxDir); long off = File.Exists(part) ? new FileInfo(part).Length : 0; if (off > m.File.Size) { File.Delete(part); off = 0; }
        if (off < m.File.Size)
        {
            await c.Send(new { op = "get", id = m.Id, off }, ct); var a = await c.Msg(60000, ct); if (Str(a, "op") != "data") { Set(m, "fail"); return; }
            using var w = new FileStream(part, FileMode.Append, FileAccess.Write, FileShare.Read, 1 << 16, true);
            while (off < m.File.Size) { var (y, b) = await c.Read(60000, ct); if (y != 1 || b.Length == 0 || off + b.Length > m.File.Size) throw new InvalidDataException("chunk"); await w.WriteAsync(b, ct); off += b.Length; m.File.Done = off; }
        }
        string sha; using (var r = File.OpenRead(part)) sha = Convert.ToHexString(await SHA256.HashDataAsync(r, ct)).ToLowerInvariant();
        if (sha != m.File.Sha) { File.Delete(part); m.File.Done = 0; Set(m, "fail"); return; }
        if (m.Kind == "chidush") { _host.Save("share-" + m.Id + ".dat", await File.ReadAllBytesAsync(part, ct)); File.Delete(part); }
        else
        {
            string dst = Free(_host.InboxDir, m.File.Name); File.Move(part, dst); m.File.Path = dst;
            // Windows יזהיר לפני פתיחה, כמו בקובץ שהגיע מהרשת
            if (OperatingSystem.IsWindows()) try { File.WriteAllText(dst + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n"); } catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException) { }
        }
        lock (_gate) { m.File.State = "got"; m.File.Done = m.File.Size; Queue(new ShareMsg { Kind = "got", Re = m.Id }, new[] { m.Peer }); }
    }
    private void Set(ShareMsg m, string st) { lock (_gate) { m.File.State = st; Store(); } }
    private static string Free(string dir, string name) { string p = Path.Combine(dir, name); for (int i = 2; File.Exists(p); i++) p = Path.Combine(dir, Path.GetFileNameWithoutExtension(name) + " (" + i + ")" + Path.GetExtension(name)); return p; }

    // ------------------------------------------------------------ פעולות המשתמש
    private ShareMsg Queue(ShareMsg m, IEnumerable<string> to)
    {
        lock (_gate) { if (m.Id.Length == 0) m.Id = NewId(); m.Out = true; m.Read = m.Shown = true; m.Time = Now; foreach (string t in to.Distinct()) if (S.Friends.Any(f => f.Id == t && !f.Blocked)) m.To[t] = false; if (m.To.Count == 0 && Ctl(m.Kind)) { Store(); return m; } _s.Msgs.Add(m); Store(); foreach (string t in m.To.Keys) _retry.TryRemove(t + "m", out _); }
        if (_run is { } run) foreach (string t in m.To.Keys) if (RoutesOf(t).Count > 0) Sync(t, "m", run.Token); if (_hub is { } hub && m.To.Keys.Any(t => RoutesOf(t).Count == 0)) _ = Task.Run(() => hub.Hello(CancellationToken.None)); return m;
    }
    /// <summary>שליחה לחבר או לחבורה. חבר שאינו קרוב: ההודעה מחכה</summary>
    public ShareMsg Send(string with, ShareMsg m)
    {
        List<string> to;
        lock (_gate)
        {
            if (S.Groups.FirstOrDefault(g => g.Id == with) is { } g) { m.Group = g.Id; m.GroupName = g.Name; m.GroupIds = g.Ids.Append(_id).ToList(); to = g.Ids.ToList(); } else { to = new() { with }; m.Peer = with; }
            if (!_s.Friends.Any(f => to.Contains(f.Id) && !f.Blocked)) throw new KeyNotFoundException("friend");
        }
        return Queue(m, to);
    }
    /// <summary>חידוש מצורף: התוכן נשמר מוצפן עד שיימסר</summary>
    public ShareMsg SendChidush(string with, string title, string file, byte[] data, List<ShareRef> refs) { if (data.Length == 0 || data.Length > MaxChidush) throw new ArgumentException("size"); string id = NewId(), n = FileNameOf(file) ?? "חידוש.chidush"; _host.Save("share-" + id + ".dat", data); return Send(with, new ShareMsg { Id = id, Kind = "chidush", Text = Clean(title, 300), Refs = refs ?? new(), File = new ShareFile { Name = n, Size = data.Length, Sha = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant() } }); }
    public async Task<ShareMsg> SendFile(string with, string path)
    {
        string n = FileNameOf(Path.GetFileName(path)) ?? throw new NotSupportedException("type"); long size; string sha; using (var r = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, true)) { size = r.Length; if (size == 0 || size > MaxFile) throw new ArgumentException("size"); sha = Convert.ToHexString(await SHA256.HashDataAsync(r)).ToLowerInvariant(); }
        return Send(with, new ShareMsg { Kind = "file", Text = n, File = new ShareFile { Name = n, Size = size, Sha = sha, Path = path } });
    }
    public void Answer(string id, bool ok) { ShareMsg m; lock (_gate) { m = S.Msgs.FirstOrDefault(x => x.Id == id && !x.Out && x.File != null) ?? throw new KeyNotFoundException("msg"); if (m.File.State == "got") return; m.File.State = ok ? "wanted" : "no"; m.Read = m.Shown = true; Store(); if (!ok) Queue(new ShareMsg { Kind = "no", Re = m.Id }, new[] { m.Peer }); _retry.TryRemove(m.Peer + "f", out _); } if (ok && _run is { } run && RoutesOf(m.Peer).Count > 0) Sync(m.Peer, "f", run.Token); }
    public byte[] Chidush(string id) { lock (_gate) if (!S.Msgs.Any(m => m.Id == id && m.Kind == "chidush")) return null; return _host.Load("share-" + id + ".dat"); }
    /// <summary>סגירת שאלה: התשובה שהתקבלה. ריק = לפתוח מחדש אצלי בלבד</summary>
    public void Close(string id, string best) { lock (_gate) { var q = S.Msgs.FirstOrDefault(m => m.Id == id && m.Kind == "q") ?? throw new KeyNotFoundException("msg"); q.Best = IsId(best) ? best : "done"; var to = q.Out ? q.To.Keys.ToList() : new List<string> { q.Peer }; if (q.Group.Length > 0 && _s.Groups.FirstOrDefault(g => g.Id == q.Group) is { } g) to = g.Ids.ToList(); Queue(new ShareMsg { Kind = "close", Re = id, Best = q.Best }, to); } }
    public void MarkRead(string with) { lock (_gate) { bool any = false; foreach (var m in S.Msgs) if (!m.Out && !m.Read && (m.Group.Length > 0 ? m.Group == with : m.Peer == with)) { m.Read = m.Shown = true; any = true; } if (any) Store(); } }
    public void Forget(string with, bool friend)
    {
        lock (_gate)
        {
            foreach (var m in S.Msgs.Where(m => m.Group.Length > 0 ? m.Group == with : m.Peer == with).ToList()) { _s.Msgs.Remove(m); if (m.Kind == "chidush") _host.Remove("share-" + m.Id + ".dat"); }
            if (friend) { _s.Friends.RemoveAll(f => f.Id == with); _s.Groups.RemoveAll(g => g.Id == with); foreach (var m in _s.Msgs) m.To.Remove(with); _routes.Remove(with); _callMe.Remove(with); }
            Store();
        }
    }

    // ------------------------------------------------------------ חיבור ראשון, עם קוד בן 6 ספרות
    /// <summary>הקוד נגזר משני המפתחות ומשני מספרים אקראיים. הצד הפונה מתחייב למספר שלו לפני שראה את השני, ולכן אי אפשר לכוון לקוד מסוים</summary>
    public static string Code(string a, string b, byte[] na, byte[] nb) { byte[] h = SHA256.HashData(Encoding.UTF8.GetBytes("avrech-pair|" + a + "|" + b + "|" + Convert.ToHexString(na) + "|" + Convert.ToHexString(nb))); return (BinaryPrimitives.ReadUInt32BigEndian(h) % 1000000).ToString("D6"); }
    private static byte[] Commit(string a, string b, byte[] na) => SHA256.HashData(Encoding.UTF8.GetBytes("avrech-commit|" + a + "|" + b + "|" + Convert.ToHexString(na)));
    private static string SecretOf(string a, string b, byte[] na, byte[] nb) => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes("avrech-secret|" + a + "|" + b + "|" + Convert.ToHexString(na) + "|" + Convert.ToHexString(nb))));
    private static byte[] B64(string s) { try { return Convert.FromBase64String(s); } catch (FormatException) { return Array.Empty<byte>(); } }

    public void PairStart(string key)
    {
        Stranger n; CancellationToken ct; var p = new PairTry { Mine = true };
        lock (_gate) { if (_run == null) throw new InvalidOperationException("off"); if (!_near.TryGetValue(key, out n)) throw new KeyNotFoundException("near"); if (_pair != null) throw new InvalidOperationException("busy"); p.Name = n.Name; _pair = p; _pairMsg = ""; ct = _run.Token; }
        _ = Task.Run(async () =>
        {
            try
            {
                if (n.Via == "net") await Task.Delay(1500, ct); await using var c = await Connect(n.Open, n.Via, ct); string me = Id, he = c.Peer; if (n.Key.StartsWith("lan:") && n.Key[4..] != he) throw new AuthenticationException("id");
                byte[] na = RandomNumberGenerator.GetBytes(16); string nm, kl; lock (_gate) { nm = _s.Name; kl = _s.Kol; }
                await c.Send(new { op = "hello", v = Version, p = "pair", name = nm, kol = kl, c = Convert.ToBase64String(Commit(me, he, na)) }, ct);
                var r = await c.Msg(20000, ct); byte[] nb = B64(Str(r, "n")); if (Str(r, "op") != "pair" || nb.Length != 16) { End(p, "refused"); return; }
                p.Name = Clean(Str(r, "name"), 40); p.Kol = Clean(Str(r, "kol"), 60); p.Id = he; await c.Send(new { op = "rev", n = Convert.ToBase64String(na) }, ct); p.Code = Code(me, he, na, nb); p.State = "code"; await Agree(c, p, SecretOf(me, he, na, nb), ct);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { _host.Log("share pair: " + ex.GetType().Name); End(p, "failed"); }
        }, CancellationToken.None);
    }
    private async Task PairServer(Conn c, JsonElement h, CancellationToken ct)
    {
        string me = Id, he = c.Peer; byte[] com = B64(Str(h, "c")); var p = new PairTry { Id = he, Name = Clean(Str(h, "name"), 40), Kol = Clean(Str(h, "kol"), 60) }; bool ok;
        lock (_gate) { ok = (Visible || c.Via == "net" && Invite() && _invite.Host) && _pair == null && com.Length == 32 && p.Name.Length > 0 && !(_refused.TryGetValue(he, out long t) && Tick - t < 60) && !_s.Friends.Any(f => f.Id == he && f.Blocked); if (ok) { _pair = p; _pairMsg = ""; } }
        if (!ok) { await c.Send(new { op = "no" }, ct); return; }
        try
        {
            byte[] nb = RandomNumberGenerator.GetBytes(16); string nm, kl; lock (_gate) { nm = _s.Name; kl = _s.Kol; } await c.Send(new { op = "pair", name = nm, kol = kl, n = Convert.ToBase64String(nb) }, ct);
            byte[] na = B64(Str(await c.Msg(20000, ct), "n")); if (na.Length != 16 || !CryptographicOperations.FixedTimeEquals(Commit(he, me, na), com)) { End(p, "failed"); return; }
            p.Code = Code(he, me, na, nb); p.State = "code"; _host.PairAsked(p.Name, p.Code); await Agree(c, p, SecretOf(he, me, na, nb), ct);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { End(p, "failed"); }
    }
    // שני הצדדים אישרו = חברים. מי שלחץ ״לא״, או שהתנתק, מבטל לשניהם
    private async Task Agree(Conn c, PairTry p, string secret, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct); var theirs = c.Msg(130000, stop.Token); _ = theirs.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted); var first = await Task.WhenAny(p.Answer.Task, theirs, Task.Delay(120000, stop.Token));
        if (first == theirs && Str(await theirs, "op") != "yes") { End(p, "refused"); return; }
        if (await Task.WhenAny(p.Answer.Task, Task.Delay(120000, stop.Token)) != p.Answer.Task || !await p.Answer.Task) { try { await c.Send(new { op = "no" }, ct); } catch (IOException) { } if (!p.Mine) lock (_gate) _refused[p.Id] = Tick; End(p, "canceled"); return; }
        await c.Send(new { op = "yes" }, ct); if (Str(await theirs, "op") != "yes") { End(p, "refused"); return; }
        lock (_gate) { var f = _s.Friends.FirstOrDefault(x => x.Id == p.Id); if (f == null) _s.Friends.Add(f = new ShareFriend { Id = p.Id }); f.Name = p.Name; f.Kol = p.Kol; f.Secret = secret; f.Last = Now; foreach (var k in _near.Keys.Where(k => k.EndsWith(p.Id)).ToList()) { AddRoute(p.Id, _near[k].Via, _near[k].Open, null); _near.Remove(k); } _invite = default; _near.Remove("net:invite"); Store(); }
        Announce(p.Id);
        End(p, "ok");
    }
    private void End(PairTry p, string msg) { lock (_gate) { if (_pair != p) return; _pair = null; _pairMsg = msg; } _host.PairEnded(msg == "ok", p.Name); if (msg == "ok") Task.Run(() => { try { Shout(); } catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { } }); }
    public bool PairAnswer(bool ok) { lock (_gate) { if (_pair is not { State: "code" } p) return false; if (ok) p.State = "agreed"; return p.Answer.TrySetResult(ok); } }

    // ------------------------------------------------------------ מרחוק
    private bool Invite() => _invite.Code != null && _invite.Until > Now;
    private static byte[] Derive(string s, string what) => HMACSHA256.HashData(Encoding.UTF8.GetBytes("avrech-" + what), Encoding.UTF8.GetBytes(s));
    private (string, string, List<ShareHub.Peer>) Book()
    {
        lock (_gate)
        {
            if (_host.Paused || _host.Offline || !Invite() && !_s.Friends.Any(f => !f.Blocked)) return ("", "", new());
            // בזמן הזמנה מקשיבים רק לחדר שלה
            if (Invite()) { string h = "invite-h|" + _invite.Code, j = "invite-j|" + _invite.Code; return (ShareHub.RoomOf(_invite.Host ? h : j), _invite.Host ? "h" : "j", new() { new(_invite.Host ? "j" : "h", ShareHub.RoomOf(_invite.Host ? j : h), Derive(_invite.Code, "invite")) }); }
            return (ShareHub.RoomOf(Id), _id, _s.Friends.Where(f => !f.Blocked).Select(f => new ShareHub.Peer(f.Id, ShareHub.RoomOf(f.Id), Derive(f.Secret, "relay"))).ToList());
        }
    }
    private List<string> Want() { lock (_gate) { bool page = Tick - _page < 25; return S.Friends.Where(f => !f.Blocked && RoutesOf(f.Id).All(r => r.Via == "net") && (page || Pending(f.Id).Count > 0 || Wanted(f.Id).Any(m => Fits(m, "net")))).Select(f => f.Id).ToList(); } }
    private void Remote()
    {
        lock (_gate)
        {
            bool on = _run != null && S.Net && _relay != null; if (on == (_hub != null)) return; if (!on) { _hubRun.Cancel(); _hubRun = null; _hub = null; _invite = default; foreach (var l in _routes.Values) l.RemoveAll(r => r.Via == "net"); return; }
            var c = _hubRun = CancellationTokenSource.CreateLinkedTokenSource(_run.Token); ShareHub h = null;
            h = _hub = new ShareHub(_relay, Book, Want, id => { lock (_gate) { var p = Book().Item3.FirstOrDefault(x => x.Id == id); if (p == null || !S.Friends.Any(f => f.Id == id)) return; AddRoute(id, "net", _ => Task.FromResult(h.Open(p, _id)), null); _retry.TryRemove(id + "m", out long _); } if (_run is { } run) Pump(run.Token); }, (from, s) => { _ = Task.Run(() => Serve(s, c.Token, "net")); }, _host.Log, () => { lock (_gate) return Tick - _page < 25; }, RelaySlot);
            _ = Task.Run(() => h.Run(c.Token));
        }
    }
    /// <summary>לבדיקות: אורך המחזור של שרת הממסר</summary>
    public int RelaySlot { get; init; } = ShareHub.Slot;
    /// <summary>הזמנת חבר רחוק: קוד לעשר דקות. גם אחריו מאשרים בשני הצדדים את אותן 6 ספרות</summary>
    public string InviteMake() { const string abc = "ABCDEFGHJKMNPQRSTUVWXYZ23456789"; lock (_gate) { if (_hub == null) throw new InvalidOperationException("off"); _invite = (new string(Enumerable.Range(0, 10).Select(_ => abc[RandomNumberGenerator.GetInt32(abc.Length)]).ToArray()), true, Now + 600); _hub.Touch(600); return _invite.Code; } }
    public void InviteJoin(string code)
    {
        code = new string((code ?? "").ToUpperInvariant().Where(char.IsAsciiLetterOrDigit).ToArray()); if (code.Length != 10) throw new ArgumentException("code");
        lock (_gate) { if (_hub == null) throw new InvalidOperationException("off"); if (_pair != null) throw new InvalidOperationException("busy"); _invite = (code, false, Now + 600); _hub.Touch(600); var h = _hub; var p = Book().Item3[0]; _near["net:invite"] = new Stranger { Key = "net:invite", Via = "net", Tick = Tick, Open = _ => Task.FromResult(h.Open(p, "j")) }; }
        PairStart("net:invite");
    }
    public void InviteEnd() { lock (_gate) { _invite = default; _near.Remove("net:invite"); } }
    /// <summary>שולח לחברים את התמונה ואת הכולל. to: רק לחבר חדש</summary>
    public void Announce(string to = null) { ShareMsg m; List<string> ids; lock (_gate) { ids = to != null ? new() { to } : S.Friends.Where(f => !f.Blocked).Select(f => f.Id).ToList(); if (to != null && _s.Img.Length == 0) return; if (to == null) _s.Msgs.RemoveAll(x => x.Kind == "me"); m = new ShareMsg { Kind = "me", Text = _s.Kol, Img = _s.Img }; } Queue(m, ids); }
    public object Pictures() { lock (_gate) return S.Friends.Where(f => f.Img.Length > 0).ToDictionary(f => f.Id, f => f.Img); }

    // ------------------------------------------------------------ לתוסף
    public object Status()
    {
        bool hi; ShareHub hub; CancellationToken hc; lock (_gate) { hi = Tick - _page > 30 && Tick - _greeted > 20; _page = Tick; hub = _hub; hc = _hubRun?.Token ?? default; if (hi && hub != null) _greeted = Tick; } if (hub != null && hi) _ = Task.Run(() => hub.Hello(hc));
        lock (_gate)
        {
            _ = S; string Via(string id) => RoutesOf(id).FirstOrDefault()?.Via ?? "";
            return new
            {
                on = _s.On, name = _s.Name, kol = _s.Kol, visible = Math.Max(0, _s.VisibleUntil - Now), bt = _s.Bt, net = _s.Net, netState = _hub?.State ?? "", invite = Invite() ? new { code = _invite.Host ? _invite.Code : "", left = _invite.Until - Now } : null, pics = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(_s.Friends.Select(f => f.Id + f.Img)))))[..10], popup = _s.Popup, seder = _s.InSeder, id = _id, running = _run != null,
                friends = _s.Friends.Select(f => new { id = f.Id, name = f.Name, kol = f.Kol, blocked = f.Blocked, last = f.Last, via = f.Blocked ? "" : Via(f.Id), unread = _s.Msgs.Count(m => !m.Out && !m.Read && m.Group.Length == 0 && m.Peer == f.Id) }).ToArray(),
                groups = _s.Groups.Select(g => new { id = g.Id, name = g.Name, ids = g.Ids, unread = _s.Msgs.Count(m => !m.Out && !m.Read && m.Group == g.Id) }).ToArray(),
                near = _near.Values.Where(n => n.Via != "net" && Tick - n.Tick <= NearSeconds).Select(n => new { key = n.Key, name = n.Name, via = n.Via }).ToArray(),
                pair = _pair == null ? null : new { name = _pair.Name, code = _pair.Code, state = _pair.State, mine = _pair.Mine }, pairEnd = _pairMsg,
                stamp = _s.Msgs.Count + ":" + _s.Msgs.Sum(m => (m.To.Values.Count(x => x) + 1L) * 3 + (m.File?.Done ?? 0) + (m.File?.State.Length ?? 0) * 7 + m.Best.Length),
            };
        }
    }
    public object Messages()
    {
        lock (_gate) return S.Msgs.Where(m => !Ctl(m.Kind)).Select(m => new { id = m.Id, kind = m.Kind, text = m.Text, re = m.Re, quote = m.Quote, refs = m.Refs, time = m.Time, @out = m.Out, with = m.Group.Length > 0 ? m.Group : m.Peer, peer = m.Out ? "" : m.Peer, sent = m.To.Count, got = m.To.Values.Count(x => x), best = m.Best, read = m.Read, file = m.File == null ? null : new { name = m.File.Name, size = m.File.Size, state = m.File.State, done = m.File.Done } }).ToArray();
    }
}
