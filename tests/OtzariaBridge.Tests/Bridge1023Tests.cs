using OtzariaBridge;
using Xunit;

namespace OtzariaBridge.Tests;

/// <summary>1.0.23: מתי ומה מציגה החלונית של שיתוף החידושים</summary>
public class Bridge1023Tests
{
    [Fact]
    public void Popup_waits_for_the_seder_and_shows_the_last_message()
    {
        var s = new ShareState { On = true, Friends = { new ShareFriend { Id = "a", Name = "ראובן" }, new ShareFriend { Id = "b", Name = "חסום", Blocked = true } } }; ShareMsg M(string p, string t) => new() { Id = t, Peer = p, Text = t };
        Assert.Null(ShareApi.Next(s, false)); s.Msgs.AddRange(new[] { M("a", "1"), M("a", "2"), M("b", "3") }); var n = ShareApi.Next(s, false); Assert.Equal(("2", "ראובן", 1), (n!.Value.M.Text, n.Value.Who, n.Value.More));
        Assert.Null(ShareApi.Next(s, true)); s.InSeder = true; Assert.NotNull(ShareApi.Next(s, true)); s.Popup = false; Assert.Null(ShareApi.Next(s, false)); s.Popup = true; foreach (var m in s.Msgs) m.Shown = true; Assert.Null(ShareApi.Next(s, false));
    }

    [Fact]
    public void Popup_line_is_short_and_names_the_size()
    {
        Assert.EndsWith("…", ShareForm.Line(new ShareMsg { Text = new string('א', 500) })); Assert.Equal("שורה", ShareForm.Line(new ShareMsg { Text = "שורה\nעוד" })); Assert.Contains("2 MB", ShareForm.Line(new ShareMsg { Kind = "file", File = new ShareFile { Name = "a.pdf", Size = 2 << 20 } })); Assert.Equal("1 KB", ShareForm.Size(5));
    }
}
