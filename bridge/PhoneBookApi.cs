using System.Net.Sockets;
using System.Text.Json;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;

namespace OtzariaBridge;

/// <summary>
/// אנשי קשר ושיחות אחרונות מהטלפון, לתוסף "אברך": בחירת חברותא, חיוג לפי שם, ומי התקשר בזמן הסדר.
/// קריאה בלבד. האישור ניתן פעם אחת בחלון של הגשר. הגשר אינו שומר את הנתונים ואינו רושם אותם ביומן.
/// </summary>
public static class PhoneBookApi
{
    private const string KAllowed = "phonebook.allowed";
    private static readonly SemaphoreSlim One = new(1, 1);
    private static DateTime _nextDialogAt = DateTime.MinValue;

    public static void Register()
    {
        Server.Route("/phone/devices", async _ => new { devices = await Devices() });
        Server.Route("/phone/contacts", b => Read(b, false));
        Server.Route("/phone/contacts/diburit", _ => FromDiburit());
        Server.Route("/phone/calls", b => Read(b, true));
    }

    public sealed record Phone(string Id, string BtId, string Name, bool Connected);
    /// <summary>מה קרה בקריאה האחרונה של אנשי הקשר או השיחות: ok, קוד שגיאה, או ריק</summary>
    internal static string Last { get; private set; } = "";
    private static async Task<List<object>> Devices() { string line = Config.Get("phoneline.id", ""); return (await Paired()).Select(p => (object)new { id = p.Id, btId = p.BtId, name = p.Name, connected = p.Connected, line = line.Contains(p.Id, StringComparison.OrdinalIgnoreCase) }).ToList(); }
    internal static async Task<List<Phone>> Paired()
    {
        var l = new List<Phone>();
        DeviceInformationCollection found;
        try { found = await DeviceInformation.FindAllAsync(BluetoothDevice.GetDeviceSelectorFromPairingState(true)); }
        catch (Exception ex) { Config.Log("phonebook devices: " + ex.GetType().Name); throw new BridgeException("no_bluetooth", "אין במחשב Bluetooth פעיל", 409); }
        foreach (var d in found)
        {
            try
            {
                using var bt = await BluetoothDevice.FromIdAsync(d.Id);
                if (bt == null || bt.ClassOfDevice.MajorClass != BluetoothMajorClass.Phone) continue;
                l.Add(new(bt.BluetoothAddress.ToString("X12"), d.Id, bt.Name, bt.ConnectionStatus == BluetoothConnectionStatus.Connected));
            }
            catch (Exception ex) { Config.Log("phonebook device: " + ex.GetType().Name); }
        }
        return l;
    }

    private static async Task<object> Read(JsonElement b, bool calls)
    {
        if (Kiosk.IsActive) throw new BridgeException("locked", "המחשב נעול על אוצריא. הפעולה אינה זמינה בזמן נעילה", 423);
        string id = b.Req("id");
        if (id.Length != 12 || !ulong.TryParse(id, System.Globalization.NumberStyles.HexNumber, null, out ulong addr)) throw BridgeException.BadRequest("מזהה הטלפון אינו תקין");
        if (!await One.WaitAsync(0)) throw new BridgeException("busy", "כבר מתבצע סנכרון עם הטלפון", 409);
        try
        {
            await Allow();
            // רק טלפון שכבר מצומד למחשב הזה
            if (!(await Paired()).Any(d => d.Id == id)) throw new BridgeException("not_paired", "הטלפון אינו מצומד למחשב", 409);
            byte[] raw = await Task.Run(() => { using var o = Obex.Open(addr); return calls ? o.ReadCalls() : o.ReadContacts(); });
            var cards = VCard.Read(raw); Last = "ok";
            if (calls) return new { calls = cards.Where(c => c.Numbers.Count > 0 || c.Name.Length > 0).Take(500).Select(c => new { name = c.Name, number = c.Numbers.FirstOrDefault() ?? "", kind = c.Kind, time = c.Time }).ToList() };
            return new { contacts = cards.Where(c => c.Numbers.Count > 0).Take(20000).Select(c => new { name = c.Name, numbers = c.Numbers }).ToList() };
        }
        catch (BridgeException) { throw; }
        catch (ObexException ex)
        {
            Config.Log("phonebook: " + ex.Message);
            Last = "phone_refused"; throw new BridgeException("phone_refused", "הטלפון לא אישר את העברת הנתונים. מאשרים בטלפון, או מפעילים בהגדרות ה־Bluetooth שלו את ״אישור העברת נתונים״ למחשב הזה, ומנסים שוב", 409);
        }
        catch (SocketException ex)
        {
            Config.Log("phonebook: socket " + ex.SocketErrorCode);
            Last = "phone_far"; throw new BridgeException("phone_far", "אין חיבור לטלפון. בודקים שה־Bluetooth פועל בטלפון, ושהוא קרוב למחשב", 409);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException)
        {
            Config.Log("phonebook: " + ex.GetType().Name);
            Last = "phone_cut"; throw new BridgeException("phone_cut", "החיבור לטלפון נקטע באמצע. מנסים שוב", 409);
        }
        finally { One.Release(); }
    }

    /// <summary>אנשי הקשר שכבר נמצאים בתוכנה "דיבורית" במחשב הזה, בלי לקרוא שוב מהטלפון</summary>
    private static async Task<object> FromDiburit()
    {
        if (Kiosk.IsActive) throw new BridgeException("locked", "המחשב נעול על אוצריא. הפעולה אינה זמינה בזמן נעילה", 423);
        string f = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KosherDialer", "contacts.json");
        if (!File.Exists(f)) throw new BridgeException("no_diburit", "לא נמצאו במחשב אנשי קשר של ״דיבורית״", 409);
        await Allow();
        try { return new { contacts = DiburitContacts(await File.ReadAllTextAsync(f)).Select(c => new { name = c.Name, numbers = new[] { c.Number } }).ToList() }; }
        catch (Exception ex) when (ex is JsonException or IOException) { Config.Log("phonebook diburit: " + ex.GetType().Name); throw new BridgeException("no_diburit", "לא ניתן לקרוא את אנשי הקשר של ״דיבורית״", 409); }
    }

    /// <summary>כל רשומה שיש בה name ו-number, בכל עומק, חוץ מיומן השיחות</summary>
    public static List<(string Name, string Number)> DiburitContacts(string json)
    {
        var o = new List<(string, string)>();
        void Walk(JsonElement e)
        {
            if (e.ValueKind == JsonValueKind.Array) { foreach (var x in e.EnumerateArray()) Walk(x); return; }
            if (e.ValueKind != JsonValueKind.Object) return;
            if (e.TryGetProperty("number", out var n) && n.ValueKind == JsonValueKind.String && e.TryGetProperty("name", out var m) && m.ValueKind == JsonValueKind.String)
            {
                if (o.Count < 20000 && n.GetString().Trim().Length > 0 && m.GetString().Trim().Length > 0) o.Add((m.GetString().Trim(), n.GetString().Trim()));
                return;
            }
            foreach (var p in e.EnumerateObject()) if (p.Name != "calls") Walk(p.Value);
        }
        using var d = JsonDocument.Parse(json);
        Walk(d.RootElement);
        return o.Distinct().ToList();
    }

    private static async Task Allow()
    {
        if (Config.Get(KAllowed, false)) return;
        if (DateTime.UtcNow < _nextDialogAt) throw new BridgeException("too_many", "בקשות תכופות מדי. נסו שוב בעוד רגע", 429);
        _nextDialogAt = DateTime.UtcNow.AddSeconds(10);
        bool ok = await PairDialog.AskAsync("אברך", false,
            Lang.T("גישה לאנשי הקשר בטלפון", "Access to the phone's contacts"),
            Lang.T("התוסף \"אברך\" מבקש לקרוא מהטלפון המצומד את אנשי הקשר ואת השיחות האחרונות, כדי לבחור חברותא ולחייג לפי שם.\n\nהקריאה ב־Bluetooth בלבד. דבר לא משתנה בטלפון, והנתונים נשמרים רק במחשב הזה. ייתכן שגם הטלפון יבקש אישור.",
                   "The \"Avrech\" plugin asks to read contacts and recent calls from the paired phone, to pick a study partner and dial by name.\n\nBluetooth only. Nothing changes on the phone, and the data stays on this computer. The phone may ask for approval too."));
        if (!ok) throw BridgeException.Forbidden("הבקשה נדחתה במחשב");
        Config.Set(KAllowed, true);
        Config.Save();
    }
}
