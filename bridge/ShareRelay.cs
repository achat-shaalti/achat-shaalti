using System.Collections.Concurrent;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OtzariaBridge;

/// <summary>שרת ממסר: מוסיף הודעה לחדר, ומחזיר את החדשות. אינו מבין את התוכן</summary>
public interface IShareRelay
{
    Task Send(string room, string body, CancellationToken ct);
    Task<(long Next, List<string> Messages)> Poll(string room, long since, int wait, CancellationToken ct);
}

/// <summary>
/// שרת הממסר של "חברותא", מאת יהודה זקש ובאישורו (https://github.com/yeuda-zaksh/chavruta, התיקייה relay, רישיון MIT).
/// עד 8KB להודעה, ומאה הודעות אחרונות בזיכרון בלבד. מכסה משותפת לכל המשתמשים, ולכן פונים אליו במשורה (ר' ShareHub).
/// </summary>
public sealed class ZakshRelay : IShareRelay
{
    private const string Base = "https://chavruta-relay.chavruta.workers.dev"; private const int Max = 2 * 1024 * 1024;
    private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = TimeSpan.FromSeconds(45), MaxResponseContentBufferSize = Max };
    public async Task Send(string room, string body, CancellationToken ct) { using var c = new StringContent(body, Encoding.UTF8, "application/json"); using var r = await Http.PostAsync(Base + "/r/" + room + "/send", c, ct); r.EnsureSuccessStatusCode(); }
    public async Task<(long, List<string>)> Poll(string room, long since, int wait, CancellationToken ct)
    {
        using var d = JsonDocument.Parse(await Http.GetStringAsync(Base + "/r/" + room + "/poll?since=" + since + "&wait=" + wait, ct)); var l = new List<string>();
        foreach (var m in d.RootElement.GetProperty("messages").EnumerateArray()) if (m.ValueKind == JsonValueKind.String) l.Add(m.GetString()); return (d.RootElement.GetProperty("next").GetInt64(), l);
    }
}

/// <summary>
/// חיבור מרחוק (1.0.24): ערוץ בין שני חברים דרך שרת ממסר. מעליו רץ אותו TLS הדדי של ShareNode, ולכן השרת רואה רק תוכן מוצפן.
/// לכל מחשב חדר אחד שממנו הוא קורא. המכסה של השרת משותפת, ולכן מקשיבים ברצף רק בזמן תעבורה. כשהעמוד פתוח: 20 שניות בכל דקה עגולה. אחרת: 20 שניות בכל רבע שעה עגולה, באותו זמן אצל כולם.
/// </summary>
public sealed class ShareHub
{
    public const int Slot = 900, PageSlot = 60, Window = 20, Wait = 25, Piece = 5400, MaxStreams = 8;
    private readonly IShareRelay _r; private readonly Action<string> _log; private readonly Func<long> _now; private readonly int _slot;
    /// <summary>החדר שלי, והמפתחות: מזהה החבר ← (החדר שלו, המפתח המשותף). ההזמנה: מזהה שמתחיל ב-invite</summary>
    public sealed record Peer(string Id, string Room, byte[] Key);
    private readonly Func<(string Room, string Me, List<Peer> Peers)> _book; private readonly Action<string> _alive; private readonly Action<string, Stream> _incoming; private readonly Func<List<string>> _want; private readonly Func<bool> _page;
    private readonly ConcurrentDictionary<string, RelayStream> _streams = new(); private long _active; private string _state = "";
    public string State => _state;

    public ShareHub(IShareRelay r, Func<(string, string, List<Peer>)> book, Func<List<string>> want, Action<string> alive, Action<string, Stream> incoming, Action<string> log, Func<bool> page, int slot = Slot, Func<long> now = null)
    { _page = page; _r = r; _book = book; _want = want; _alive = alive; _incoming = incoming; _log = log; _slot = slot; _now = now ?? (() => DateTimeOffset.UtcNow.ToUnixTimeSeconds()); }

    public static string RoomOf(string id) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("avrech-inbox|" + id))).ToLowerInvariant()[..16];
    public void Touch(int seconds = 40) { long t = _now() + seconds; if (t > Interlocked.Read(ref _active)) Interlocked.Exchange(ref _active, t); }
    private int Every => _page() ? Math.Min(PageSlot, _slot) : _slot;
    private bool Active => Interlocked.Read(ref _active) > _now();

    private static string Mac(byte[] key, string from, string to, string k, string s, int q, long t, string d) => Convert.ToBase64String(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(string.Join('|', "relay", from, to, k, s, q, t, d))).AsSpan(0, 18));
    internal Task Post(Peer p, string me, string k, string s, int q, string d, CancellationToken ct) { long t = _now(); return _r.Send(p.Room, JsonSerializer.Serialize(new Dictionary<string, object> { ["v"] = 1, ["k"] = k, ["s"] = s, ["q"] = q, ["t"] = t, ["d"] = d, ["m"] = Mac(p.Key, me, p.Id, k, s, q, t, d) }, ShareNode.Json), ct); }

    /// <summary>ערוץ חדש אל חבר</summary>
    public Stream Open(Peer p, string me) { if (_streams.Count >= MaxStreams) throw new IOException("streams"); string s = Convert.ToHexString(RandomNumberGenerator.GetBytes(9)).ToLowerInvariant(); var x = new RelayStream(this, p, me, s, () => _streams.TryRemove(p.Id + s, out _)); _streams[p.Id + s] = x; Touch(); return x; }

    public async Task Run(CancellationToken ct)
    {
        _ = Task.Run(() => Greet(ct), CancellationToken.None); long since = -1; string room = ""; int bad = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var b = _book(); if (b.Room.Length == 0) { _state = ""; since = -1; await Task.Delay(3000, ct); continue; } if (b.Room != room) { room = b.Room; since = -1; }
                long at = _now() % Every; if (!Active && at >= Window) { since = -1; await Task.Delay(1000, ct); continue; }
                var (next, l) = await _r.Poll(room, since, Active ? Wait : (int)Math.Max(1, Window - at), ct); since = next; bad = 0; _state = "ok"; foreach (string m in l) Take(m, b.Me, b.Peers, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is not OutOfMemoryException) { if (bad++ == 0) _log("share relay: " + ex.GetType().Name); _state = bad > 1 ? "off" : _state; since = -1; try { await Task.Delay(TimeSpan.FromSeconds(Math.Min(120, 3 << Math.Min(bad, 6))), ct); } catch (OperationCanceledException) { return; } }
        }
    }
    // ״אני כאן״: רק למי שיש לו משהו לקבל, או כשהעמוד פתוח. פעמיים בכל חלון, בגלל שעונים שאינם מדויקים
    private async Task Greet(CancellationToken ct)
    {
        long done = -1;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                long n = _now(), w0 = n % Every, k = (n - w0) * 2 + (w0 >= 11 ? 1 : 0); bool open = w0 is >= 3 and < Window - 2;
                if (open && k != done) { done = k; var b = _book(); var w = _want(); if (b.Room.Length > 0) foreach (var p in b.Peers.Where(p => w.Contains(p.Id)).Take(12)) await Post(p, b.Me, "hi", "0", 0, "", ct); }
                await Task.Delay(1000, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
        }
    }
    /// <summary>הזמנה מיידית, בלי לחכות לחלון: כשהמשתמש פתח את העמוד</summary>
    public async Task Hello(CancellationToken ct) { try { Touch(); var b = _book(); var w = _want(); if (b.Room.Length > 0) foreach (var p in b.Peers.Where(p => w.Contains(p.Id)).Take(12)) await Post(p, b.Me, "hi", "0", 0, "", ct); } catch (Exception ex) when (ex is not OutOfMemoryException) { } }

    private void Take(string m, string me, List<Peer> peers, CancellationToken ct)
    {
        try
        {
            using var j = JsonDocument.Parse(m); var e = j.RootElement; string S(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : "";
            if (e.ValueKind != JsonValueKind.Object) return; string k = S("k"), s = S("s"), d = S("d"), mac = S("m"); int q = e.GetProperty("q").GetInt32(); long t = e.GetProperty("t").GetInt64(); if (s.Length > 40 || Math.Abs(_now() - t) > 900) return;
            byte[] mb = Encoding.ASCII.GetBytes(mac); var p = peers.FirstOrDefault(x => CryptographicOperations.FixedTimeEquals(mb, Encoding.ASCII.GetBytes(Mac(x.Key, x.Id, me, k, s, q, t, d)))); if (p == null) return;
            Touch(_page() ? 300 : 60); string key = p.Id + s;
            switch (k)
            {
                case "hi": _alive(p.Id); _ = Safe(Post(p, me, "hi2", "0", 0, "", ct)); break;
                case "hi2": _alive(p.Id); break;
                case "dat":
                    if (!_streams.TryGetValue(key, out var x)) { if (q != 0 || _streams.Count >= MaxStreams) return; x = new RelayStream(this, p, me, s, () => _streams.TryRemove(key, out _)); _streams[key] = x; _alive(p.Id); _incoming(p.Id, x); }
                    x.Push(q, Convert.FromBase64String(d)); break;
                case "fin": if (_streams.TryGetValue(key, out var y)) y.End(); break;
            }
        }
        catch (Exception ex) when (ex is JsonException or FormatException or KeyNotFoundException or InvalidOperationException) { }
    }
    private static async Task Safe(Task t) { try { await t; } catch (Exception ex) when (ex is not OutOfMemoryException) { } }
}

/// <summary>זרם מעל הודעות ממוספרות. הודעה שחסרה סוגרת את הזרם, והשכבה שמעליו מתחילה שוב ומאותה נקודה</summary>
public sealed class RelayStream : Stream
{
    private readonly ShareHub _h; private readonly ShareHub.Peer _p; private readonly string _me, _s; private readonly Action _gone; private readonly CancellationTokenSource _cts = new();
    private readonly System.Threading.Channels.Channel<byte[]> _in = System.Threading.Channels.Channel.CreateBounded<byte[]>(400); private readonly SortedDictionary<int, byte[]> _early = new(); private int _next, _out; private byte[] _cur = Array.Empty<byte>(); private int _at;
    private readonly MemoryStream _buf = new(); private readonly SemaphoreSlim _w = new(1, 1); private bool _closed;
    internal RelayStream(ShareHub h, ShareHub.Peer p, string me, string s, Action gone) { _h = h; _p = p; _me = me; _s = s; _gone = gone; }

    internal void Push(int q, byte[] d)
    {
        lock (_early)
        {
            if (q < _next || d.Length > ShareHub.Piece || _early.Count > 200) return; _early[q] = d;
            while (_early.Remove(_next, out var n)) { _next++; if (!_in.Writer.TryWrite(n)) { End(); return; } }
        }
    }
    internal void End() => _in.Writer.TryComplete();
    public override async ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default)
    {
        while (_at >= _cur.Length) { if (!await _in.Reader.WaitToReadAsync(ct)) return 0; if (_in.Reader.TryRead(out var n)) { _cur = n; _at = 0; } }
        int c = Math.Min(b.Length, _cur.Length - _at); _cur.AsMemory(_at, c).CopyTo(b); _at += c; return c;
    }
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> b, CancellationToken ct = default)
    {
        await _w.WaitAsync(ct); try { _buf.Write(b.Span); while (_buf.Length >= ShareHub.Piece) await Part(ShareHub.Piece, ct); } finally { _w.Release(); }
        if (_buf.Length > 0) _ = Later();
    }
    // לחיצת היד של TLS אינה תמיד מרוקנת בעצמה: מה שנשאר יוצא אחרי רגע
    private async Task Later() { try { await Task.Delay(40, _cts.Token); await FlushAsync(_cts.Token); } catch (Exception ex) when (ex is not OutOfMemoryException) { if (!_cts.IsCancellationRequested) End(); } }
    public override async Task FlushAsync(CancellationToken ct) { await _w.WaitAsync(ct); try { if (_buf.Length > 0) await Part((int)_buf.Length, ct); } finally { _w.Release(); } }
    private async Task Part(int n, CancellationToken ct)
    {
        if (_closed) throw new IOException("closed"); byte[] all = _buf.ToArray(); string d = Convert.ToBase64String(all, 0, n); _buf.SetLength(0); _buf.Write(all, n, all.Length - n); int q = _out++; _h.Touch(60);
        try { await _h.Post(_p, _me, "dat", _s, q, d, ct); } catch (HttpRequestException ex) { throw new IOException("relay", ex); }
    }
    protected override void Dispose(bool disposing)
    {
        if (_closed) return; _closed = true; _cts.Cancel(); End(); _gone(); _ = Task.Run(async () => { try { using var t = new CancellationTokenSource(8000); await _h.Post(_p, _me, "fin", _s, 0, "", t.Token); } catch (Exception ex) when (ex is not OutOfMemoryException) { } }); base.Dispose(disposing);
    }
    public override bool CanRead => true; public override bool CanWrite => true; public override bool CanSeek => false; public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => FlushAsync(CancellationToken.None).GetAwaiter().GetResult(); public override int Read(byte[] b, int o, int n) => ReadAsync(b.AsMemory(o, n)).AsTask().GetAwaiter().GetResult(); public override void Write(byte[] b, int o, int n) => WriteAsync(b.AsMemory(o, n)).AsTask().GetAwaiter().GetResult();
    public override Task<int> ReadAsync(byte[] b, int o, int n, CancellationToken c) => ReadAsync(b.AsMemory(o, n), c).AsTask(); public override Task WriteAsync(byte[] b, int o, int n, CancellationToken c) => WriteAsync(b.AsMemory(o, n), c).AsTask();
    public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException(); public override void SetLength(long v) => throw new NotSupportedException();
}
