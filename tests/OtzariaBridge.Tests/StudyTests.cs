using OtzariaBridge;
using Xunit;

namespace OtzariaBridge.Tests;

public class StudyTests
{
    [Theory]
    [InlineData("2026-12-25 11:59", false)] // יום שישי לפני הצהריים
    [InlineData("2026-12-25 12:00", true)]
    [InlineData("2026-12-26 10:00", true)]  // שבת
    [InlineData("2026-12-26 20:59", true)]
    [InlineData("2026-12-26 21:00", false)] // מוצאי שבת
    [InlineData("2026-12-28 10:00", false)]
    [InlineData("2027-04-21 13:00", true)]  // ערב פסח תשפ"ז (שנה מעוברת)
    [InlineData("2027-04-22 10:00", true)]  // ט"ו בניסן
    [InlineData("2027-04-26 10:00", false)] // חול המועד
    [InlineData("2027-04-28 10:00", true)]  // שביעי של פסח
    [InlineData("2027-06-11 10:00", true)]  // שבועות
    [InlineData("2027-10-02 10:00", true)]  // ראש השנה תשפ"ח
    [InlineData("2027-10-03 10:00", true)]
    [InlineData("2027-10-11 10:00", true)]  // יום כיפור
    [InlineData("2028-04-11 10:00", true)]  // פסח תשפ"ח (שנה פשוטה)
    public void Quiet_on_shabbat_and_yom_tov(string when, bool quiet) =>
        Assert.Equal(quiet, StudyApi.Quiet(DateTime.Parse(when, System.Globalization.CultureInfo.InvariantCulture), false));

    [Fact]
    public void Diaspora_second_day()
    {
        var d = new DateTime(2027, 4, 23, 10, 0, 0); // ט"ז בניסן, יום שישי
        Assert.False(StudyApi.Quiet(d, false));
        Assert.True(StudyApi.Quiet(d, true));
    }

    [Fact]
    public void Manual_release_pauses_until_next_4am()
    {
        Assert.Equal(new DateTime(2026, 12, 28, 4, 0, 0), StudyApi.SkipEnd(new DateTime(2026, 12, 27, 16, 0, 0)));
        Assert.Equal(new DateTime(2026, 12, 27, 4, 0, 0), StudyApi.SkipEnd(new DateTime(2026, 12, 27, 1, 0, 0)));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(15, 15)]
    [InlineData(9999, 60)]
    public void Lock_is_always_time_limited(long asked, int got) => Assert.Equal(got, StudyApi.ClampMinutes(asked));

    [Fact]
    public void Bell_is_valid_wav()
    {
        byte[] w = Bell.Wave(2);
        Assert.Equal(44 + 2 * 22050 * 2, w.Length);
        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(w, 0, 4));
        Assert.Contains(w.Skip(44), x => x != 0);
    }
}
