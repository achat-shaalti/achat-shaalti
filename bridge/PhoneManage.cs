using System.Text.Json;

namespace OtzariaBridge;

/// <summary>
/// ניהול הטלפון ל"אברך" (1.0.21): שחרור הטלפון לתוכנה אחרת, ובדיקת כל חיבור בנפרד.
/// הדלקת Bluetooth, חיפוש, צימוד והסרה: הנתיבים הקיימים של "הגדרות מערכת" (/sys/radios/*, /sys/bluetooth/*).
/// </summary>
public static class PhoneManage
{
    public static void Register()
    {
        Server.Route("/phone/line/release", async _ => { NotLocked(); await PhoneLineApi.Release(); return new { released = true }; });
        Server.Route("/phone/check", Check);
    }
    private static void NotLocked() { if (Kiosk.IsActive) throw new BridgeException("locked", "המחשב נעול. הפעולה אינה זמינה בזמן נעילה", 423); }

    /// <summary>
    /// מצב כל חיבור, בלי לשנות דבר: calls, contacts, sound. בכל אחד state (ok / off / missing / unknown) ו-need: קוד של מה שחסר.
    /// אנשי קשר: הטלפון מוסר את התשובה רק בקריאה אמיתית, ולכן מוצג מה קרה בקריאה האחרונה.
    /// </summary>
    private static async Task<object> Check(JsonElement b)
    {
        var devices = await PhoneBookApi.Paired();
        string id = b.Str("id", "") ?? ""; var d = devices.FirstOrDefault(x => x.Id == id) ?? (devices.Count == 1 ? devices[0] : null);
        string missing = PhoneLineApi.MissingNow(); var c = PhoneLine.State();
        string need = devices.Count == 0 ? "not_paired" : d == null ? "choose" : !d.Connected && !c.Connected ? "phone_far" : "";
        var last = PhoneBookApi.Last;
        return new
        {
            phone = d?.Name ?? "", paired = devices.Count > 0, connected = d?.Connected == true || c.Connected, need,
            calls = new { state = missing.Length > 0 ? "missing" : c.Connected ? "ok" : "off", need = missing.Length > 0 ? missing : PhoneLineApi.Released ? "released" : c.Connected ? "" : "connect" },
            contacts = new { state = last == "" ? "unknown" : last == "ok" ? "ok" : "off", need = last == "ok" ? "" : last },
            // ערוץ הקול נפתח רק בזמן שיחה שהקול שלה במחשב
            sound = new { state = c.Call.Length == 0 ? "unknown" : c.OnPc ? "ok" : "off", need = c.Call.Length == 0 ? "in_call" : c.OnPc ? "" : "on_phone" },
        };
    }
}
