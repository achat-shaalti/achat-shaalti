using System.Text.Json;
using OtzariaBridge;
using Xunit;

public class PhoneAutoTests
{
    private static JsonElement J(string s) => JsonDocument.Parse(s).RootElement;

    [Fact]
    public void Windows_DropsBadRanges()
    {
        var l = PhoneAuto.Windows(J("{\"windows\":[[100,200],[200,100],[0,99999],[\"a\",5],[300,360]]}"));
        Assert.Equal(new (long, long)[] { (100, 200), (300, 360) }, l);
        Assert.Empty(PhoneAuto.Windows(J("{}")));
    }

    [Fact]
    public void InWindow_StartInclusive_EndExclusive()
    {
        var w = new[] { "100-200", "junk" };
        Assert.True(PhoneAuto.InWindow(w, DateTime.UnixEpoch.AddMinutes(100)));
        Assert.True(PhoneAuto.InWindow(w, DateTime.UnixEpoch.AddMinutes(199)));
        Assert.False(PhoneAuto.InWindow(w, DateTime.UnixEpoch.AddMinutes(200)));
        Assert.False(PhoneAuto.InWindow(Array.Empty<string>(), DateTime.UtcNow));
    }

    [Fact]
    public void Beep_IsValidWav()
    {
        byte[] b = PhoneAuto.Beep();
        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(b, 0, 4));
        Assert.Equal(b.Length - 44, BitConverter.ToInt32(b, 40));
        Assert.Contains(b.Skip(44), x => x != 0);
    }

    [Theory]
    [InlineData("", 0, 99)]
    [InlineData("bytes=10-", 10, 99)]
    [InlineData("bytes=10-19", 10, 19)]
    [InlineData("bytes=-5", 95, 99)]
    [InlineData("bytes=50-500", 50, 99)]
    [InlineData("bytes=200-", 0, 99)]
    [InlineData("junk", 0, 99)]
    public void Range_Parses(string h, long f, long t) => Assert.Equal((f, t), RecShare.Range(h, 100));
}
