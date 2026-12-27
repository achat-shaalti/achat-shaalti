using OtzariaBridge;
using Xunit;

namespace OtzariaBridge.Tests;

public class AppsApiTests
{
    [Fact]
    public void Picks_the_hebrew_kolscribe()
    {
        var l = new[] { ("KolScribe English", @"C:\a\KolScribeEnglish.exe"), ("KolScribe", @"C:\a\KolScribe.exe"), ("Word", @"C:\w.exe") };
        Assert.Equal(@"C:\a\KolScribe.exe", AppsApi.Pick(l, new[] { "KolScribe" }));
        Assert.Null(AppsApi.Pick(l, new[] { "MapsOffline" }));
    }

    [Fact]
    public void Map_link_is_always_a_geo_search()
    {
        Assert.Equal("geo:0,0?q=" + Uri.EscapeDataString("רבי עקיבא 12, בני ברק"), AppsApi.MapUri(" רבי עקיבא 12, בני ברק\n"));
        Assert.StartsWith("geo:0,0?q=file%3A", AppsApi.MapUri("file:///c:/x.exe"));
        Assert.Null(AppsApi.MapUri("")); Assert.Null(AppsApi.MapUri(new string('א', 201)));
    }

    [Fact]
    public void Cuts_a_part_in_the_quiet_moment()
    {
        int r = Recorder.Rate; var pcm = new byte[r * 10 * 2];
        for (int i = 0; i < r * 10; i++) { short v = i >= r * 8 && i < r * 8 + r / 2 ? (short)0 : (short)8000; pcm[i * 2] = (byte)v; pcm[i * 2 + 1] = (byte)(v >> 8); }
        var (cut, peak) = RecParts.Cut(pcm);
        Assert.InRange(cut, r * 8, r * 8 + r / 2); Assert.True(peak > 0.2);
    }

    [Fact]
    public void Reads_diburit_contacts_without_the_call_log()
    {
        var l = PhoneBookApi.DiburitContacts("{\"general\":[{\"name\":\"דוד\",\"number\":\"0501111111\"}],\"phones\":{\"AA\":{\"name\":\"טלפון\",\"phone\":[{\"name\":\"משה\",\"number\":\"02\"}],\"calls\":[{\"name\":\"לא\",\"number\":\"03\"}]}}}");
        Assert.Equal(new[] { ("דוד", "0501111111"), ("משה", "02") }, l);
    }
}
