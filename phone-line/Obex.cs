// קריאת אנשי קשר ושיחות (PBAP) מהטלפון, בערוץ בלוטוס נפרד מהשיחות.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

class BtEndPoint : EndPoint
{
    readonly ulong addr; readonly Guid service;
    public BtEndPoint(ulong a, Guid s) { addr = a; service = s; }
    public override AddressFamily AddressFamily { get { return (AddressFamily)32; } }
    public override SocketAddress Serialize()       // SOCKADDR_BTH: ערוץ 0 = Windows מוצא אותו לפי השירות
    {
        var sa = new SocketAddress((AddressFamily)32, 30);
        byte[] a = BitConverter.GetBytes(addr), g = service.ToByteArray();
        for (int i = 0; i < 8; i++) sa[2 + i] = a[i];
        for (int i = 0; i < 16; i++) sa[10 + i] = g[i];
        return sa;
    }
}

class ObexException : Exception
{
    public readonly int Code;
    public ObexException(string what, int code) : base(what + " 0x" + code.ToString("X2")) { Code = code; }
}

class Obex : IDisposable
{
    public static readonly Guid PhoneBook = new Guid("0000112f-0000-1000-8000-00805f9b34fb");
    static readonly byte[] PhoneBookTarget = Hex("796135f0f0c511d809660800200c9a66");
    const int Continue = 0x90, Ok = 0xA0;

    readonly Socket sock;
    byte[] connId;

    static byte[] Hex(string s)
    {
        var b = new byte[s.Length / 2];
        for (int i = 0; i < b.Length; i++) b[i] = Convert.ToByte(s.Substring(i * 2, 2), 16);
        return b;
    }

    // phone: כתובת הבלוטוס ב-12 ספרות. tcp:<port> משמש לבדיקות בלי טלפון
    public Obex(string phone, Guid service)
    {
        EndPoint ep;
        if (phone.StartsWith("tcp:"))
        {
            ep = new IPEndPoint(IPAddress.Loopback, int.Parse(phone.Substring(4)));
            sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        }
        else
        {
            ep = new BtEndPoint(Convert.ToUInt64(phone.Replace(":", ""), 16), service);
            sock = new Socket((AddressFamily)32, SocketType.Stream, (ProtocolType)3);
        }
        try
        {
            sock.ReceiveTimeout = 60000;            // זמן לאשר בטלפון
            sock.SendTimeout = 20000;
            sock.Connect(ep);
            var m = new MemoryStream();
            m.Write(new byte[] { 0x10, 0, 0xFF, 0xFF }, 0, 4);
            Header(m, 0x46, PhoneBookTarget);
            byte[] r = Exchange(0x80, m);
            if (r[0] != Ok) throw new ObexException("connect", r[0]);
            foreach (var h in Parse(r, 7)) if (h.Key == 0xCB) connId = h.Value;
        }
        catch { sock.Close(); throw; }
    }

    public void Dispose() { sock.Close(); }

    static void Header(Stream s, byte id, byte[] data)
    {
        int n = data.Length + 3;
        s.WriteByte(id); s.WriteByte((byte)(n >> 8)); s.WriteByte((byte)n);
        s.Write(data, 0, data.Length);
    }

    MemoryStream Begin(params byte[] head)
    {
        var m = new MemoryStream();
        m.Write(head, 0, head.Length);
        if (connId != null) { m.WriteByte(0xCB); m.Write(connId, 0, 4); }
        return m;
    }

    byte[] Exchange(byte op, MemoryStream body)
    {
        int n = (int)body.Length + 3;
        var p = new byte[n];
        p[0] = op; p[1] = (byte)(n >> 8); p[2] = (byte)n;
        body.ToArray().CopyTo(p, 3);
        for (int sent = 0; sent < n; ) sent += sock.Send(p, sent, n - sent, SocketFlags.None);
        var head = new byte[3];
        Fill(head, 0);
        var r = new byte[Math.Max(3, head[1] << 8 | head[2])];
        head.CopyTo(r, 0);
        Fill(r, 3);
        return r;
    }

    void Fill(byte[] b, int at)
    {
        while (at < b.Length)
        {
            int n = sock.Receive(b, at, b.Length - at, SocketFlags.None);
            if (n <= 0) throw new IOException("the phone closed the connection");
            at += n;
        }
    }

    static List<KeyValuePair<byte, byte[]>> Parse(byte[] p, int i)
    {
        var list = new List<KeyValuePair<byte, byte[]>>();
        while (i < p.Length)
        {
            byte id = p[i];
            int start, len;
            if (id < 0x80)
            {
                if (i + 3 > p.Length) break;
                start = i + 3; len = (p[i + 1] << 8 | p[i + 2]) - 3;
            }
            else { start = i + 1; len = id < 0xC0 ? 1 : 4; }
            if (len < 0 || start + len > p.Length) break;
            var d = new byte[len];
            Array.Copy(p, start, d, 0, len);
            list.Add(new KeyValuePair<byte, byte[]>(id, d));
            i = start + len;
        }
        return list;
    }

    // מושך אובייקט שלם אל out; מחזיר כמה בתים התקבלו
    public long Get(string name, string type, byte[] app, Stream output, Action<long> progress = null)
    {
        var m = Begin();
        if (name != null) Header(m, 0x01, Encoding.BigEndianUnicode.GetBytes(name + "\0"));
        if (type != null) Header(m, 0x42, Encoding.ASCII.GetBytes(type + "\0"));
        if (app != null) Header(m, 0x4C, app);
        long total = 0;
        while (true)
        {
            byte[] r = Exchange(0x83, m);
            if (r[0] != Continue && r[0] != Ok) throw new ObexException("get", r[0]);
            foreach (var h in Parse(r, 3))
                if (h.Key == 0x48 || h.Key == 0x49) { output.Write(h.Value, 0, h.Value.Length); total += h.Value.Length; }
            if (progress != null) progress(total);
            if (r[0] == Ok) return total;
            m = Begin();
        }
    }

    public byte[] ReadPhoneBook()
    {
        // עד 65535 רשומות, vCard 2.1
        byte[] app = { 0x04, 2, 0xFF, 0xFF, 0x07, 1, 0 };
        var m = new MemoryStream();
        Get("telecom/pb.vcf", "x-bt/phonebook", app, m);
        try { m.WriteByte((byte)'\n'); Get("SIM1/telecom/pb.vcf", "x-bt/phonebook", app, m); }
        catch (ObexException) { }               // אין אנשי קשר ב-SIM, או שהטלפון לא תומך
        return m.ToArray();
    }

    public byte[] ReadCalls()
    {
        var m = new MemoryStream();
        // הרשימה כולה: יש טלפונים ששולחים קודם את הישנות או סוג אחרי סוג, ואז ב-100 הראשונות חסרות החדשות
        try { Get("telecom/cch.vcf", "x-bt/phonebook", new byte[] { 0x04, 2, 0xFF, 0xFF, 0x07, 1, 0 }, m); }
        catch (ObexException)
        {
            m.SetLength(0);
            Get("telecom/cch.vcf", "x-bt/phonebook", new byte[] { 0x04, 2, 0, 100, 0x07, 1, 0 }, m);
        }
        return m.ToArray();
    }
}
