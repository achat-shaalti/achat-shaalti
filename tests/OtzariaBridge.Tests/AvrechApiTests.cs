using OtzariaBridge;
using Xunit;

namespace OtzariaBridge.Tests;

public class AvrechApiTests
{
    [Theory]
    [InlineData("open/calendar", "otzaria://open/calendar")]
    [InlineData("open/settings/design", "otzaria://open/settings/design")]
    [InlineData("open/gematria?q=%D7%90", "otzaria://open/gematria?q=%D7%90")]
    [InlineData("open/plugin/x", null)]
    [InlineData("plugin/install?url=http://x", null)]
    [InlineData("open/calendar&x", null)]
    [InlineData("open/calendar\n", null)]
    [InlineData(null, null)]
    public void Opens_only_known_screens(string path, string want) => Assert.Equal(want, AvrechApi.OtzariaUri(path));

    [Fact]
    public void Reads_nearby_prayers_nearest_first()
    {
        var l = AvrechApi.ParseNear("\ufeff{\"data\":[{\"M\":\"7\",\"L\":\"היכל משה - נ.פ\",\"A\":\"רחוב א 1\",\"W\":\"32.09*34.83\",\"T\":\"מנחה\",\"H\":\"16:20\",\"C\":\"אולם\"},{\"M\":\"8\",\"L\":\"קרוב\",\"A\":\"\",\"W\":\"32.0801*34.83\",\"T\":\"ערבית\",\"H\":\"9:5\"},{\"M\":\"9\",\"L\":\"אור חיים\",\"W\":\"32.081*34.83\",\"T\":\"ערבית\",\"H\":\"24:00\"}]}", 32.08, 34.83);
        Assert.Equal(2, l.Count); Assert.Equal("אור חיים", l[0].Name); Assert.Equal("00:00", l[0].Time);
        Assert.Equal("היכל משה", l[1].Name); Assert.InRange(l[1].Km, 1.0, 1.3); Assert.Equal("אולם", l[1].Hall);
        Assert.Empty(AvrechApi.ParseNear("Wrong radius", 32, 34)); Assert.Empty(AvrechApi.ParseNear("{\"data\":[", 32, 34));
    }

    [Fact]
    public void Reads_a_weekly_timetable()
    {
        var (r, m) = AvrechApi.ParseTable("{\"Message\":\"ברוכים הבאים\",\"data\":[{\"T\":\"שחרית\",\"H\":\"7:00\",\"D\":\"ה,א,ב\",\"L\":\"\",\"C\":\"הנץ\"},{\"T\":\"מנחה\",\"H\":\"13:15\",\"D\":\"\"}]}");
        Assert.Equal("ברוכים הבאים", m); var x = Assert.Single(r); Assert.Equal(("שחרית", "07:00", "אבה", "הנץ"), (x.Prayer, x.Time, x.Days, x.Note));
    }

    [Fact]
    public void Profile_commands()
    {
        Assert.Equal("AT+CALM=1", AvrechApi.AtFor("silent")[^1]); Assert.Equal("AT+CVIB=1", AvrechApi.AtFor("vibrate")[0]); Assert.Null(AvrechApi.AtFor("AT+CGMI"));
    }

    [Fact]
    public void Word_button_is_inside_the_bridge()
    {
        using var s = typeof(AvrechApi).Assembly.GetManifestResourceStream("avrech.dotm"); Assert.NotNull(s);
        using var z = new System.IO.Compression.ZipArchive(s); Assert.NotNull(z.GetEntry("word/vbaProject.bin")); Assert.NotNull(z.GetEntry("customUI/customUI14.xml"));
    }
}
