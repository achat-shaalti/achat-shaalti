using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using OtzariaBridge;
using Xunit;

namespace OtzariaBridge.Tests;

/// <summary>1.0.23: "שיתוף חידושים". שני מחשבים בתהליך אחד, עם TLS אמיתי על 127.0.0.1. אין כאן תלות ב-Windows</summary>
public class ShareTests
{
    private sealed class Pc : IShareHost, IDisposable
    {
        public readonly Dictionary<string, byte[]> D = new(); public readonly List<string> Logs = new(), Popups = new(); public string Asked = "", Ended = ""; public bool Paused { get; set; } public bool Offline { get; set; } public IShareRelay R;
        public string InboxDir { get; } = Path.Combine(Path.GetTempPath(), "share-" + Guid.NewGuid().ToString("N")); public ShareNode N; private readonly int _udp, _to;
        public Pc(string name, int udp, int to, IShareRelay relay = null) { _udp = udp; _to = to; R = relay; Boot(); N.Change(s => { s.On = true; s.Net = relay != null; s.Name = name; s.VisibleUntil = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 600; }); }
        public void Boot() => N = new ShareNode(this, _udp, 0, () => _to == 0 ? Array.Empty<IPEndPoint>() : new[] { new IPEndPoint(IPAddress.Loopback, _to) }, R) { RelaySlot = 30 };
        public byte[] Load(string n) { lock (D) return D.GetValueOrDefault(n); } public void Save(string n, byte[] b) { lock (D) D[n] = b; } public void Remove(string n) { lock (D) D.Remove(n); }
        public void Log(string s) { lock (Logs) Logs.Add(s); } public void Arrived(ShareMsg m, string who) { lock (Popups) Popups.Add(who + "|" + m.Kind + "|" + m.Text); }
        public void PairAsked(string n, string c) => Asked = n + "|" + c; public void PairEnded(bool ok, string n) => Ended = ok + "|" + n;
        public void Dispose() { N.Dispose(); if (Directory.Exists(InboxDir)) Directory.Delete(InboxDir, true); }
        public JsonElement St => JsonDocument.Parse(JsonSerializer.Serialize(N.Status(), ShareNode.Json)).RootElement;
        public JsonElement[] Ms => JsonDocument.Parse(JsonSerializer.Serialize(N.Messages(), ShareNode.Json)).RootElement.EnumerateArray().ToArray();
    }
    private static async Task Until(Func<bool> f, string what, int sec = 40) { for (int i = 0; i < sec * 20; i++) { if (f()) return; await Task.Delay(50); } Assert.Fail("לא קרה: " + what); }
    private static int _port = 48200 + Random.Shared.Next(500) * 2;
    private static (Pc, Pc) Two() { int p = Interlocked.Add(ref _port, 2); return (new Pc("ראובן", p, p + 1), new Pc("שמעון", p + 1, p)); }
    private static async Task Pair(Pc a, Pc b, bool yes = true)
    {
        await Until(() => a.St.GetProperty("near").GetArrayLength() == 1, "גילוי"); a.N.PairStart(a.St.GetProperty("near")[0].GetProperty("key").GetString());
        await Until(() => b.Asked.Length > 0 && a.St.GetProperty("pair") is { ValueKind: JsonValueKind.Object } p && p.GetProperty("code").GetString().Length == 6, "קוד");
        Assert.Equal("ראובן|" + a.St.GetProperty("pair").GetProperty("code").GetString(), b.Asked); Assert.True(a.N.PairAnswer(true)); await Task.Delay(100); Assert.Equal(0, a.St.GetProperty("friends").GetArrayLength()); Assert.True(b.N.PairAnswer(yes));
        await Until(() => a.Ended.Length > 0 && b.Ended.Length > 0, "סיום");
    }
    private static string Friend(Pc a) => a.St.GetProperty("friends")[0].GetProperty("id").GetString();

    [Fact]
    public async Task Pair_message_question_and_chidush()
    {
        var (a, b) = Two(); using var _a = a; using var _b = b; await Pair(a, b); Assert.Equal("True|שמעון", a.Ended); Assert.Equal(b.N.Id, Friend(a)); Assert.Equal(a.N.Id, Friend(b));
        var q = a.N.Send(b.N.Id, new ShareMsg { Kind = "q", Text = "קשה מתוס׳\nשורה שנייה <b>", Refs = { new ShareRef { B = "בבא מציעא", R = "דף ב.", I = 7, X = "שנים אוחזין" } } });
        await Until(() => b.Ms.Length == 1 && a.Ms[0].GetProperty("got").GetInt32() == 1, "מסירה"); var m = b.Ms[0]; Assert.Equal("q", m.GetProperty("kind").GetString()); Assert.Equal(a.N.Id, m.GetProperty("with").GetString()); Assert.Equal(7, m.GetProperty("refs")[0].GetProperty("i").GetInt32()); Assert.Contains("ראובן|q|", b.Popups[0]);
        var an = b.N.Send(a.N.Id, new ShareMsg { Kind = "a", Text = "תירוץ", Re = q.Id }); await Until(() => a.Ms.Length == 2, "תשובה"); a.N.Close(q.Id, an.Id); await Until(() => b.Ms[0].GetProperty("best").GetString() == an.Id, "סגירת השאלה");
        byte[] z = RandomNumberGenerator.GetBytes(700_000); var c = a.N.SendChidush(b.N.Id, "חידוש", "חידוש.chidush", z, null); await Until(() => b.Ms.Length == 3, "הצעה"); await Task.Delay(500); Assert.Null(b.N.Chidush(c.Id)); // בלי אישור לא עובר כלום
        b.N.Answer(c.Id, true); await Until(() => b.Ms[2].GetProperty("file").GetProperty("state").GetString() == "got" && a.Ms[2].GetProperty("file").GetProperty("state").GetString() == "got", "קבלה"); Assert.Equal(z, b.N.Chidush(c.Id));
        Assert.DoesNotContain(a.Logs.Concat(b.Logs), l => l.Contains("ShareNode"));
    }

    [Fact]
    public async Task Offline_messages_wait_and_survive_a_restart()
    {
        var (a, b) = Two(); using var _a = a; using var _b = b; await Pair(a, b); string fb = b.N.Id; b.N.Stop(); a.N.Send(fb, new ShareMsg { Text = "מחכה" }); await Task.Delay(1500); Assert.Equal(0, a.Ms[0].GetProperty("got").GetInt32());
        a.N.Dispose(); a.Boot(); a.N.Start(); b.N.Start(); await Until(() => b.Ms.Length == 1, "מסירה אחרי הפעלה מחדש", 60); await Until(() => a.Ms[0].GetProperty("got").GetInt32() == 1, "אישור"); await Task.Delay(1000); Assert.Single(b.Ms);
    }

    [Fact]
    public async Task File_resumes_from_the_same_point_and_is_verified()
    {
        var (a, b) = Two(); using var _a = a; using var _b = b; await Pair(a, b); int size = int.Parse(Environment.GetEnvironmentVariable("SHARE_MB") ?? "200") * 1024 * 1024; string src = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".pdf");
        try
        {
            using (var w = File.Create(src)) { var buf = new byte[1 << 20]; for (int i = 0; i < size >> 20; i++) { Random.Shared.NextBytes(buf); w.Write(buf); } }
            var m = await a.N.SendFile(b.N.Id, src); await Until(() => b.Ms.Length == 1, "הצעה"); b.N.Answer(m.Id, true); await Until(() => b.Ms[0].GetProperty("file").GetProperty("done").GetInt64() > size / 20, "התחלה"); a.N.Stop(); await Task.Delay(700);
            string part = Directory.GetFiles(b.InboxDir, "*.part").Single(); long at = new FileInfo(part).Length; Assert.InRange(at, 1, size - 1); a.N.Start();
            await Until(() => b.Ms[0].GetProperty("file").GetProperty("state").GetString() == "got", "סיום", 120); string got = Directory.GetFiles(b.InboxDir).Single(); Assert.Equal(Path.GetFileName(src), Path.GetFileName(got));
            using var x = File.OpenRead(src); using var y = File.OpenRead(got); Assert.Equal(SHA256.HashData(x), SHA256.HashData(y));
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public async Task Changed_or_damaged_file_is_rejected()
    {
        var (a, b) = Two(); using var _a = a; using var _b = b; await Pair(a, b); string src = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            File.WriteAllText(src, "אמת"); var m = await a.N.SendFile(b.N.Id, src); File.WriteAllText(src, "שקר"); await Until(() => b.Ms.Length == 1, "הצעה"); b.N.Answer(m.Id, true);
            await Until(() => b.Ms[0].GetProperty("file").GetProperty("state").GetString() == "fail", "דחייה"); Assert.Empty(Directory.GetFiles(b.InboxDir));
            await Assert.ThrowsAsync<NotSupportedException>(async () => { File.WriteAllText(src + ".exe", "x"); try { await a.N.SendFile(b.N.Id, src + ".exe"); } finally { File.Delete(src + ".exe"); } });
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public async Task Wrong_code_makes_no_friends_and_blocked_friend_gets_nothing()
    {
        var (a, b) = Two(); using var _a = a; using var _b = b; await Pair(a, b, false); Assert.Equal(0, a.St.GetProperty("friends").GetArrayLength()); Assert.Equal(0, b.St.GetProperty("friends").GetArrayLength());
        var (c, d) = Two(); using var _c = c; using var _d = d; await Pair(c, d); d.N.Change(s => s.Friends[0].Blocked = true); c.N.Send(d.N.Id, new ShareMsg { Text = "חסום" }); await Task.Delay(6000); Assert.Empty(d.Ms); Assert.Equal(0, c.Ms[0].GetProperty("got").GetInt32());
        Assert.Equal("", c.St.GetProperty("friends")[0].GetProperty("kol").GetString());
    }

    [Fact]
    public async Task Hidden_computer_is_not_seen_and_does_not_pair()
    {
        var (a, b) = Two(); using var _a = a; using var _b = b; await Until(() => a.St.GetProperty("near").GetArrayLength() == 1, "גילוי"); string key = a.St.GetProperty("near")[0].GetProperty("key").GetString(); b.N.Change(s => s.VisibleUntil = 0); a.N.PairStart(key); await Until(() => a.Ended == "False|שמעון", "דחייה"); Assert.Equal("", b.Asked);
        await Until(() => a.St.GetProperty("near").GetArrayLength() == 0, "נעלם", 40);
    }

    [Fact]
    public void Names_and_messages_are_cleaned()
    {
        Assert.Equal("a.pdf", ShareNode.FileNameOf("..\\..\\a.pdf")); Assert.Equal("passwd", ShareNode.FileNameOf("/etc/passwd")); Assert.Equal("_CON.txt", ShareNode.FileNameOf("CON.txt")); Assert.Equal("a.txt-x", ShareNode.FileNameOf("a.txt:x"));
        foreach (string n in new[] { "x.exe", "x.EXE ", "x.exe.", "x.exe. .", "a\u202Efdp.exe", "x.ps1", "x.lnk", "x.docm", "x.html", "", "...", "a/" }) Assert.Null(ShareNode.FileNameOf(n));
        Assert.True(ShareNode.FileNameOf(new string('א', 400) + ".docx").Length <= 120); Assert.EndsWith(".docx", ShareNode.FileNameOf(new string('א', 400) + ".docx")); Assert.Equal("אב", ShareNode.Clean("א\u202E\u0000ב", 9)); Assert.Equal("א ב", ShareNode.Clean("א\nב", 9));
        ShareMsg P(string s) => ShareNode.Parse(JsonDocument.Parse(s).RootElement, new string('a', 64)); string id = "\"id\":\"0123456789abcdef\"";
        Assert.NotNull(P("{" + id + ",\"kind\":\"text\",\"text\":\"א\"}")); Assert.Null(P("{\"id\":\"../x\",\"kind\":\"text\",\"text\":\"א\"}")); Assert.Null(P("{" + id + ",\"kind\":\"run\",\"text\":\"א\"}")); Assert.Null(P("{" + id + ",\"kind\":\"text\",\"text\":\"\"}"));
        Assert.Null(P("{" + id + ",\"kind\":\"file\",\"file\":{\"name\":\"a.exe\",\"size\":5,\"sha\":\"" + new string('a', 64) + "\"}}")); Assert.Null(P("{" + id + ",\"kind\":\"file\",\"file\":{\"name\":\"a.pdf\",\"size\":-1,\"sha\":\"" + new string('a', 64) + "\"}}")); Assert.Null(P("{" + id + ",\"kind\":\"chidush\",\"file\":{\"name\":\"a.chidush\",\"size\":99999999,\"sha\":\"" + new string('a', 64) + "\"}}")); Assert.Null(P("[]"));
        var m = P("{" + id + ",\"kind\":\"text\",\"text\":\"א\",\"out\":true,\"path\":\"c:\\\\x\",\"to\":{\"b\":true},\"refs\":[{\"b\":\"\"},5,{\"b\":\"ספר\",\"i\":-4}]}"); Assert.False(m.Out); Assert.Empty(m.To); Assert.Single(m.Refs); Assert.Equal(0, m.Refs[0].I);
    }

    [Fact]
    public void Only_local_addresses_and_codes_depend_on_every_part()
    {
        foreach (string s in new[] { "192.168.1.5", "10.0.0.1", "172.16.0.1", "169.254.3.3", "127.0.0.1", "fe80::1" }) Assert.True(ShareNode.IsLocal(IPAddress.Parse(s)), s); foreach (string s in new[] { "8.8.8.8", "172.32.0.1", "192.169.0.1", "2001:4860::1", "::ffff:8.8.8.8" }) Assert.False(ShareNode.IsLocal(IPAddress.Parse(s)), s);
        byte[] x = new byte[16], y = new byte[16]; y[0] = 1; string c = ShareNode.Code("a", "b", x, y); Assert.Matches("^[0-9]{6}$", c); Assert.NotEqual(c, ShareNode.Code("a", "c", x, y)); Assert.NotEqual(c, ShareNode.Code("a", "b", y, x));
    }

    [Fact]
    public async Task Group_message_reaches_the_friend_and_the_answer_returns()
    {
        var (a, b) = Two(); using var _a = a; using var _b = b; await Pair(a, b); string g = new('c', 24); a.N.Change(s => s.Groups.Add(new ShareGroup { Id = g, Name = "החבורה", Ids = { b.N.Id } })); a.N.Send(g, new ShareMsg { Kind = "q", Text = "לכולם" });
        await Until(() => b.Ms.Length == 1, "הודעה בחבורה"); Assert.Equal(g, b.Ms[0].GetProperty("with").GetString()); Assert.Equal("החבורה", b.St.GetProperty("groups")[0].GetProperty("name").GetString()); b.N.Send(g, new ShareMsg { Text = "תשובה" }); await Until(() => a.Ms.Length == 2, "חזרה"); Assert.Equal(g, a.Ms[1].GetProperty("with").GetString());
    }

    /// <summary>כמו שרת הממסר האמיתי: 8KB להודעה, מאה אחרונות, ומי שלא הקשיב לא מקבל את מה שלפניו</summary>
    private sealed class Relay : IShareRelay
    {
        private sealed class Room { public long Seq; public readonly List<(long N, string B)> Log = new(); } private readonly Dictionary<string, Room> _r = new(); public int Sent, Polls; public bool Down; public readonly List<string> All = new();
        private Room Of(string r) { if (r.Length != 16) throw new HttpRequestException("404"); lock (_r) return _r.TryGetValue(r, out var x) ? x : _r[r] = new(); }
        public Task Send(string room, string body, CancellationToken ct) { if (Down || System.Text.Encoding.UTF8.GetByteCount(body) > 8192) throw new HttpRequestException("413"); var r = Of(room); lock (_r) { Sent++; All.Add(body); r.Log.Add((++r.Seq, body)); if (r.Log.Count > 100) r.Log.RemoveAt(0); } return Task.Delay(5, ct); }
        public async Task<(long, List<string>)> Poll(string room, long since, int wait, CancellationToken ct) { if (Down) throw new HttpRequestException("down"); var r = Of(room); long at; lock (_r) { Polls++; at = since < 0 ? r.Seq : since; } for (int i = 0; ; i++) { lock (_r) { var l = r.Log.Where(x => x.N > at).Select(x => x.B).ToList(); if (l.Count > 0 || i >= wait * 50) return (r.Seq, l); } await Task.Delay(20, ct); } }
    }
    private static async Task<(Pc, Pc)> Far(IShareRelay r)
    {
        int p = Interlocked.Add(ref _port, 2); var a = new Pc("ראובן", p, 0, r); var b = new Pc("שמעון", p + 1, 0, r); foreach (var x in new[] { a, b }) x.N.Change(s => s.VisibleUntil = 0); string code = b.N.InviteMake(); Assert.Matches("^[A-Z2-9]{10}$", code); await Task.Delay(1500); a.N.InviteJoin(code.ToLowerInvariant().Insert(5, "-"));
        await Until(() => b.Asked.Length > 0 && a.St.GetProperty("pair") is { ValueKind: JsonValueKind.Object } q && q.GetProperty("code").GetString().Length == 6, "קוד מרחוק"); Assert.Equal("ראובן|" + a.St.GetProperty("pair").GetProperty("code").GetString(), b.Asked); a.N.PairAnswer(true); b.N.PairAnswer(true); await Until(() => a.Ended.Length > 0 && b.Ended.Length > 0, "סיום"); Assert.Equal("True|שמעון", a.Ended); return (a, b);
    }

    [Fact]
    public async Task Remote_friends_pair_chat_and_send_a_chidush_through_a_blind_server()
    {
        var r = new Relay(); var (a, b) = await Far(r); using var _a = a; using var _b = b; a.N.Send(b.N.Id, new ShareMsg { Text = "secret-word" }); await Until(() => b.Ms.Length == 1 && a.Ms[0].GetProperty("got").GetInt32() == 1, "הודעה מרחוק", 90); Assert.Equal("net", a.St.GetProperty("friends")[0].GetProperty("via").GetString());
        byte[] z = RandomNumberGenerator.GetBytes(300_000); var c = b.N.SendChidush(a.N.Id, "חידוש", "ח.chidush", z, null); await Until(() => a.Ms.Length == 2, "הצעה", 90); a.N.Answer(c.Id, true); await Until(() => a.Ms[1].GetProperty("file").GetProperty("state").GetString() == "got", "קבלה מרחוק", 90); Assert.Equal(z, a.N.Chidush(c.Id));
        lock (r.All) { Assert.DoesNotContain(r.All, m => m.Contains("secret-word") || m.Contains(a.N.Id) || m.Contains(b.N.Id) || m.Contains(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("secret-word"))[..12])); }
        string src = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".pdf"); File.WriteAllBytes(src, new byte[5000]); try { var f = await a.N.SendFile(b.N.Id, src); await Until(() => b.Ms.Length == 3, "הצעת קובץ", 90); b.N.Answer(f.Id, true); await Task.Delay(4000); Assert.Equal("wanted", b.Ms[2].GetProperty("file").GetProperty("state").GetString()); } finally { File.Delete(src); }
    }

    [Fact]
    public async Task Remote_waits_when_the_server_or_the_internet_is_off()
    {
        var r = new Relay(); var (a, b) = await Far(r); using var _a = a; using var _b = b; b.Offline = true; await Task.Delay(500); a.N.Send(b.N.Id, new ShareMsg { Text = "מחכה" }); await Task.Delay(5000); Assert.Empty(b.Ms); b.Offline = false; await Until(() => b.Ms.Length == 1, "אחרי שחזר", 120); await Task.Delay(500); Assert.Single(b.Ms);
    }

    [Fact]
    public async Task Picture_reaches_the_friend_and_only_a_real_jpeg_passes()
    {
        var (a, b) = Two(); using var _a = a; using var _b = b; byte[] j = new byte[900]; j[0] = 0xFF; j[1] = 0xD8; j[2] = 0xFF; string img = Convert.ToBase64String(j); a.N.Change(s => { s.Img = img; s.Kol = "כולל"; }); await Pair(a, b); await Until(() => b.N.Read(s => s.Friends[0].Img) == img, "תמונה אחרי חיבור");
        a.N.Change(s => { s.Img = ""; s.Kol = "אחר"; }); a.N.Announce(); await Until(() => b.N.Read(s => s.Friends[0].Img.Length == 0 && s.Friends[0].Kol == "אחר"), "הסרה"); Assert.Empty(b.Ms); Assert.Empty(b.Popups);
        Assert.Equal("", ShareNode.Image(Convert.ToBase64String(new byte[900]))); Assert.Equal("", ShareNode.Image("<svg>")); Assert.Equal("", ShareNode.Image(new string('A', 40000))); Assert.Equal(img, ShareNode.Image(img));
    }
}
