using OtzariaBridge;
using Xunit;

namespace OtzariaBridge.Tests;

public class PhoneLineTests
{
    [Theory]
    [InlineData("Talking", false, false, true, true)]
    [InlineData("Dialing", false, false, true, true)]
    [InlineData("Incoming", false, false, true, false)]
    [InlineData("Talking", true, false, true, false)]
    [InlineData("Talking", false, true, true, false)]
    [InlineData("Talking", false, false, false, false)]
    public void Sound_stays_on_the_phone_for_its_own_calls(string status, bool own, bool done, bool stay, bool want) => Assert.Equal(want, PhoneLine.KeepOnPhone(status, own, done, stay));

    [Theory]
    [InlineData(19045, 1, true, false, "windows")]
    [InlineData(26100, 10250, true, true, "windows_bug")]
    [InlineData(26100, 10253, true, true, "")]
    [InlineData(26200, 100, false, false, "devmode")]
    [InlineData(22631, 10250, true, false, "setup")]
    [InlineData(22631, 1, false, true, "")]
    public void Says_what_is_missing(int build, int ubr, bool dev, bool installed, string want) => Assert.Equal(want, PhoneLineApi.Missing(build, ubr, dev, installed));

    [Fact]
    public void Follows_a_call_from_dialing_to_the_end()
    {
        PhoneLine.Handle("{\"event\":\"connected\",\"network\":\"\"}");
        PhoneLine.Handle("{\"event\":\"call\",\"id\":\"1\",\"status\":\"Dialing\",\"number\":\"021234567\",\"direction\":\"Outgoing\",\"audio\":\"RemoteDevice\",\"muted\":\"False\"}");
        Assert.Equal(("Dialing", "021234567", false), (PhoneLine.State().Call, PhoneLine.State().Number, PhoneLine.State().OnPc));
        PhoneLine.Handle("{\"event\":\"call\",\"id\":\"1\",\"status\":\"Talking\",\"number\":\"\",\"audio\":\"LocalDevice\",\"muted\":\"True\"}");
        var s = PhoneLine.State();
        Assert.True(s.Connected && s.OnPc && s.Muted); Assert.Equal("021234567", s.Number);
        PhoneLine.Handle("not json");
        PhoneLine.Handle("{\"event\":\"call\",\"status\":\"Ended\"}");
        Assert.Equal("", PhoneLine.State().Call); Assert.True(PhoneLine.State().Connected);
        PhoneLine.Handle("{\"event\":\"link\",\"state\":\"lost\"}");
        Assert.False(PhoneLine.State().Connected);
    }

    [Fact]
    public void Shares_only_a_recording_and_only_for_a_while()
    {
        string d = Directory.CreateTempSubdirectory().FullName, ok = Path.Combine(d, "a.wav"), txt = Path.Combine(d, "a.txt"), sub = Path.Combine(d, "x", "b.wav");
        Directory.CreateDirectory(Path.Combine(d, "x")); foreach (string f in new[] { ok, txt, sub }) File.WriteAllText(f, "x");
        var now = DateTime.UtcNow; string k = RecShare.Open(ok, d, now);
        Assert.Equal(64, k.Length); Assert.Equal(ok, RecShare.Find(k, now)); Assert.Null(RecShare.Find(k, now.AddMinutes(11))); Assert.Null(RecShare.Find("", now));
        foreach (string bad in new[] { txt, sub, Path.Combine(d, "x", "..", "..", "c.wav") }) Assert.Throws<BridgeException>(() => RecShare.Open(bad, d, now));
        Assert.Throws<BridgeException>(() => RecShare.Open(Path.Combine(d, "none.wav"), d, now));
    }
}
