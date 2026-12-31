using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Devices.Enumeration;
using Windows.Networking.Sockets;

namespace OtzariaBridge;

/// <summary>
/// שיתוף חידושים ב-Bluetooth (RFCOMM), כשאין רשת משותפת. ניסיוני, וכבוי עד שמפעילים. שני המחשבים צריכים להיות משויכים זה לזה ב-Windows.
/// מעל הערוץ רץ אותו TLS ואותו פרוטוקול של הרשת (ShareNode), ולכן הביטחון אינו תלוי ב-Bluetooth.
/// </summary>
internal static class ShareBt
{
    private static readonly Guid Service = new("6f1d5a5e-7c0b-4b52-9f0e-a1c4e7b3d923"); private static readonly object Gate = new();
    private static CancellationTokenSource _run; private static readonly Dictionary<string, long> Tried = new();
    public static string State { get; private set; } = "";

    public static void Apply(bool on)
    {
        lock (Gate)
        {
            if (on == (_run != null)) return; if (!on) { _run.Cancel(); _run = null; State = ""; return; }
            var c = _run = new CancellationTokenSource(); _ = Task.Run(() => Serve(c.Token)); _ = Task.Run(() => Seek(c.Token));
        }
    }
    private sealed class Duplex : Stream
    {
        private readonly StreamSocket _s; private readonly Stream _r, _w; public Duplex(StreamSocket s) { _s = s; _r = s.InputStream.AsStreamForRead(0); _w = s.OutputStream.AsStreamForWrite(0); }
        public override bool CanRead => true; public override bool CanWrite => true; public override bool CanSeek => false; public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] b, int o, int n) => _r.Read(b, o, n); public override Task<int> ReadAsync(byte[] b, int o, int n, CancellationToken c) => _r.ReadAsync(b, o, n, c); public override ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken c = default) => _r.ReadAsync(b, c);
        public override void Write(byte[] b, int o, int n) => _w.Write(b, o, n); public override Task WriteAsync(byte[] b, int o, int n, CancellationToken c) => _w.WriteAsync(b, o, n, c); public override ValueTask WriteAsync(ReadOnlyMemory<byte> b, CancellationToken c = default) => _w.WriteAsync(b, c);
        public override void Flush() => _w.Flush(); public override Task FlushAsync(CancellationToken c) => _w.FlushAsync(c); public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException(); public override void SetLength(long v) => throw new NotSupportedException();
        protected override void Dispose(bool d) { if (d) _s.Dispose(); base.Dispose(d); }
    }
    private static async Task Serve(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            RfcommServiceProvider p = null; StreamSocketListener l = null;
            try
            {
                p = await RfcommServiceProvider.CreateAsync(RfcommServiceId.FromUuid(Service)); l = new StreamSocketListener(); l.ConnectionReceived += (_, e) => { var s = new Duplex(e.Socket); _ = Task.Run(() => ShareApi.Node.Serve(s, ct)); };
                await l.BindServiceNameAsync(p.ServiceId.AsString(), SocketProtectionLevel.BluetoothEncryptionAllowNullAuthentication); p.StartAdvertising(l); State = "on"; await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { State = "off"; Config.Log("share bt: 0x" + ex.HResult.ToString("X8")); }
            finally { try { p?.StopAdvertising(); } catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException) { } l?.Dispose(); }
            try { await Task.Delay(60000, ct); } catch (OperationCanceledException) { return; }
        }
    }
    // רק מחשבים שמשויכים ב-Windows. כל אחד נבדק פעם בשתי דקות, ובזמן שאפשר להתחבר לחבר חדש פעם בחצי דקה
    private static async Task Seek(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!Kiosk.IsActive) foreach (var d in await DeviceInformation.FindAllAsync(BluetoothDevice.GetDeviceSelectorFromPairingState(true)))
                    {
                        long now = Environment.TickCount64; if (Tried.TryGetValue(d.Id, out long at) && now - at < (ShareApi.Node.Read(s => s.VisibleUntil > DateTimeOffset.UtcNow.ToUnixTimeSeconds()) ? 30000 : 120000)) continue; Tried[d.Id] = now;
                        using var b = await BluetoothDevice.FromIdAsync(d.Id); if (b == null || b.ClassOfDevice.MajorClass != BluetoothMajorClass.Computer) continue; string id = d.Id;
                        try { await ShareApi.Node.Probe("bt:" + id, d.Name, "bt", c => Dial(id, c), ct); } catch (Exception ex) when (ex is not OutOfMemoryException) { if (ct.IsCancellationRequested) return; }
                    }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { Config.Log("share bt seek: 0x" + ex.HResult.ToString("X8")); }
            try { await Task.Delay(15000, ct); } catch (OperationCanceledException) { return; }
        }
    }
    private static async Task<Stream> Dial(string id, CancellationToken ct)
    {
        using var d = await BluetoothDevice.FromIdAsync(id) ?? throw new IOException("device"); var r = await d.GetRfcommServicesForIdAsync(RfcommServiceId.FromUuid(Service), BluetoothCacheMode.Uncached); if (r.Services.Count == 0) throw new IOException("service");
        using var sv = r.Services[0]; var s = new StreamSocket(); try { using var t = CancellationTokenSource.CreateLinkedTokenSource(ct); t.CancelAfter(20000); await s.ConnectAsync(sv.ConnectionHostName, sv.ConnectionServiceName, SocketProtectionLevel.BluetoothEncryptionAllowNullAuthentication).AsTask(t.Token); return new Duplex(s); } catch { s.Dispose(); throw; }
    }
}
