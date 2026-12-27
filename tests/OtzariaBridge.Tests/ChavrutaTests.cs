using System.Text.Json;
using OtzariaBridge;
using Xunit;

namespace OtzariaBridge.Tests;

public class ChavrutaTests
{
    [Theory]
    [InlineData("03-123 4567", "031234567")]
    [InlineData("+972 (3) 1234567", "+97231234567")]
    [InlineData("*21*031234567#", null)] // קוד שירות: הפניית שיחות
    [InlineData("031234567&calc", null)]
    [InlineData("12", null)]
    [InlineData("", null)]
    public void Only_plain_numbers_are_dialed(string s, string want) => Assert.Equal(want, ChavrutaApi.CleanNumber(s));

    [Fact]
    public void Mix_pads_missing_side_and_clips()
    {
        var a = new Queue<short>(new short[] { 30000, 100 }); var b = new Queue<short>(new short[] { 30000 });
        byte[] o = Recorder.Mix(a, b, 3, out double peak);
        Assert.Equal(new short[] { 32767, 100, 0 }, new[] { BitConverter.ToInt16(o, 0), BitConverter.ToInt16(o, 2), BitConverter.ToInt16(o, 4) });
        Assert.True(peak > 0.99);
    }

    [Fact]
    public void Samples_follow_the_clock()
    {
        Assert.Equal(16000 * 8 / 10, Recorder.Due(1, 0, false));
        Assert.Equal(16000, Recorder.Due(1, 0, true));
        Assert.Equal(0, Recorder.Due(1, 20000, true));
    }

    [Fact]
    public void Header_is_a_valid_wav_and_keeps_position()
    {
        using var m = new MemoryStream(); Recorder.WriteHeader(m, 0); Assert.Equal(44, m.Position);
        m.Write(new byte[320]); Recorder.WriteHeader(m, 320); Assert.Equal(364, m.Position);
        byte[] h = m.ToArray(); Assert.Equal(320, BitConverter.ToInt32(h, 40)); Assert.Equal(16000, BitConverter.ToInt32(h, 24));
    }

    [Fact]
    public void Wake_list_skips_past_far_and_shabbat()
    {
        var now = new DateTime(2026, 12, 24, 10, 0, 0); // יום חמישי
        using var d = JsonDocument.Parse("""[{"at":"2026-12-27T09:10:00","text":"b"},{"at":"2026-12-24T09:00:00"},{"at":"2026-12-26T09:00:00"},{"at":"2027-02-01T09:00:00"},{"at":"2026-12-24T20:00:00","text":"a","seconds":500}]""");
        var l = StudyWake.Parse(d.RootElement, now, false);
        Assert.Equal(new[] { "a", "b" }, l.Select(x => x.Text)); Assert.Equal(30, l[0].Seconds);
    }
}
