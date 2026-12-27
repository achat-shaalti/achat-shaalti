namespace OtzariaBridge;

/// <summary>
/// חלק מהקלטה שעדיין נמשכת, לתמלול תוך כדי של שני הצדדים: "קול סופר" בשידור חי שומע רק את המיקרופון,
/// אבל קובץ מההקלטה כולל גם את מה שנשמע במחשב. כל חלק נחתך ברגע שקט, כדי לא לחצות מילה.
/// </summary>
public static class RecParts
{
    private const int Head = 44, Rate = Recorder.Rate, Win = Rate / 10; // חלון של עשירית שנייה
    private static string Folder => Path.Combine(Config.Dir, "rec-parts");

    /// <summary>כל הדגימות מ-from עד החיתוך. final: עד הסוף, בלי חיתוך. ready=false כשעוד אין מספיק</summary>
    public static object Take(string file, long from, bool final)
    {
        Directory.CreateDirectory(Folder);
        foreach (string old in Directory.EnumerateFiles(Folder, "*.wav")) try { if (File.GetLastWriteTimeUtc(old) < DateTime.UtcNow.AddMinutes(-30)) File.Delete(old); } catch { }
        byte[] pcm;
        using (var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            long have = (f.Length - Head) / 2;
            if (from < 0 || from > have) throw BridgeException.BadRequest("המיקום בהקלטה אינו תקין");
            long n = Math.Min(have - from, Rate * 300L);
            if (n < (final ? Rate / 2 : Rate * 8)) return new { ready = false, from, to = from };
            pcm = new byte[n * 2];
            f.Position = Head + from * 2;
            f.ReadExactly(pcm);
        }
        var (cut, peak) = final ? (pcm.Length / 2, Peak(pcm, pcm.Length / 2)) : Cut(pcm);
        if (peak < 0.01) return new { ready = true, silent = true, url = "", from, to = from + cut };
        string part = Path.Combine(Folder, Guid.NewGuid().ToString("N") + ".wav");
        using (var o = new FileStream(part, FileMode.CreateNew)) { Recorder.WriteHeader(o, cut * 2L); o.Position = Head; o.Write(pcm, 0, cut * 2); }
        return new { ready = true, silent = false, url = "http://127.0.0.1:" + Program.Port + "/rec/file/" + RecShare.Open(part, Folder, DateTime.UtcNow), from, to = from + cut };
    }

    /// <summary>נקודת החיתוך: החלון השקט ביותר ב-4 השניות האחרונות</summary>
    public static (int Cut, double Peak) Cut(byte[] pcm)
    {
        int n = pcm.Length / 2, best = n; double low = double.MaxValue;
        for (int i = Math.Max(Win, n - Rate * 4); i + Win <= n; i += Win)
        {
            double e = 0;
            for (int j = i; j < i + Win; j++) { double v = (short)(pcm[j * 2] | pcm[j * 2 + 1] << 8); e += v * v; }
            if (e < low) { low = e; best = i + Win / 2; }
        }
        return (best, Peak(pcm, best));
    }

    private static double Peak(byte[] pcm, int n) { int m = 0; for (int i = 0; i < n; i++) m = Math.Max(m, Math.Abs((int)(short)(pcm[i * 2] | pcm[i * 2 + 1] << 8))); return m / 32768.0; }
}
