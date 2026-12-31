using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OtzariaBridge;

/// <summary>
/// יומן אירועים קצר לאבחון (1.0.21): עלייה, סגירה, קריסה, עדכון, החלפת פורט, בקשות איטיות ותקלות בשיחות.
/// התוספים מצליבים אותו עם הניתוקים שראו, ואומרים במילים פשוטות מה קרה. אין בו מספרי טלפון, שמות, תמלולים או נתיבים.
/// </summary>
public static class Diag
{
    public sealed record Ev(string T, string K, string D);
    public const int Max = 300, SlowMs = 4000;
    private static readonly object Gate = new();
    private static readonly ConcurrentDictionary<long, (string Path, long At)> Busy = new();
    private static long _n;
    public static readonly string Boot = Guid.NewGuid().ToString("N")[..12];
    public static readonly DateTime Started = DateTime.UtcNow;
    private static string FilePath => Path.Combine(Config.Dir, "diag.jsonl");
    // בקשות שמחכות לאדם או לטלפון: משך ארוך בהן אינו עומס
    private static readonly HashSet<string> Waits = new(StringComparer.OrdinalIgnoreCase) { "/pair/request", "/study/grant", "/phone/contacts", "/phone/calls", "/phone/line/setup", "/phone/line/connect", "/phone/line/dial", "/phone/auto/test", "/sys/update-local-pick", "/rec/start", "/word/install", "/fs/search" };

    public static void Register() => Server.Route("/diag/events", b => Events(b.Str("since", "") ?? ""));

    /// <summary>עלייה. אם האחרון ביומן אינו סגירה מסודרת, הגשר הקודם נהרג או קרס</summary>
    public static void Start()
    {
        string last = Read().LastOrDefault(e => e.K is "start" or "stop" or "update" or "crash")?.K;
        if (last == "start") Add("killed", "");
        Add("start", Program.Version);
    }

    /// <summary>k: סוג האירוע. d: פרט קצר, בלי מידע אישי. מספר ארוך או נתיב מוסתרים כאן בכל מקרה</summary>
    public static void Add(string k, string d)
    {
        try
        {
            string line = JsonSerializer.Serialize(new Ev(DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"), k, Clean(d)), Server.Json);
            lock (Gate)
            {
                Directory.CreateDirectory(Config.Dir); File.AppendAllText(FilePath, line + "\n");
                if (new FileInfo(FilePath).Length > 60_000) File.WriteAllLines(FilePath, File.ReadAllLines(FilePath).TakeLast(Max));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static string Clean(string d)
    {
        d = System.Text.RegularExpressions.Regex.Replace(d ?? "", @"[A-Za-z]:\\\S*", "<path>");
        d = System.Text.RegularExpressions.Regex.Replace(d, @"\+?\d[\d\-]{6,}", "<num>");
        return d.Length > 160 ? d[..160] : d;
    }

    private static List<Ev> Read()
    {
        var l = new List<Ev>();
        string[] lines;
        try { lock (Gate) lines = File.Exists(FilePath) ? File.ReadAllLines(FilePath) : Array.Empty<string>(); } catch (IOException) { return l; }
        foreach (string s in lines.TakeLast(Max)) try { if (JsonSerializer.Deserialize<Ev>(s, Server.Json) is { } e) l.Add(e); } catch (JsonException) { }
        return l;
    }

    private static object Events(string since)
    {
        long now = Environment.TickCount64;
        return new
        {
            boot = Boot, started = Started.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"), version = Program.Version, now = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
            events = Read().Where(e => string.CompareOrdinal(e.T, since) >= 0).TakeLast(120).Select(e => new { t = e.T, k = e.K, d = e.D }),
            busy = Busy.Values.Where(x => now - x.At > 1500 && x.Path != "/diag/events").Select(x => new { path = x.Path, ms = now - x.At }),
        };
    }

    /// <summary>בקשה אחת, מההתחלה לסוף. איטית נרשמת, חוץ ממי שמחכה לאדם</summary>
    public static IDisposable Track(string path) { long id = Interlocked.Increment(ref _n); Busy[id] = (path, Environment.TickCount64); return new Done(id); }
    private sealed class Done : IDisposable
    {
        private readonly long _id; public Done(long id) => _id = id;
        public void Dispose() { if (Busy.TryRemove(_id, out var x) && Environment.TickCount64 - x.At is var ms and > SlowMs && !Waits.Contains(x.Path)) Add("slow", x.Path + " " + ms); }
    }
}
