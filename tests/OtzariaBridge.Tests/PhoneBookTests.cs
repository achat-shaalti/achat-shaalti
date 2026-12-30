using System.Net;
using System.Net.Sockets;
using System.Text;
using OtzariaBridge;
using Xunit;

namespace OtzariaBridge.Tests;

public class PhoneBookTests
{
    private const string Cards = "BEGIN:VCARD\r\nVERSION:2.1\r\nN;CHARSET=UTF-8:כהן;דוד\r\nTEL;CELL:+972-50-111-1111\r\nTEL;HOME:03-1234567\r\nEND:VCARD\r\n" +
        "BEGIN:VCARD\r\nVERSION:2.1\r\nFN;CHARSET=UTF-8;ENCODING=QUOTED-PRINTABLE:=D7=9E=D7=A9=\r\n=D7=94\r\nTEL:0502222222\r\nEND:VCARD\r\n";
    private const string Calls = "BEGIN:VCARD\r\nTEL:0501111111\r\nX-IRMC-CALL-DATETIME;MISSED:20261223T101500\r\nEND:VCARD\r\n";

    [Fact]
    public void Cards_give_names_and_numbers()
    {
        var l = VCard.Read(Encoding.UTF8.GetBytes(Cards));
        Assert.Equal(new[] { "דוד כהן", "משה" }, l.Select(x => x.Name));
        Assert.Equal(new[] { "0501111111", "031234567" }, l[0].Numbers);
    }

    [Theory]
    [InlineData("URL CHARSET=UTF-8", "")]
    [InlineData("URL;CHARSET=UTF-8:", "")]
    [InlineData("URL CHARאיצה\0", "איצה")]
    [InlineData("URL CHARSET=UTF-8 כהן", "כהן")]
    [InlineData("דוד לוי", "דוד לוי")]
    [InlineData("URBAN", "URBAN")]
    [InlineData("URL Shop", "URL Shop")]
    public void Leftover_field_is_not_a_name(string raw, string name) => Assert.Equal(name, VCard.CleanName(raw));

    [Fact]
    public void Call_with_a_leftover_field_has_no_name() =>
        Assert.Equal("", Assert.Single(VCard.Read(Encoding.UTF8.GetBytes("BEGIN:VCARD\r\nVERSION:2.1\r\nN;CHARSET=UTF-8:;URL;CHARSET=UTF-8\r\nTEL:035161444\r\nX-IRMC-CALL-DATETIME;RECEIVED:\r\nEND:VCARD\r\n"))).Name);

    [Fact]
    public void Calls_give_kind_and_time()
    {
        var c = Assert.Single(VCard.Read(Encoding.UTF8.GetBytes(Calls)));
        Assert.Equal("missed", c.Kind); Assert.Equal("2026-12-23T10:15", c.Time);
        Assert.Equal("", VCard.CleanTime("20490101T000000")); Assert.Equal("", VCard.CleanTime("xx"));
    }

    [Fact]
    public void Reads_a_phonebook_in_parts_and_skips_a_missing_sim()
    {
        string big = string.Concat(Enumerable.Repeat(Cards, 1000));
        using var o = Connect(big, Calls);
        Assert.Equal(2000, VCard.Read(o.ReadContacts()).Count);
        Assert.Single(VCard.Read(o.ReadCalls()));
    }

    [Fact]
    public void Refusal_is_reported()
    {
        using var o = Connect(null, null);
        Assert.Throws<ObexException>(() => o.ReadContacts());
    }

    /// <summary>טלפון מדומה מעל TCP. null — הטלפון מסרב</summary>
    private static Obex Connect(string book, string calls)
    {
        var srv = new TcpListener(IPAddress.Loopback, 0); srv.Start();
        _ = Task.Run(() =>
        {
            using var c = srv.AcceptTcpClient(); srv.Stop(); var s = c.GetStream(); byte[] rest = Array.Empty<byte>();
            byte[] Full(int n) { var b = new byte[n]; s.ReadExactly(b); return b; }
            void Reply(int code, byte[] body) { int n = body.Length + 3; s.Write(new[] { (byte)code, (byte)(n >> 8), (byte)n }); s.Write(body); }
            try
            {
                while (true)
                {
                    byte[] h = Full(3), p = Full((h[1] << 8 | h[2]) - 3);
                    if (h[0] == 0x80) { Reply(0xA0, new byte[] { 0x10, 0, 4, 0, 0xCB, 0, 0, 0, 7 }); continue; }
                    string name = p.Length > 8 ? Encoding.BigEndianUnicode.GetString(p, 8, (p[6] << 8 | p[7]) - 3) : "";
                    if (p.Length > 5)
                    {
                        string t = name.Contains("SIM1") ? null : name.Contains("cch") ? calls : book;
                        if (t == null) { Reply(0xC4, Array.Empty<byte>()); continue; }
                        rest = Encoding.UTF8.GetBytes(t);
                    }
                    byte[] part = rest.Take(40000).ToArray(); rest = rest.Skip(40000).ToArray();
                    Reply(rest.Length > 0 ? 0x90 : 0xA0, new[] { (byte)(rest.Length > 0 ? 0x48 : 0x49), (byte)((part.Length + 3) >> 8), (byte)(part.Length + 3) }.Concat(part).ToArray());
                }
            }
            catch (Exception e) when (e is IOException or EndOfStreamException) { }
        });
        return new Obex(new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp), srv.LocalEndpoint);
    }
}
