using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OtzariaBridge;

/// <summary>
/// מה שנרשם בחלונית השיחה בלי "אברך" (1.0.22): הערה על השיחה, בקשה לחזור למישהו אחרי הסדר, והקלטה. "אברך" אוסף משם כשהוא נפתח.
/// מוצפן בחשבון המשתמש (DPAPI), כי יש בזה מספרי טלפון ותוכן של שיחות.
/// </summary>
public static class PhoneInbox
{
    public const int Max = 200;
    public sealed class Item
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        /// <summary>note / later / rec</summary>
        [JsonPropertyName("type")] public string Type { get; set; } = "";
        [JsonPropertyName("number")] public string Number { get; set; } = "";
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("text")] public string Text { get; set; } = "";
        [JsonPropertyName("time")] public string Time { get; set; } = "";
        [JsonPropertyName("file")] public string File { get; set; } = "";
        [JsonPropertyName("sec")] public int Sec { get; set; }
        /// <summary>דקה מ-1970 שבה להזכיר. 0 = כבר הוזכר</summary>
        [JsonPropertyName("at")] public long At { get; set; }
    }
    private static readonly object Gate = new();
    private static List<Item> _l;
    private static string FileName => Path.Combine(Config.Dir, "phone-inbox.dat");

    public static void Register()
    {
        Server.Route("/phone/inbox", _ => { NotLocked(); lock (Gate) return new { items = Load().ToArray() }; });
        Server.Route("/phone/inbox/done", b => { NotLocked(); var ids = b.StrArray("ids").ToHashSet(); lock (Gate) { Load().RemoveAll(x => ids.Contains(x.Id)); Save(); return new { left = _l.Count }; } });
    }
    private static void NotLocked() { if (Kiosk.IsActive) throw new BridgeException("locked", "המחשב נעול. הפעולה אינה זמינה בזמן נעילה", 423); }

    private static List<Item> Load()
    {
        if (_l != null) return _l;
        try { if (File.Exists(FileName)) return _l = JsonSerializer.Deserialize<List<Item>>(ProtectedData.Unprotect(File.ReadAllBytes(FileName), null, DataProtectionScope.CurrentUser)) ?? new(); }
        catch (Exception ex) when (ex is IOException or CryptographicException or JsonException or UnauthorizedAccessException) { Config.Log("phone inbox: " + ex.GetType().Name); }
        return _l = new();
    }
    private static void Save()
    {
        try { File.WriteAllBytes(FileName + ".tmp", ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(_l), null, DataProtectionScope.CurrentUser)); File.Move(FileName + ".tmp", FileName, true); }
        catch (Exception ex) when (ex is IOException or CryptographicException or UnauthorizedAccessException) { Config.Log("phone inbox: " + ex.GetType().Name); }
    }

    public static void Add(string type, string number, string name, string text = "", long at = 0, string file = "", int sec = 0)
    {
        text = new string((text ?? "").Where(c => !char.IsControl(c)).Take(600).ToArray()).Trim(); if (type == "note" && text.Length == 0) return;
        lock (Gate)
        {
            Load().Add(new Item { Id = Guid.NewGuid().ToString("N")[..12], Type = type, Number = number ?? "", Name = name ?? "", Text = text, At = at, File = file, Sec = sec, Time = DateTime.Now.ToString("yyyy-MM-dd'T'HH:mm") });
            if (_l.Count > Max) _l.RemoveRange(0, _l.Count - Max);
            Save();
        }
    }

    /// <summary>מתי להזכיר: בסוף חלון הלימוד שפועל עכשיו (כולל חלון שצמוד אליו), ואם אין כזה — בעוד שעה</summary>
    public static (long At, bool Seder) When(long[][] quiet, long now)
    {
        long end = now; bool more = true;
        while (more) { more = false; foreach (var w in quiet) if (end >= w[0] && end < w[1]) { end = w[1]; more = true; } }
        return end > now ? (end, true) : (now + 60, false);
    }

    /// <summary>תזכורות שהגיע זמנן. כל אחת מוצגת פעם אחת, ונשארת ברשימה עד ש"אברך" אוסף אותה</summary>
    public static void Remind(long now)
    {
        List<string> who = new();
        lock (Gate)
        {
            foreach (var x in Load().Where(x => x.Type == "later" && x.At > 0 && x.At <= now)) { x.At = 0; who.Add(x.Name.Length > 0 ? x.Name : x.Number); }
            if (who.Count > 0) Save();
        }
        if (who.Count > 0) Tray.Notify(Program.AppName, Lang.T("לחזור אל: ", "Call back: ") + string.Join(", ", who.Where(w => w.Length > 0).Distinct()), ToolTipIcon.Info);
    }
}
