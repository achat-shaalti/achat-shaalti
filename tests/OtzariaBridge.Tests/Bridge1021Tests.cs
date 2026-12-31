using System.Text.Json;
using OtzariaBridge;
using Xunit;
using E = OtzariaBridge.CallAudio.Endpoint;

namespace OtzariaBridge.Tests;

/// <summary>1.0.21: קול ישיר לטלפון, הודעות לפי סדר, רקע, אבחון והורדה ישירה</summary>
public class Bridge1021Tests
{
    private static JsonElement J(string s) => JsonDocument.Parse(s).RootElement;

    [Fact]
    public void Phone_channel_is_found_by_name_and_never_guessed()
    {
        E spk = new("1", "Speakers (Realtek)"), head = new("2", "Headset (WH-1000 Hands-Free AG Audio)"), ph = new("3", "Headset Earphone (Nokia 225 Hands-Free AG Audio)");
        Assert.Equal("3", CallAudio.PickPhone(new[] { spk, head, ph }, new[] { "1", "2" }, "Nokia 225")?.Id);
        Assert.Equal("3", CallAudio.PickPhone(new[] { spk, head, ph }, new[] { "1", "2" }, "")?.Id); // רק זה שהופיע עם השיחה
        Assert.Null(CallAudio.PickPhone(new[] { spk, head }, new[] { "1", "2" }, "Nokia 225"));      // אוזניות אינן הטלפון
        Assert.Null(CallAudio.PickPhone(new[] { spk }, Array.Empty<string>(), "Nokia 225"));
        Assert.Equal("Nokia 225 Hands-Free AG Audio", CallAudio.Device(ph.Name));
    }

    [Fact]
    public void Reads_the_wav_it_plays()
    {
        byte[] b = PhoneAuto.Beep(); var w = CallAudio.ParseWav(b);
        Assert.Equal((Recorder.Rate, 1, 44, b.Length - 44), w);
        Assert.Throws<InvalidDataException>(() => CallAudio.ParseWav(new byte[60]));
        Assert.Throws<InvalidDataException>(() => CallAudio.ParseWav(b[..20]));
    }

    [Fact]
    public void Each_window_has_its_own_greeting()
    {
        var p = PhoneAuto.Plan(J("{\"windows\":[[10,20]],\"plan\":[[100,200,\"tef\"],[150,300,\"\"],[400,300,\"x\"],[1,99999,\"x\"],[500,600,\"../x\"]]}"));
        Assert.Equal(new[] { "10-20", "100-200-tef", "150-300-", "500-600-" }, p);
        DateTime At(int m) => DateTime.UnixEpoch.AddMinutes(m);
        Assert.Equal("", PhoneAuto.GreetAt(p, At(15))); Assert.Equal("tef", PhoneAuto.GreetAt(p, At(160))); Assert.Equal("", PhoneAuto.GreetAt(p, At(250)));
        Assert.Null(PhoneAuto.GreetAt(p, At(350))); Assert.True(PhoneAuto.InWindow(p, At(160))); Assert.False(PhoneAuto.InWindow(p, At(350)));
        var g = PhoneAuto.Greets(J("{\"greetings\":[{\"id\":\"tef\",\"name\":\"תפילה\",\"text\":\"א\"},{\"id\":\"tef\",\"text\":\"ב\"},{\"id\":\"A/B\",\"text\":\"ג\"}]}"));
        Assert.Equal("tef", Assert.Single(g).Id);
    }

    [Fact]
    public void Background_settings_are_cleaned()
    {
        var s = PhoneWatch.Parse(J("{\"on\":true,\"popup\":\"junk\",\"quiet\":[[5,10],[10,5]],\"loud\":[\"+972501234567\",\"1\"],\"mode\":\"silent\",\"phone\":\"zz\",\"silent\":[[7,9]]}"));
        Assert.True(s.On); Assert.Equal("always", s.Popup); Assert.Single(s.Quiet); Assert.Equal("0501234567", Assert.Single(s.Loud)); Assert.Equal("", s.Phone);
        Assert.True(PhoneWatch.In(s.Silent, DateTime.UnixEpoch.AddMinutes(7))); Assert.False(PhoneWatch.In(s.Silent, DateTime.UnixEpoch.AddMinutes(9)));
        Assert.False(PhoneWatch.Parse(J("{}")).On);
    }

    [Theory]
    [InlineData(@"open C:\Users\someone\a.txt now", "open <path> now")]
    [InlineData("call 0501234567", "call <num>")]
    [InlineData("call +972-50-1234567", "call <num>")]
    [InlineData("/sys/x 5123", "/sys/x 5123")]
    public void Diagnostics_hold_no_personal_details(string s, string want) => Assert.Equal(want, Diag.Clean(s));

    [Fact]
    public void Installed_apps_entry_follows_the_installer() { Assert.EndsWith("_is1", AppEntry.KeyFor(true)); Assert.EndsWith(@"\OtzariaBridge", AppEntry.KeyFor(false)); }

    [Theory]
    [InlineData("phone", "טלפון תורני")]
    [InlineData("chav", "חברותא")]
    [InlineData("lesson", "שיעורים")]
    public void Recording_notice_names_the_right_page(string kind, string page) { Assert.Contains(page, ChavrutaApi.PageOf(kind).He); Assert.DoesNotContain("חברותא", ChavrutaApi.PageOf("").He); }

    [Fact]
    public void Direct_file_only_from_its_own_repo()
    {
        var (repo, name) = WebAsset.Known["achat"];
        var r = J("{\"tag_name\":\"v1.0.21\",\"assets\":[{\"name\":\"OtzariaBridge.exe\",\"browser_download_url\":\"https://github.com/achat-shaalti/achat-shaalti/releases/download/v1.0.21/OtzariaBridge.exe\"},{\"name\":\"OtzariaBridge-Setup-1.0.21.exe\",\"size\":5,\"browser_download_url\":\"https://github.com/achat-shaalti/achat-shaalti/releases/download/v1.0.21/OtzariaBridge-Setup-1.0.21.exe\"}]}");
        Assert.Equal("OtzariaBridge-Setup-1.0.21.exe", WebAsset.Pick(r, repo, name)?.Name);
        Assert.Null(WebAsset.Pick(r, "other/repo", name)); Assert.Null(WebAsset.Pick(J("{}"), repo, name));
    }
}
