// מודד אם הקול של השיחה באמת עובר: עוצמה בכל רמקול ומיקרופון, כולל ערוץ השיחה של הטלפון.
// קורא רק מדי עוצמה. לא מקליט ולא פותח את המיקרופון.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;

[ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumerator { }

[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDeviceEnumerator
{
    void EnumAudioEndpoints(int flow, int mask, out IMMDeviceCollection list);
}

[ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDeviceCollection { void GetCount(out int n); void Item(int i, out IMMDevice d); }

[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDevice
{
    void Activate(ref Guid iid, int ctx, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object o);
    void OpenPropertyStore(int access, out IPropertyStore s);
}

[StructLayout(LayoutKind.Sequential)] struct PropKey { public Guid Id; public int Pid; }
[StructLayout(LayoutKind.Sequential)] struct PropVariant { public short Type; public short A, B, C; public IntPtr Data, Data2; }

[ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IPropertyStore { void GetCount(out int n); void GetAt(int i, out PropKey k); void GetValue(ref PropKey k, out PropVariant v); }

[ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioMeterInformation { void GetPeakValue(out float peak); }

class SoundMeter
{
    [DllImport("ole32.dll")] static extern int PropVariantClear(ref PropVariant v);

    class Item { public string Name; public bool Out, Phone; public float Peak; public IAudioMeterInformation Meter; }
    List<Item> items = new List<Item>();
    public float Speaker, FromPhone, ToPhone, Mic;      // השיא מתחילת השיחה
    public bool HasPhoneChannel;

    // הערוץ של הטלפון מופיע רק אחרי שהשיחה עוברת למחשב, לכן קוראים לזה שוב מדי פעם
    public void Refresh()
    {
        var list = new List<Item>();
        var en = (IMMDeviceEnumerator)new MMDeviceEnumerator();
        for (int flow = 0; flow < 2; flow++)
        {
            IMMDeviceCollection c; int n;
            en.EnumAudioEndpoints(flow, 1, out c);
            c.GetCount(out n);
            for (int i = 0; i < n; i++)
            {
                try
                {
                    IMMDevice d; object o; Guid iid = typeof(IAudioMeterInformation).GUID;
                    c.Item(i, out d);
                    d.Activate(ref iid, 23, IntPtr.Zero, out o);
                    string name = NameOf(d);
                    list.Add(new Item { Name = name, Out = flow == 0, Phone = name.IndexOf("Hands-Free", StringComparison.OrdinalIgnoreCase) >= 0,
                                        Meter = (IAudioMeterInformation)o });
                }
                catch (Exception) { }       // התקן שנעלם באמצע
            }
        }
        items = list;
    }

    static string NameOf(IMMDevice d)
    {
        IPropertyStore s; PropVariant v;
        d.OpenPropertyStore(0, out s);
        var k = new PropKey { Id = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), Pid = 14 };
        s.GetValue(ref k, out v);
        string name = v.Type == 31 ? Marshal.PtrToStringUni(v.Data) : "?";
        PropVariantClear(ref v);
        return name;
    }

    public void Sample()
    {
        foreach (var it in items)
        {
            float p;
            try { it.Meter.GetPeakValue(out p); } catch (Exception) { continue; }
            if (p > it.Peak) it.Peak = p;
            if (it.Phone) HasPhoneChannel = true;
            if (it.Phone && it.Out) ToPhone = Math.Max(ToPhone, p);
            else if (it.Phone) FromPhone = Math.Max(FromPhone, p);
            else if (it.Out) Speaker = Math.Max(Speaker, p);
            else Mic = Math.Max(Mic, p);
        }
    }

    public string Report()
    {
        var parts = new List<string>();
        foreach (var it in items)
        {
            parts.Add((it.Out ? "out " : "in ") + it.Name + "=" + it.Peak.ToString("0.000", CultureInfo.InvariantCulture));
            it.Peak = 0;
        }
        return parts.Count == 0 ? "no sound devices" : string.Join(" | ", parts);
    }

    public string Verdict()
    {
        const float heard = 0.005f;
        if (Speaker > heard) return "Heard";
        if (FromPhone > heard) return "NotOnSpeaker";
        return "Silent";
    }
}
