// משיכת אנשי קשר ושיחות אחרונות מהטלפון ב-Bluetooth ‏(PBAP מעל OBEX).
// Obex ו-BtEndPoint מבוססים על app/bridge/Obex.cs של "דיבורית" מאת @YAHBDK ‏(https://gitlab.com/YAHBDK/diburit),
// ‏Copyright 2026 YAHBDK, רישיון Apache 2.0 — הנוסח המלא ב-docs/licenses/diburit-LICENSE.txt. גם VCard לפי הכללים של app/contacts.py שם.
// מה שונה: שמירה על גודל מרבי, זמן כולל מוגבל, בלי כתובת לבדיקות בממשק הציבורי, וניתוח הכרטיסים נכתב מחדש ב-C#.
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace OtzariaBridge;

/// <summary>SOCKADDR_BTH: ערוץ 0 — Windows מוצא את הערוץ לפי מזהה השירות</summary>
public sealed class BtEndPoint : EndPoint
{
    public const AddressFamily Family = (AddressFamily)32;
    private readonly ulong _addr; private readonly Guid _service;
    public BtEndPoint(ulong addr, Guid service) { _addr = addr; _service = service; }
    public override AddressFamily AddressFamily => Family;
    public override SocketAddress Serialize()
    {
        var sa = new SocketAddress(Family, 30);
        byte[] a = BitConverter.GetBytes(_addr), g = _service.ToByteArray();
        for (int i = 0; i < 8; i++) sa[2 + i] = a[i];
        for (int i = 0; i < 16; i++) sa[10 + i] = g[i];
        return sa;
    }
}

public sealed class ObexException : Exception
{
    public int Code { get; }
    public ObexException(string what, int code) : base(what + " 0x" + code.ToString("X2")) => Code = code;
}

/// <summary>לקוח OBEX לספר הטלפונים בלבד. קריאה בלבד: אין בו שום פעולה שכותבת לטלפון</summary>
public sealed class Obex : IDisposable
{
    public static readonly Guid PhoneBook = new("0000112f-0000-1000-8000-00805f9b34fb");
    private static readonly byte[] Target = Convert.FromHexString("796135F0F0C511D809660800200C9A66");
    private const int Continue = 0x90, Ok = 0xA0, MaxBytes = 24 * 1024 * 1024;
    private readonly Socket _sock; private readonly Stopwatch _clock = Stopwatch.StartNew(); private readonly int _maxSeconds; private byte[] _conn;

    public Obex(Socket sock, EndPoint ep, int maxSeconds = 170)
    {
        _sock = sock; _maxSeconds = maxSeconds;
        try
        {
            _sock.ReceiveTimeout = 60000; // זמן לאשר בטלפון
            _sock.SendTimeout = 20000;
            _sock.Connect(ep);
            var m = new MemoryStream();
            m.Write(new byte[] { 0x10, 0, 0xFF, 0xFF });
            Header(m, 0x46, Target);
            byte[] r = Exchange(0x80, m);
            if (r[0] != Ok) throw new ObexException("connect", r[0]);
            foreach (var (id, d) in Parse(r, 7)) if (id == 0xCB) _conn = d;
        }
        catch { _sock.Dispose(); throw; }
    }

    public static Obex Open(ulong address) => new(new Socket(BtEndPoint.Family, SocketType.Stream, (ProtocolType)3), new BtEndPoint(address, PhoneBook));
    public void Dispose() => _sock.Dispose();

    private static void Header(Stream s, byte id, byte[] data)
    {
        int n = data.Length + 3;
        s.WriteByte(id); s.WriteByte((byte)(n >> 8)); s.WriteByte((byte)n); s.Write(data);
    }

    private MemoryStream Begin() { var m = new MemoryStream(); if (_conn != null) { m.WriteByte(0xCB); m.Write(_conn); } return m; }

    private byte[] Exchange(byte op, MemoryStream body)
    {
        if (_clock.Elapsed.TotalSeconds > _maxSeconds) throw new TimeoutException();
        int n = (int)body.Length + 3;
        var p = new byte[n];
        p[0] = op; p[1] = (byte)(n >> 8); p[2] = (byte)n;
        body.ToArray().CopyTo(p, 3);
        for (int sent = 0; sent < n;) sent += _sock.Send(p, sent, n - sent, SocketFlags.None);
        var head = new byte[3];
        Fill(head, 0);
        var r = new byte[Math.Max(3, head[1] << 8 | head[2])];
        head.CopyTo(r, 0);
        Fill(r, 3);
        return r;
    }

    private void Fill(byte[] b, int at)
    {
        while (at < b.Length)
        {
            int n = _sock.Receive(b, at, b.Length - at, SocketFlags.None);
            if (n <= 0) throw new IOException("the phone closed the connection");
            at += n;
        }
    }

    private static List<(byte Id, byte[] Data)> Parse(byte[] p, int i)
    {
        var l = new List<(byte, byte[])>();
        while (i < p.Length)
        {
            byte id = p[i]; int start, len;
            if (id < 0x80) { if (i + 3 > p.Length) break; start = i + 3; len = (p[i + 1] << 8 | p[i + 2]) - 3; }
            else { start = i + 1; len = id < 0xC0 ? 1 : 4; }
            if (len < 0 || start + len > p.Length) break;
            l.Add((id, p[start..(start + len)]));
            i = start + len;
        }
        return l;
    }

    private void Get(string name, byte[] app, MemoryStream output)
    {
        var m = Begin();
        Header(m, 0x01, Encoding.BigEndianUnicode.GetBytes(name + "\0"));
        Header(m, 0x42, Encoding.ASCII.GetBytes("x-bt/phonebook\0"));
        Header(m, 0x4C, app);
        while (true)
        {
            byte[] r = Exchange(0x83, m);
            if (r[0] != Continue && r[0] != Ok) throw new ObexException("get", r[0]);
            foreach (var (id, d) in Parse(r, 3)) if (id is 0x48 or 0x49) output.Write(d);
            if (output.Length > MaxBytes) throw new IOException("too much data");
            if (r[0] == Ok) return;
            m = Begin();
        }
    }

    // עד 65535 רשומות, vCard 2.1, ורק שם ומספרים: בלי תמונות, כתובות והערות
    private static readonly byte[] App = { 0x06, 8, 0, 0, 0, 0, 0, 0, 0, 0x87, 0x04, 2, 0xFF, 0xFF, 0x07, 1, 0 };
    private static readonly byte[] CallApp = { 0x04, 2, 0xFF, 0xFF, 0x07, 1, 0 };

    public byte[] ReadContacts()
    {
        var m = new MemoryStream();
        try { Get("telecom/pb.vcf", App, m); }
        catch (ObexException) { m.SetLength(0); Get("telecom/pb.vcf", CallApp, m); } // טלפון שאינו מכיר את הסינון
        long phone = m.Length;
        try { m.WriteByte((byte)'\n'); Get("SIM1/telecom/pb.vcf", CallApp, m); }
        catch (ObexException) { m.SetLength(phone); } // אין אנשי קשר ב-SIM, או שהטלפון לא תומך
        return m.ToArray();
    }

    public byte[] ReadCalls()
    {
        var m = new MemoryStream();
        try { Get("telecom/cch.vcf", CallApp, m); }
        catch (ObexException) { m.SetLength(0); Get("telecom/cch.vcf", new byte[] { 0x04, 2, 0, 100, 0x07, 1, 0 }, m); }
        return m.ToArray();
    }
}

/// <summary>כרטיסי vCard מהטלפון: שם, מספרים, ובשיחות גם סוג וזמן</summary>
public static class VCard
{
    public sealed record Card(string Name, List<string> Numbers, string Kind, string Time);
    private static readonly Regex Field = new(@"^(BEGIN|END|VERSION|N|FN|TEL|URL|EMAIL|ADR|ORG|TITLE|NOTE|BDAY|PHOTO|REV|UID|X-[A-Z-]+)[;:]");

    public static List<Card> Read(byte[] raw)
    {
        var lines = new List<string>();
        foreach (string ln in Encoding.UTF8.GetString(raw).Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            string last = lines.Count > 0 ? lines[^1] : "";
            bool qp = last.EndsWith('=') && last.Split(':')[0].Contains("QUOTED-PRINTABLE", StringComparison.OrdinalIgnoreCase);
            if (qp && !Field.IsMatch(ln)) lines[^1] = last[..^1] + ln; // יש טלפון שמשאיר = בסוף גם כשהשורה הבאה היא שדה חדש
            else if (ln.Length > 0 && ln[0] is ' ' or '\t' && lines.Count > 0) lines[^1] += ln[1..];
            else lines.Add(ln);
        }
        var cards = new List<Card>(); string fn = null, n = "", kind = "", time = ""; List<string> nums = null;
        foreach (string ln in lines)
        {
            int c = ln.IndexOf(':'); if (c < 0) continue;
            string[] p = ln[..c].ToUpperInvariant().Split(';'); string key = p[0].Split('.')[^1].Trim(), val = ln[(c + 1)..];
            if (key == "BEGIN") { fn = ""; n = kind = time = ""; nums = new(); continue; }
            if (nums == null) continue;
            if (p.Any(x => x.Contains("QUOTED-PRINTABLE"))) val = Decode(val);
            val = val.Trim();
            switch (key)
            {
                case "FN": fn = Unescape(val); break;
                case "N": string[] q = Regex.Split(val, @"(?<!\\);").Select(x => Unescape(x.Trim())).Concat(new[] { "", "", "" }).ToArray(); n = string.Join(" ", new[] { q[1], q[2], q[0] }.Where(x => x.Length > 0)); break;
                case "TEL": string t = Clean(val); if (t.Length > 1 && !nums.Contains(t)) nums.Add(t); break;
                case "X-IRMC-CALL-DATETIME": kind = new[] { "MISSED", "RECEIVED", "DIALED" }.FirstOrDefault(k => p.Any(x => x.Contains(k))) ?? ""; time = CleanTime(val); break;
                case "END": string name = CleanName(fn); if (name.Length == 0) name = CleanName(n); cards.Add(new Card(name.Length > 80 ? name[..80] : name, nums, kind.ToLowerInvariant(), time)); nums = null; break;
            }
        }
        return cards;
    }

    private const string Junk = "URL CHARSET=UTF-8";
    /// <summary>יש טלפון ששולח ביומן השיחות, במקום שם, שארית של השדה הבא בכרטיס: URL;CHARSET=UTF-8. שם קצר נדבק לסופה. נשאר רק השם האמיתי</summary>
    public static string CleanName(string v)
    {
        string s = Regex.Replace(v ?? "", @"[\x00-\x1F]+", "").Trim(), t = Regex.Replace(Regex.Replace(s, @"^[\s;:]+", ""), @"^URL[\s;]+", "URL ");
        for (int i = Junk.Length; i > 1; i--)
        {
            if (!t.StartsWith(Junk[..i], StringComparison.Ordinal)) continue;
            string r = t[i..];
            return i == Junk.Length || (i > 7 && r.Length == 0) || (r.Length > 0 && r[0] is >= 'א' and <= 'ת') ? Regex.Replace(r, @"^[\s;:]+", "") : s;
        }
        return s;
    }
    private static string Unescape(string s) => s.Replace("\\,", ",").Replace("\\;", ";");
    /// <summary>ספרות, + בתחילה, ופסיק להשהיה. ‎+972 ו-00972 הופכים ל-0</summary>
    public static string Clean(string s)
    {
        s = Regex.Replace(s ?? "", @"[^\d+*#]", "");
        return Regex.Replace(s, @"^(?:\+|00)972(?=\d{8,9}$)", "0");
    }
    private static string Decode(string s)
    {
        var b = new List<byte>();
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '=' && i + 2 < s.Length + 0 && byte.TryParse(s.AsSpan(i + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte x)) { b.Add(x); i += 2; }
            else b.AddRange(Encoding.UTF8.GetBytes(s[i].ToString()));
        }
        return Encoding.UTF8.GetString(b.ToArray());
    }
    /// <summary>YYYY-MM-DDTHH:MM, או ריק כשאין זמן אמיתי (שעון שהתאפס, או תאריך עתידי)</summary>
    public static string CleanTime(string t)
    {
        var m = Regex.Match(t ?? "", @"^(\d{4})\D?(\d\d)\D?(\d\d)\D*(\d\d)\D?(\d\d)");
        if (!m.Success || !DateTime.TryParseExact(string.Concat(m.Groups.Cast<Group>().Skip(1).Select(g => g.Value)), "yyyyMMddHHmm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return "";
        return d.Year < 2005 || d > DateTime.Now.AddDays(2) ? "" : d.ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture);
    }
}
