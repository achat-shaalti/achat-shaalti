using System.Text.Json;
using OtzariaBridge;
using Xunit;

namespace OtzariaBridge.Tests;

/// <summary>1.0.22: המתנה עם קול, חלונית השיחה החדשה, הערות ותזכורות</summary>
public class Bridge1022Tests
{
    private static JsonElement J(string s) => JsonDocument.Parse(s).RootElement;

    [Fact]
    public void Hold_music_is_a_clean_wav()
    {
        byte[] b = HoldSound.Melody(); var w = CallAudio.ParseWav(b);
        Assert.Equal((Recorder.Rate, 1), (w.Rate, w.Channels));
        Assert.InRange(w.Bytes / 2.0 / w.Rate, 15, 60);
        int peak = 0; for (int i = w.From; i < w.From + w.Bytes; i += 2) peak = Math.Max(peak, Math.Abs((int)BitConverter.ToInt16(b, i)));
        Assert.InRange(peak, 3000, 28000); // נשמע, ובלי עיוות
        Assert.InRange(Math.Abs((int)BitConverter.ToInt16(b, w.From + w.Bytes - 2)), 0, 200); // בלי נקישה כשחוזרים להתחלה
        Assert.Equal("music", HoldSound.Clean("../x")); Assert.Equal("learn", HoldSound.Clean("learn"));
    }

    [Fact]
    public void Reminder_waits_for_the_end_of_the_seder()
    {
        long[][] q = { new long[] { 100, 200 }, new long[] { 200, 260 }, new long[] { 400, 500 } };
        Assert.Equal((260L, true), PhoneInbox.When(q, 150)); // סדרים צמודים
        Assert.Equal((360L, false), PhoneInbox.When(q, 300));
        Assert.Equal((61L, false), PhoneInbox.When(Array.Empty<long[]>(), 1));
    }

    [Fact]
    public void Names_carry_context_and_the_old_shape_still_works()
    {
        var d = PhoneWatch.Names(J("{\"list\":[[\"משה\",\"+972501234567\"],[\"דוד\",\"0521111111\",\"חברותא\",\"עצרנו בדף ב\"],[\"x\",\"1\"],[\"y\",5]]}"));
        Assert.Equal(2, d.Count); Assert.Equal("משה", d["0501234567"].Name); Assert.Equal("", d["0501234567"].Sub);
        Assert.Equal("עצרנו בדף ב", d["0521111111"].Note);
        Assert.Equal("יל", CallForm.Initials("יעקב לוי הכהן")); Assert.Equal("", CallForm.Initials("0501234567")); Assert.Equal("", CallForm.Initials(null));
    }

    [Fact]
    public void Downloads_stay_on_the_closed_list_and_never_overwrite()
    {
        foreach (var f in WebAsset.Fixed.Values) Assert.True(WebAsset.AllowedHost(new Uri(f.Url)), f.Url);
        Assert.False(WebAsset.AllowedHost(new Uri("http://github.com/x"))); Assert.False(WebAsset.AllowedHost(new Uri("https://evilgithub.com/x")));
        Assert.False(WebAsset.AllowedHost(new Uri("https://github.com.evil.net/x"))); Assert.False(WebAsset.AllowedHost(null));
        string d = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()); Directory.CreateDirectory(d);
        try { File.WriteAllText(Path.Combine(d, "a.exe"), "x"); Assert.Equal("a (2).exe", Path.GetFileName(WebAsset.FreeName(d, "a.exe"))); Assert.Equal("b.exe", Path.GetFileName(WebAsset.FreeName(d, "b.exe"))); } finally { Directory.Delete(d, true); }
    }

    [Fact]
    public void Direct_downloads_build_the_address_themselves()
    {
        Assert.Equal("https://otzaria.org/api/plugins/6b2a1d67e9e3c241d56ad703/download", WebAsset.Direct("store:6b2a1d67e9e3c241d56ad703", "a/b")?.Url);
        Assert.EndsWith("/kollel-v0.27.0/kollel-0.27.0.otzplugin", WebAsset.Direct("avrech-gh:kollel-v0.27.0/kollel-0.27.0.otzplugin", null)?.Url);
        foreach (string s in new[] { "store:../../x", "store:6b2a1d67e9e3c241d56ad703/../x", "avrech-gh:kollel-latest/../../evil.exe", "avrech-gh:x/kollel.html", "https://x.y/z", "" }) Assert.Null(WebAsset.Direct(s, "x"));
    }

    [Fact]
    public void Questions_come_only_when_due()
    {
        var s = AskPopup.Parse(J("{\"on\":true,\"every\":1,\"windows\":[[100,200],[300,200]],\"list\":[{\"id\":\"q1\",\"t\":\"שאלה\"},{\"id\":\"../x\",\"t\":\"a\"},{\"id\":\"q2\",\"t\":\"\"}]}"));
        Assert.Equal(5, s.Every); Assert.Single(s.Windows); Assert.Single(s.List);
        s.Last = 120; Assert.False(AskPopup.Due(s, 124)); Assert.True(AskPopup.Due(s, 125)); Assert.False(AskPopup.Due(s, 250));
        s.On = false; Assert.False(AskPopup.Due(s, 150)); Assert.False(AskPopup.Parse(J("{}")).On);
    }

    /// <summary>מצייר את כל המצבים. כש-POPUP_SHOTS מוגדר, נשמרות תמונות לבדיקת העיצוב</summary>
    [Fact]
    public void Popup_draws_every_state_inside_its_borders()
    {
        Exception bad = null; string dir = Environment.GetEnvironmentVariable("POPUP_SHOTS");
        var t = new Thread(() =>
        {
            try
            {
                PhoneLine.Snapshot S(string call, bool pc = true, bool muted = false) => new(true, "Nokia", call, "0501234567", "Incoming", 760, muted, pc);
                var states = new (string Name, PhoneLine.Snapshot C, string Hold, bool Auto)[] { ("incoming", S("Incoming"), "", false), ("talking", S("Talking"), "", false), ("muted", S("Talking", false, true), "", false), ("hold", S("Talking"), "learn", false), ("held", S("Held"), "", false), ("dialing", S("Dialing"), "", false), ("auto", S("Talking"), "", true) };
                using (var a = new AskForm("האם מה שאני עושה עכשיו הוא רצון ה׳?", null))
                {
                    var bs = a.Controls.OfType<System.Windows.Forms.Button>().ToList(); Assert.Equal(5, bs.Count);
                    foreach (System.Windows.Forms.Control c in a.Controls) Assert.True(a.ClientRectangle.Contains(c.Bounds), c.Text + " " + c.Bounds + " " + a.ClientSize);
                    if (!string.IsNullOrEmpty(dir)) { Directory.CreateDirectory(dir); a.Show(); System.Windows.Forms.Application.DoEvents(); using var b = new System.Drawing.Bitmap(a.Width, a.Height); a.DrawToBitmap(b, new System.Drawing.Rectangle(0, 0, a.Width, a.Height)); b.Save(Path.Combine(dir, "ask.png")); }
                }
                foreach (var s in states)
                {
                    using var f = new CallForm(); f.CreateControl(); _ = f.Handle;
                    f.Draw(s.C, "יעקב לוי", "חברותא, סדר ב׳", "עצרנו בדף כ״ג ע״ב, להביא את הרשימה", s.Auto, s.Hold, true);
                    foreach (System.Windows.Forms.Control c in f.Controls) if (c.Width > 0 && c is CallForm.Round) Assert.True(f.ClientRectangle.Contains(c.Bounds), s.Name + " " + c.Text + " " + c.Bounds + " " + f.ClientSize);
                    var note = f.Controls.OfType<System.Windows.Forms.TextBox>().Single(); if (s.Name == "talking") { Assert.True(note.Top > 60); foreach (var q in f.Controls.OfType<CallForm.Round>()) Assert.False(q.Bounds.IntersectsWith(note.Bounds)); }
                    var r = f.Controls.OfType<CallForm.Round>().ToList(); Assert.NotEmpty(r);
                    for (int i = 0; i < r.Count; i++) for (int j = i + 1; j < r.Count; j++) Assert.False(r[i].Bounds.IntersectsWith(r[j].Bounds), s.Name + ": " + r[i].Text + "/" + r[j].Text);
                    if (string.IsNullOrEmpty(dir)) continue;
                    Directory.CreateDirectory(dir); f.Location = new System.Drawing.Point(20, 20); f.Show(); System.Windows.Forms.Application.DoEvents(); Thread.Sleep(150); System.Windows.Forms.Application.DoEvents();
                    using var b = new System.Drawing.Bitmap(f.Width, f.Height); f.DrawToBitmap(b, new System.Drawing.Rectangle(0, 0, f.Width, f.Height)); b.Save(Path.Combine(dir, s.Name + ".png"));
                }
            }
            catch (Exception ex) { bad = ex; }
        });
        t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join(); if (bad != null) throw new Exception(bad.Message, bad);
    }
}
