// iPhone Control: use the laptop's mouse and keyboard on the iPhone.
// The screen and touches come over USB or Wi-Fi (DirectTouch.cs). Bluetooth carries notifications and music.
// Click the iPhone window to take control. Right Ctrl (or Left Ctrl + Left Alt) gives it back.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

// The built-in C# 5 compiler needs help awaiting WinRT calls.
public class OpAwaiter<T> : System.Runtime.CompilerServices.INotifyCompletion
{
    readonly Windows.Foundation.IAsyncOperation<T> op;
    public OpAwaiter(Windows.Foundation.IAsyncOperation<T> o) { op = o; }
    public bool IsCompleted { get { return op.Status != Windows.Foundation.AsyncStatus.Started; } }
    public void OnCompleted(Action next) { op.Completed = (operation, status) => next(); }
    public T GetResult()
    {
        if (op.Status == Windows.Foundation.AsyncStatus.Error) throw op.ErrorCode;
        return op.GetResults();
    }
}

public static class OpExtensions
{
    public static OpAwaiter<T> GetAwaiter<T>(this Windows.Foundation.IAsyncOperation<T> op) { return new OpAwaiter<T>(op); }
}

// Optional absolute pointer. The iPhone reads the HID layout when pairing, so changing this needs a re-pair.
static class PointerMode
{
    static readonly string Flag = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "iPhoneControl", "exact-pointer.on");
    public static volatile bool Exact = File.Exists(Flag);
    public static void Set(bool on)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Flag));
        if (on) File.WriteAllText(Flag, ""); else File.Delete(Flag);
        Exact = on;
    }
}

// ---------- Bluetooth: looks like a mouse and keyboard to the iPhone ----------
static class Ble
{
    // Absolute X/Y layout from enegalan/MacPhoneMirror (MIT): buttons, x and y 0-32767, wheel = 6 bytes.
    static readonly byte[] AbsoluteMouse = {
        0x05,0x01, 0x09,0x02, 0xA1,0x01, 0x85,0x01, 0x09,0x01, 0xA1,0x00,
        0x05,0x09, 0x19,0x01, 0x29,0x03, 0x15,0x00, 0x25,0x01, 0x75,0x01, 0x95,0x03, 0x81,0x02,
        0x95,0x05, 0x81,0x03,
        0x05,0x01, 0x09,0x30, 0x09,0x31, 0x15,0x00, 0x26,0xFF,0x7F, 0x75,0x10, 0x95,0x02, 0x81,0x02,
        0x09,0x38, 0x15,0x81, 0x25,0x7F, 0x75,0x08, 0x95,0x01, 0x81,0x06,
        0xC0, 0xC0
    };
    static readonly byte[] RelativeMouse = {
        0x05,0x01, 0x09,0x02, 0xA1,0x01, 0x85,0x01, 0x09,0x01, 0xA1,0x00,
        0x05,0x09, 0x19,0x01, 0x29,0x03, 0x15,0x00, 0x25,0x01, 0x95,0x03, 0x75,0x01, 0x81,0x02,
        0x95,0x01, 0x75,0x05, 0x81,0x03,
        0x05,0x01, 0x09,0x30, 0x09,0x31, 0x09,0x38, 0x15,0x81, 0x25,0x7F, 0x75,0x08, 0x95,0x03, 0x81,0x06,
        0xC0, 0xC0
    };
    static readonly byte[] OtherReports = {
        0x05,0x01, 0x09,0x06, 0xA1,0x01, 0x85,0x02, 0x05,0x07,
        0x19,0xE0, 0x29,0xE7, 0x15,0x00, 0x25,0x01, 0x75,0x01, 0x95,0x08, 0x81,0x02,
        0x95,0x01, 0x75,0x08, 0x81,0x01,
        0x95,0x06, 0x75,0x08, 0x15,0x00, 0x25,0x65, 0x05,0x07, 0x19,0x00, 0x29,0x65, 0x81,0x00,
        0xC0,
        // System keys, report id 3: one 16-bit consumer usage (lock, brightness, volume)
        0x05,0x0C, 0x09,0x01, 0xA1,0x01, 0x85,0x03, 0x15,0x00, 0x26,0xFF,0x03,
        0x19,0x00, 0x2A,0xFF,0x03, 0x75,0x10, 0x95,0x01, 0x81,0x00, 0xC0
    };

    static byte[] ReportMap()
    {
        var map = new List<byte>(PointerMode.Exact ? AbsoluteMouse : RelativeMouse);
        map.AddRange(OtherReports);
        return map.ToArray();
    }

    internal static byte[] AbsReport(byte b, int x, int y, int w)
    {
        return new byte[] { b, (byte)x, (byte)(x >> 8), (byte)y, (byte)(y >> 8), (byte)(sbyte)w };
    }

    static GattServiceProvider provider;
    static GattLocalCharacteristic mouse, keyboard, system;

    // Cached: Windows forbids Bluetooth calls from inside the input hooks.
    static volatile bool connected;
    public static bool Connected { get { return connected; } }

    static Guid Uuid16(ushort id) { return new Guid("0000" + id.ToString("x4") + "-0000-1000-8000-00805f9b34fb"); }

    static IBuffer Buf(params byte[] b)
    {
        var w = new DataWriter();
        w.WriteBytes(b);
        return w.DetachBuffer();
    }

    static async Task Static(GattLocalService svc, ushort id, byte[] value)
    {
        var p = new GattLocalCharacteristicParameters {
            CharacteristicProperties = GattCharacteristicProperties.Read,
            ReadProtectionLevel = GattProtectionLevel.EncryptionRequired,
            StaticValue = Buf(value)
        };
        await svc.CreateCharacteristicAsync(Uuid16(id), p);
    }

    static async Task<GattLocalCharacteristic> Report(GattLocalService svc, byte reportId, int length)
    {
        var p = new GattLocalCharacteristicParameters {
            CharacteristicProperties = GattCharacteristicProperties.Read | GattCharacteristicProperties.Notify,
            ReadProtectionLevel = GattProtectionLevel.EncryptionRequired
        };
        var c = (await svc.CreateCharacteristicAsync(Uuid16(0x2A4D), p)).Characteristic;
        c.ReadRequested += async (s, a) => {
            var d = a.GetDeferral();
            try {
                var req = await a.GetRequestAsync();
                if (req != null) req.RespondWithValue(Buf(new byte[length]));
            } finally { d.Complete(); }
        };
        c.SubscribedClientsChanged += (s, a) => {
            int n = s.SubscribedClients.Count;
            if (reportId == 1) connected = n > 0;
            App.Log("report " + reportId + " subscribers: " + n);
        };
        await c.CreateDescriptorAsync(Uuid16(0x2908), new GattLocalDescriptorParameters {
            ReadProtectionLevel = GattProtectionLevel.EncryptionRequired,
            StaticValue = Buf(reportId, 1)
        });
        return c;
    }

    static async Task Writable(GattLocalService svc, ushort id, bool readable)
    {
        var props = GattCharacteristicProperties.WriteWithoutResponse;
        if (readable) props |= GattCharacteristicProperties.Read;
        var p = new GattLocalCharacteristicParameters {
            CharacteristicProperties = props,
            WriteProtectionLevel = GattProtectionLevel.EncryptionRequired
        };
        if (readable) p.ReadProtectionLevel = GattProtectionLevel.EncryptionRequired;
        var c = (await svc.CreateCharacteristicAsync(Uuid16(id), p)).Characteristic;
        c.WriteRequested += async (s, a) => {
            var d = a.GetDeferral();
            try {
                var req = await a.GetRequestAsync();
                if (req != null && req.Option == GattWriteOption.WriteWithResponse) req.Respond();
            } finally { d.Complete(); }
        };
        if (readable) c.ReadRequested += async (s, a) => {
            var d = a.GetDeferral();
            try {
                var req = await a.GetRequestAsync();
                if (req != null) req.RespondWithValue(Buf(1));
            } finally { d.Complete(); }
        };
    }

    public static async Task Start()
    {
        // Same order as the prototype, so the iPhone's existing pairing keeps working.
        var res = await GattServiceProvider.CreateAsync(Uuid16(0x1812));
        App.Log("HID service: " + res.Error);
        provider = res.ServiceProvider;
        var svc = provider.Service;
        await Static(svc, 0x2A4A, new byte[] { 0x11, 0x01, 0x00, 0x02 });
        await Static(svc, 0x2A4B, ReportMap());
        await Writable(svc, 0x2A4C, false);
        await Writable(svc, 0x2A4E, true);
        mouse = await Report(svc, 1, PointerMode.Exact ? 6 : 4);
        keyboard = await Report(svc, 2, 8);
        system = await Report(svc, 3, 2);
        provider.AdvertisementStatusChanged += (s, a) => App.Log("advertising: " + a.Status + " (" + a.Error + ")");
        Advertise();
        await SendLoop();
    }

    // ---- Ordered events (clicks, keys) plus merged mouse movement ----
    static readonly ConcurrentQueue<Tuple<int, byte[]>> events = new ConcurrentQueue<Tuple<int, byte[]>>();
    static readonly object moveLock = new object();
    static int dx, dy, wheel;
    static byte buttons;

    const int AxisMax = 32767;
    static int ax = AxisMax / 2, ay = AxisMax / 2;
    static bool posDirty;

    public static void SetPosition(int x, int y)
    {
        lock (moveLock) { ax = Math.Max(0, Math.Min(AxisMax, x)); ay = Math.Max(0, Math.Min(AxisMax, y)); posDirty = true; }
    }

    public static void AddMove(int x, int y)
    {
        // Small nudges and replayed paths, converted using the 430x933 portrait screen.
        if (PointerMode.Exact) { SetPosition(ax + x * AxisMax / 430, ay + y * AxisMax / 933); return; }
        lock (moveLock) { dx += x; dy += y; }
    }
    public static void AddWheel(int w) { lock (moveLock) { wheel += w; } }

    public static void SetButtons(byte b)
    {
        lock (moveLock) {
            buttons = b;
            if (PointerMode.Exact) { events.Enqueue(Tuple.Create(0, AbsReport(b, ax, ay, 0))); return; }
            sbyte x = Clamp(ref dx), y = Clamp(ref dy);
            events.Enqueue(Tuple.Create(0, new byte[] { b, (byte)x, (byte)y, 0 }));
        }
    }

    public static void SendKeys(byte mods, IList<byte> keys)
    {
        var r = new byte[8];
        r[0] = mods;
        for (int i = 0; i < keys.Count && i < 6; i++) r[2 + i] = keys[i];
        events.Enqueue(Tuple.Create(1, r));
    }

    // Lets go of every button and key, so nothing stays held on the phone after the controller exits.
    public static void ReleaseAll()
    {
        SetButtons(0);
        SendKeys(0, new List<byte>());
        RawConsumer(0);
        for (int i = 0; i < 50 && !events.IsEmpty; i++) System.Threading.Thread.Sleep(10);
        System.Threading.Thread.Sleep(150);   // the last report is still being sent when the queue empties
    }

    public static void RawConsumer(ushort usage)
    {
        events.Enqueue(Tuple.Create(2, new byte[] { (byte)usage, (byte)(usage >> 8) }));
    }

    // Press and release a system key, such as lock or brightness.
    public static void SendSystem(ushort usage)
    {
        events.Enqueue(Tuple.Create(2, new byte[] { (byte)usage, (byte)(usage >> 8) }));
        events.Enqueue(Tuple.Create(2, new byte[] { 0, 0 }));
    }

    static sbyte Clamp(ref int v)
    {
        int c = Math.Max(-127, Math.Min(127, v));
        v -= c;
        return (sbyte)c;
    }

    static void Advertise()
    {
        provider.StartAdvertising(new GattServiceProviderAdvertisingParameters { IsConnectable = true, IsDiscoverable = true });
    }

    static DateTime lastCheck = DateTime.MinValue;
    static bool reported;

    // Runs about once a second: tells the main app the state and recovers after a drop.
    static void Maintain()
    {
        if ((DateTime.Now - lastCheck).TotalSeconds < 1) return;
        lastCheck = DateTime.Now;
        var clients = mouse.SubscribedClients;
        connected = clients.Count > 0;
        if (connected != reported)
        {
            reported = connected;
            if (connected) Console.WriteLine("I " + clients[0].Session.DeviceId.Id);
            Console.WriteLine(connected ? "C1" : "C0");
            Console.Out.Flush();
        }
        if (!connected)
        {
            var st = provider.AdvertisementStatus;
            if (st != GattServiceProviderAdvertisementStatus.Started && st != GattServiceProviderAdvertisementStatus.StartedWithoutAllAdvertisementData)
            {
                App.Log("advertising again (was " + st + ")");
                Advertise();
            }
        }
    }

    static async Task SendLoop()
    {
        while (true)
        {
            try
            {
                Maintain();
                Tuple<int, byte[]> e;
                if (events.TryDequeue(out e))
                {
                    if (Connected) await (e.Item1 == 0 ? mouse : e.Item1 == 1 ? keyboard : system).NotifyValueAsync(Buf(e.Item2));
                    continue;
                }
                byte[] report = null;
                lock (moveLock)
                {
                    if (PointerMode.Exact)
                    {
                        if (posDirty || wheel != 0) { posDirty = false; report = AbsReport(buttons, ax, ay, Clamp(ref wheel)); }
                    }
                    else if (dx != 0 || dy != 0 || wheel != 0)
                    {
                        sbyte x = Clamp(ref dx), y = Clamp(ref dy), w = Clamp(ref wheel);
                        report = new byte[] { buttons, (byte)x, (byte)y, (byte)w };
                    }
                }
                if (report != null && Connected) await mouse.NotifyValueAsync(Buf(report));
                else await Task.Delay(3);
            }
            catch (Exception ex) { App.Log("send failed: " + ex.Message); System.Threading.Thread.Sleep(100); }
        }
    }
}

// ---------- Main app's side of the controller process ----------
static class Hid
{
    static Process child;
    static DateTime nextStart = DateTime.MinValue;
    static readonly System.Collections.Concurrent.BlockingCollection<string> outgoing = new System.Collections.Concurrent.BlockingCollection<string>();
    static volatile bool connected;
    static readonly string IdFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "iPhoneControl", "device.txt");
    public static volatile string DeviceId;
    public static DateTime KeepUntil = DateTime.MinValue;

    public static bool Connected { get { return connected || Direct.Ready; } }
    public static bool Running { get { var c = child; return c != null && !c.HasExited; } }

    static Hid()
    {
        try { if (File.Exists(IdFile)) DeviceId = File.ReadAllText(IdFile).Trim(); } catch { }
        var writer = new System.Threading.Thread(() => {
            foreach (var line in outgoing.GetConsumingEnumerable())
            {
                try { var c = child; if (c != null && !c.HasExited) c.StandardInput.WriteLine(line); } catch { }
            }
        });
        writer.IsBackground = true;
        writer.Start();
    }

    public static void KeepOn(int seconds)
    {
        var t = DateTime.Now.AddSeconds(seconds);
        if (t > KeepUntil) KeepUntil = t;
    }

    public static void Start()
    {
        if (Running || DateTime.Now < nextStart) return;
        nextStart = DateTime.Now.AddSeconds(5);
        var info = new ProcessStartInfo(Application.ExecutablePath, "--hid") {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true
        };
        Process c;
        try { c = Process.Start(info); if (c == null) throw new InvalidOperationException("Process.Start returned no process"); }
        catch (Exception ex) { App.Log("controller start failed: " + ex.GetType().Name); App.Say("Couldn't start the Bluetooth controller. Try again in a moment.", 8); return; }
        child = c;
        App.Log("controller on");
        var reader = new System.Threading.Thread(() => {
            try {
                string line;
                while ((line = c.StandardOutput.ReadLine()) != null)
                {
                    if (line == "C1") connected = true;
                    else if (line == "C0") connected = false;
                    else if (line.StartsWith("I ")) Remember(line.Substring(2));
                }
            } catch { }
            if (child == c) connected = false;
        });
        reader.IsBackground = true;
        reader.Start();
    }

    static void Remember(string id)
    {
        if (string.IsNullOrEmpty(DeviceId)) KeepUntil = DateTime.Now.AddSeconds(3);
        DeviceId = id;
        try { Directory.CreateDirectory(Path.GetDirectoryName(IdFile)); File.WriteAllText(IdFile, id); } catch { }
    }

    public static void Stop()
    {
        var c = child;
        connected = false;
        if (c == null) return;
        bool clean = false;
        try
        {
            outgoing.Add("q");                  // through the queue, so anything already waiting goes first
            clean = c.WaitForExit(1500);
            if (!clean && !c.HasExited) c.Kill();
        }
        catch { }
        child = null;
        App.Log(clean ? "controller off" : "controller off (forced)");
    }

    public static void AddMove(int x, int y) { if (!Direct.Ready) outgoing.Add("m " + x + " " + y); }
    public static void SetPosition(int x, int y)
    {
        if (Direct.Ready) Direct.Send("m " + (x * 65535L / 32767) + " " + (y * 65535L / 32767));
        else outgoing.Add("a " + x + " " + y);
    }
    public static void AddWheel(int w) { if (Direct.Ready) Direct.Send("w " + w); else outgoing.Add("w " + w); }
    public static void SetButtons(byte b) { if (Direct.Ready) Direct.Send((b & 1) != 0 ? "d" : "u"); else outgoing.Add("b " + b); }
    public static void SendSystem(ushort u) { if (Direct.Ready) Direct.Send("s " + u); else outgoing.Add("s " + u); }
    public static void RawConsumer(ushort u) { if (Direct.Ready) Direct.Send("p " + u); else outgoing.Add("p " + u); }
    // Left Shift alone (no key code): wakes the phone and keeps the lock screen on. Queues text only, so it's safe in the hooks.
    public static void Pulse()
    {
        if (Direct.Ready) { Direct.Send("k 2 "); Direct.Send("k 0 "); return; }
        outgoing.Add("k 2 "); outgoing.Add("k 0 ");
    }
    public static void SendKeys(byte mods, IList<byte> keys)
    {
        string line = "k " + mods + " " + string.Join(",", keys);
        if (Direct.Ready && !(Shell.MacLook && connected)) Direct.Send(line); else outgoing.Add(line);
    }

    // Keys over the Bluetooth keyboard even while the USB/Wi-Fi link is up. Henge (macOS on the phone) passes a
    // Bluetooth keyboard's keys to its Mac but not the link's virtual keyboard. Shell's controller loop keeps the
    // controller running until this time.
    public static DateTime BluetoothUntil = DateTime.MinValue;
    public static bool BluetoothConnected { get { return connected; } }
    public static void SendKeysBluetooth(byte mods, IList<byte> keys)
    {
        outgoing.Add("k " + mods + " " + string.Join(",", keys));
    }

    // Runs in the child: reads commands until the main app goes away.
    public static void ChildMain()
    {
        Task.Run(async () => {
            try { await Ble.Start(); }
            catch (Exception ex) { App.Log("bluetooth failed: " + ex); Environment.Exit(1); }
        });
        string line;
        while ((line = Console.In.ReadLine()) != null)
        {
            try
            {
                var p = line.Split(' ');
                switch (p[0])
                {
                    case "m": Ble.AddMove(int.Parse(p[1]), int.Parse(p[2])); break;
                    case "a": Ble.SetPosition(int.Parse(p[1]), int.Parse(p[2])); break;
                    case "w": Ble.AddWheel(int.Parse(p[1])); break;
                    case "b": Ble.SetButtons(byte.Parse(p[1])); break;
                    case "s": Ble.SendSystem(ushort.Parse(p[1])); break;
                    case "p": Ble.RawConsumer(ushort.Parse(p[1])); break;
                    case "q": Ble.ReleaseAll(); Environment.Exit(0); break;
                    case "k":
                        var keys = new List<byte>();
                        if (p.Length > 2 && p[2].Length > 0) foreach (var k in p[2].Split(',')) keys.Add(byte.Parse(k));
                        Ble.SendKeys(byte.Parse(p[1]), keys);
                        break;
                }
            }
            catch (Exception ex) { App.Log("bad command: " + ex.Message); }
        }
        Environment.Exit(0);
    }
}

// ---------- Captures the laptop's mouse and keyboard while in control ----------
static class Input
{
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int x, y; }
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int l, t, r, b; }
    [StructLayout(LayoutKind.Sequential)] struct MSLL { public POINT pt; public uint data, flags, time; public IntPtr extra; }
    [StructLayout(LayoutKind.Sequential)] struct KBLL { public uint vk, scan, flags, time; public IntPtr extra; }
    delegate IntPtr HookProc(int code, IntPtr w, IntPtr l);

    [DllImport("user32.dll")] static extern IntPtr SetWindowsHookEx(int id, HookProc p, IntPtr mod, uint thread);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr h, int code, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr h);
    [DllImport("kernel32.dll")] static extern IntPtr GetModuleHandle(string n);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(POINT p);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr h, uint flags);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr h, ref POINT p);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string title);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    public static bool MirrorArea(out Rectangle r)
    {
        r = Rectangle.Empty;
        var h = FindWindow(null, "AirPlay Video Stream");
        if (h == IntPtr.Zero || !IsWindowVisible(h)) return false;
        RECT a;
        InClient(h, new POINT(), out a);
        SetForegroundWindow(h);
        r = new Rectangle(a.l, a.t, a.r - a.l, a.b - a.t);
        return r.Width > 0 && r.Height > 0;
    }
    public static bool MirrorOpen { get { var h = FindWindow(null, "AirPlay Video Stream"); return h != IntPtr.Zero && IsWindowVisible(h); } }

    const string MainTitle = "uxplay-windows";
    static IntPtr mouseHook, keyHook;
    static readonly HookProc mouseProc = OnMouse, keyProc = OnKey;   // kept alive for the hooks

    public static bool Captured { get; private set; }
    static IntPtr mirror;
    static POINT anchor, saved;
    public static bool Recording;
    static readonly List<string> recorded = new List<string>();
    static readonly Stopwatch clock = new Stopwatch();
    static DateTime ignoreUntil = DateTime.MinValue;

    static void Rec(string kind, int a, int b)
    {
        if (Recording) recorded.Add(kind + " " + clock.ElapsedMilliseconds + " " + a + " " + b);
    }

    // Takes control, sends the pointer to a known corner, then records what you do.
    public static bool StartTeach()
    {
        var h = FindWindow(null, "AirPlay Video Stream");
        if (h == IntPtr.Zero || !IsWindowVisible(h) || !Hid.Connected) return false;
        RECT area;
        InClient(h, new POINT(), out area);
        Capture(h, area);
        ignoreUntil = DateTime.Now.AddSeconds(2);
        App.PointerToCorner();
        Task.Delay(2000).ContinueWith(t => App.Post(() => {
            recorded.Clear();
            clock.Restart();
            Recording = Captured;
        }));
        return true;
    }

    // The phone's screen on the laptop, kept up to date by the window code.
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    static IntPtr mirrorHwnd;
    static RECT mirrorArea;
    static bool hoverBlocked;

    public static void SetMirror(IntPtr h, RECT area) { mirrorHwnd = h; mirrorArea = area; }

    // Estimated pointer position, used only to notice you pushing off the edge of the phone.
    const double EdgeGain = 0.5;
    const int EdgeMargin = 40;
    static double vx, vy;
    static RECT captureArea;
    static bool hasExitPoint;
    static POINT exitPoint;

    static void TrackEdge(int dx, int dy)
    {
        if (Recording) return;
        double gain = PointerMode.Exact ? 1.0 : EdgeGain;
        vx += dx * gain;
        vy += dy * gain;
        int w = captureArea.r - captureArea.l, h = captureArea.b - captureArea.t;
        const int gap = 44;
        int px = captureArea.l + (int)Math.Max(0, Math.Min(w, vx));
        int py = captureArea.t + (int)Math.Max(0, Math.Min(h, vy));
        if (vx < -EdgeMargin) exitPoint = new POINT { x = captureArea.l - gap, y = py };
        else if (vx > w + EdgeMargin) exitPoint = new POINT { x = captureArea.r + gap, y = py };
        else if (vy < -EdgeMargin) exitPoint = new POINT { x = px, y = captureArea.t - gap };
        else if (vy > h + EdgeMargin) exitPoint = new POINT { x = px, y = captureArea.b + gap };
        else { SendPosition(); return; }
        hasExitPoint = true;
        Release();
    }

    public static bool NothingHeld { get { return (Captured || DirectInside) && !directFinger && btn == 0 && mods == 0 && keys.Count == 0; } }

    internal static int ToAxis(double v, int size)
    {
        if (size <= 0) return 0;
        return (int)Math.Round(Math.Max(0, Math.Min(size, v)) * 32767.0 / size);
    }

    // In Mac mode the window shows only the middle 16:9 of the sideways phone.
    static int MacX(int x)
    {
        if (!Shell.MacLook) return x;
        const double part = 16.0 / 9.0 * 1290.0 / 2796.0;
        return (int)Math.Round(32767 * (1 - part) / 2 + x * part);
    }

    static void SendPosition()
    {
        if (!PointerMode.Exact) return;
        Hid.SetPosition(MacX(ToAxis(vx, captureArea.r - captureArea.l)), ToAxis(vy, captureArea.b - captureArea.t));
    }

    static byte btn, mods;
    static int wheelRemainder;
    static bool swallowLiftUp;
    static uint shortcutHeld;
    static bool rightCtrlHeld;
    static readonly List<byte> keys = new List<byte>();
    static bool lctrl, lalt;

    static readonly Dictionary<uint, byte> Map = BuildMap();
    static Dictionary<uint, byte> BuildMap()
    {
        var m = new Dictionary<uint, byte>();
        for (uint i = 0; i < 26; i++) m[0x41 + i] = (byte)(0x04 + i);             // A-Z
        for (uint i = 1; i <= 9; i++) m[0x30 + i] = (byte)(0x1E + i - 1);         // 1-9
        m[0x30] = 0x27;                                                           // 0
        for (uint i = 0; i < 12; i++) m[0x70 + i] = (byte)(0x3A + i);             // F1-F12
        uint[,] t = {
            {0x0D,0x28},{0x1B,0x29},{0x08,0x2A},{0x09,0x2B},{0x20,0x2C},{0xBD,0x2D},{0xBB,0x2E},
            {0xDB,0x2F},{0xDD,0x30},{0xDC,0x31},{0xBA,0x33},{0xDE,0x34},{0xC0,0x35},{0xBC,0x36},
            {0xBE,0x37},{0xBF,0x38},{0x14,0x39},{0x2D,0x49},{0x24,0x4A},{0x21,0x4B},{0x2E,0x4C},
            {0x23,0x4D},{0x22,0x4E},{0x27,0x4F},{0x25,0x50},{0x28,0x51},{0x26,0x52}
        };
        for (int i = 0; i < t.GetLength(0); i++) m[t[i, 0]] = (byte)t[i, 1];
        return m;
    }

    static byte ModBit(uint vk)
    {
        switch (vk) {
            case 0xA2: return 0x08;  // left ctrl = Command, so Ctrl+C / Ctrl+V habits work
            case 0xA0: return 0x02;  // left shift
            case 0xA4: return 0x04;  // left alt  = Option
            case 0x5B: return 0x08;  // left win  = Command
            case 0xA1: return 0x20;  // right shift
            case 0xA5: return 0x40;  // right alt
            case 0x5C: return 0x80;  // right win
        }
        return 0;
    }

    public static void Install()
    {
        var mod = GetModuleHandle(null);
        mouseHook = SetWindowsHookEx(14, mouseProc, mod, 0);
        keyHook = SetWindowsHookEx(13, keyProc, mod, 0);
        App.Log("hooks installed: " + (mouseHook != IntPtr.Zero) + "/" + (keyHook != IntPtr.Zero));
    }

    public static void Uninstall()
    {
        if (mouseHook != IntPtr.Zero) UnhookWindowsHookEx(mouseHook);
        if (keyHook != IntPtr.Zero) UnhookWindowsHookEx(keyHook);
    }

    // The mirror window belongs to uxplay-windows but is not its settings window.
    public static bool IsMirror(IntPtr h)
    {
        if (h == IntPtr.Zero || !IsWindowVisible(h)) return false;
        uint pid;
        GetWindowThreadProcessId(h, out pid);
        string name;
        try { name = Process.GetProcessById((int)pid).ProcessName; } catch { return false; }
        if (!name.Equals("uxplay-windows", StringComparison.OrdinalIgnoreCase)) return false;
        var sb = new StringBuilder(256);
        GetWindowText(h, sb, 256);
        var title = sb.ToString();
        return title.Length > 0 && !title.Equals(MainTitle, StringComparison.OrdinalIgnoreCase);
    }

    static bool InClient(IntPtr h, POINT p, out RECT screen)
    {
        RECT c;
        GetClientRect(h, out c);
        var o = new POINT();
        ClientToScreen(h, ref o);
        screen = new RECT { l = o.x, t = o.y, r = o.x + c.r, b = o.y + c.b };
        return p.x >= screen.l && p.x < screen.r && p.y >= screen.t && p.y < screen.b;
    }

    static void Capture(IntPtr window, RECT area)
    {
        mirror = window;
        captureArea = area;
        vx = (area.r - area.l) / 2.0;
        vy = (area.b - area.t) / 2.0;
        GetCursorPos(out saved);
        // Park the laptop's cursor just under the phone, out of the picture.
        SetCursorPos((area.l + area.r) / 2, area.b + 24);
        GetCursorPos(out anchor);
        Captured = true;
        btn = 0; mods = 0; keys.Clear(); lctrl = lalt = false; wheelRemainder = 0;
        SendPosition();
        Hid.Pulse();
        App.Log("control ON");
    }

    public static void Release()
    {
        if (!Captured) return;
        Captured = false;
        MacPad.Lift();
        if (Recording) { Recording = false; App.SaveTeaching(recorded); }
        Hid.SetButtons(0);
        Hid.SendKeys(0, new List<byte>());
        if (hasExitPoint) { SetCursorPos(exitPoint.x, exitPoint.y); hasExitPoint = false; }
        else { SetCursorPos(saved.x, saved.y); hoverBlocked = true; }   // Right Ctrl: stay out until you move away
        App.Log("control OFF");
    }

    // Safety: never hold the laptop's mouse if the iPhone or mirror window has gone away.
    public static void Watchdog()
    {
        if (Captured && (!Hid.Connected || !IsWindow(mirror) || !IsWindowVisible(mirror))) Release();
    }

    static IntPtr OnMouse(int code, IntPtr w, IntPtr l)
    {
        try { return HandleMouse(code, w, l); }
        catch (Exception ex) { App.Log("mouse hook error: " + ex.Message); return CallNextHookEx(IntPtr.Zero, code, w, l); }
    }

    static IntPtr OnKey(int code, IntPtr w, IntPtr l)
    {
        try { return HandleKey(code, w, l); }
        catch (Exception ex) { App.Log("key hook error: " + ex.Message); return CallNextHookEx(IntPtr.Zero, code, w, l); }
    }

    static IntPtr HandleMouse(int code, IntPtr w, IntPtr l)
    {
        if (code < 0) return CallNextHookEx(IntPtr.Zero, code, w, l);
        var m = (MSLL)Marshal.PtrToStructure(l, typeof(MSLL));
        lastHookSeen = Environment.TickCount;
        if ((m.flags & 1) != 0 && !AcceptInjected) return CallNextHookEx(IntPtr.Zero, code, w, l);   // our own cursor moves
        int msg = w.ToInt32();

        if (Direct.Ready && !Captured)
        {
            if (DirectInputOn) return HandleDirectMouse(code, w, l, m, msg);
            if (DirectInside) LeaveDirect();
            return CallNextHookEx(IntPtr.Zero, code, w, l);
        }
        if (DirectInside) LeaveDirect();

        if (!Captured)
        {
            if (msg == 0x200 && mirrorHwnd != IntPtr.Zero)
            {
                bool inside = m.pt.x >= mirrorArea.l && m.pt.x < mirrorArea.r && m.pt.y >= mirrorArea.t && m.pt.y < mirrorArea.b;
                if (!inside) hoverBlocked = false;
                else if (!hoverBlocked && !Calibrate.Running && !Drive.Running && Hid.Connected && (GetAsyncKeyState(1) & 0x8000) == 0 && GetAncestor(WindowFromPoint(m.pt), 2) == mirrorHwnd)
                {
                    Capture(mirrorHwnd, mirrorArea);
                    saved = m.pt;
                    vx = m.pt.x - mirrorArea.l;
                    vy = m.pt.y - mirrorArea.t;
                    SendPosition();
                    return (IntPtr)1;
                }
            }
            return CallNextHookEx(IntPtr.Zero, code, w, l);
        }

        if (DateTime.Now < ignoreUntil) return (IntPtr)1;   // pointer is still travelling to the corner

        if (Direct.Ready && Shell.MacLook)
        {
            switch (msg)
            {
                case 0x200:
                    // No TrackEdge here: its edge exit fired after half a window, and with Exact pointer on its
                    // SendPosition put the finger at absolute spots, fighting MacPad. Right Ctrl gives control back.
                    MacPad.Move(m.pt.x - anchor.x, m.pt.y - anchor.y, captureArea.r - captureArea.l, captureArea.b - captureArea.t);
                    break;
                case 0x201: MacPad.Press(false); break;
                case 0x202: MacPad.Let(); break;
                case 0x204: MacPad.Press(true); break;     // right button: a Control-click, the Mac's right click
                case 0x205: MacPad.Let(); break;
            }
            return (IntPtr)1;
        }

        switch (msg)
        {
            case 0x200:
                if (!PointerMode.Exact || Recording) Hid.AddMove(m.pt.x - anchor.x, m.pt.y - anchor.y);
                Rec("m", m.pt.x - anchor.x, m.pt.y - anchor.y);
                TrackEdge(m.pt.x - anchor.x, m.pt.y - anchor.y);
                break;
            case 0x201: btn |= 1; Hid.SetButtons(btn); Rec("b", btn, 0); break;
            case 0x202: btn &= 0xFE; Hid.SetButtons(btn); Rec("b", btn, 0); break;
            case 0x204: btn |= 2; Hid.SetButtons(btn); break;
            case 0x205: btn &= 0xFD; Hid.SetButtons(btn); break;
            case 0x207: btn |= 4; Hid.SetButtons(btn); break;
            case 0x208: btn &= 0xFB; Hid.SetButtons(btn); break;
            case 0x20A:
                wheelRemainder += (short)(m.data >> 16);
                int notches = wheelRemainder / 120;
                wheelRemainder -= notches * 120;
                if (notches != 0) Hid.AddWheel(notches);
                break;
        }
        return (IntPtr)1;   // the laptop doesn't see it
    }

    // Windows removes a hook that answers too slowly, without telling anyone. If the cursor is moving
    // and the hook has gone quiet, put it back.
    static int lastHookSeen = Environment.TickCount;
    static POINT lastCursor;
    public static void CheckHook()
    {
        POINT now;
        if (!GetCursorPos(out now)) return;
        bool moved = now.x != lastCursor.x || now.y != lastCursor.y;
        lastCursor = now;
        if (moved && unchecked(Environment.TickCount - lastHookSeen) > 2000)
        {
            App.Log("mouse hook had stopped: reinstalling");
            Uninstall();
            Install();
            lastHookSeen = Environment.TickCount;
        }
    }

    // For automated tests only: lets generated mouse events through the same code as a real mouse.
    static readonly bool AcceptInjected = File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "iPhoneControl", "test-mouse.on"));

    public static volatile bool DirectInside;
    public static volatile bool DirectInputOn = true;
    static bool directFinger;

    static IntPtr HandleDirectMouse(int code, IntPtr w, IntPtr l, MSLL m, int msg)
    {
        bool inside = mirrorHwnd != IntPtr.Zero && m.pt.x >= mirrorArea.l && m.pt.x < mirrorArea.r && m.pt.y >= mirrorArea.t && m.pt.y < mirrorArea.b
            && GetAncestor(WindowFromPoint(m.pt), 2) == mirrorHwnd;
        // Only a sleeping phone needs waking. Each wake is a key press, which makes iOS think a keyboard is in use.
        if (inside && !DirectInside) { DirectInside = true; if (Direct.PictureDark) Hid.Pulse(); App.Log("direct: mouse on phone"); }
        else if (!inside && DirectInside && !directFinger) { LeaveDirect(); App.Log("direct: mouse off phone"); }

        if (msg == 0x200)
        {
            if (directFinger)
            {
                SendDirectPosition(m.pt);
                if (m.pt.x < mirrorArea.l || m.pt.x >= mirrorArea.r || m.pt.y < mirrorArea.t || m.pt.y >= mirrorArea.b)
                {
                    // A finger leaving the glass lifts while still moving. Holding it at the edge would stop it dead,
                    // and iOS would read that as no swipe, so an app card would snap back instead of closing.
                    directFinger = false;
                    swallowLiftUp = true;
                    Hid.SetButtons(0);
                }
            }
        }
        else if (msg == 0x201 && inside && Shell.MacLook)
        {
            LeaveDirect();
            Capture(mirrorHwnd, mirrorArea);
            App.Say("Mouse and keyboard now control the Mac. Right Ctrl gives them back.", 4);
            return (IntPtr)1;
        }
        else if (msg == 0x201 && inside)
        {
            directFinger = true;
            SendDirectPosition(m.pt);
            Hid.SetButtons(1);
            return (IntPtr)1;
        }
        else if (msg == 0x202 && swallowLiftUp)
        {
            swallowLiftUp = false;
            return (IntPtr)1;
        }
        else if (msg == 0x202 && directFinger)
        {
            directFinger = false;
            SendDirectPosition(m.pt);
            Hid.SetButtons(0);
            return (IntPtr)1;
        }
        else if ((msg == 0x20A || msg == 0x20E) && inside)
        {
            // Touchpads send fractions of a click, which is what makes scrolling smooth, so they're passed on as they are.
            int raw = (short)(m.data >> 16);
            if (raw != 0)
            {
                SendDirectPosition(m.pt);
                // Scrolling right moves the content left, so the finger goes the other way.
                double notches = msg == 0x20A ? raw / 120.0 : -raw / 120.0;
                Direct.Send((msg == 0x20A ? "w " : "h ") + notches.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
            }
            return (IntPtr)1;
        }
        return CallNextHookEx(IntPtr.Zero, code, w, l);
    }

    static void SendDirectPosition(POINT pt)
    {
        Hid.SetPosition(MacX(ToAxis(pt.x - mirrorArea.l, mirrorArea.r - mirrorArea.l)), ToAxis(pt.y - mirrorArea.t, mirrorArea.b - mirrorArea.t));
    }

    // Moving off the phone lets go of anything still held.
    public static void LeaveDirect()
    {
        DirectInside = false;
        if (directFinger) { directFinger = false; Hid.SetButtons(0); }
        if (mods != 0 || keys.Count > 0) { mods = 0; keys.Clear(); Hid.SendKeys(0, new List<byte>()); }
        lctrl = lalt = false;
    }

    static IntPtr HandleKey(int code, IntPtr w, IntPtr l)
    {
        if (code < 0) return CallNextHookEx(IntPtr.Zero, code, w, l);
        var k = (KBLL)Marshal.PtrToStructure(l, typeof(KBLL));
        if ((k.flags & 0x10) != 0 && !AcceptInjected) return CallNextHookEx(IntPtr.Zero, code, w, l);
        int msg = w.ToInt32();
        bool down = msg == 0x100 || msg == 0x104;

        if (k.vk == 0xA3)                                                         // Right Ctrl = take or give back
        {
            bool first = down && !rightCtrlHeld;
            rightCtrlHeld = down;
            if (first && Captured) { Release(); return (IntPtr)1; }
            if (first && Hid.Connected && !Direct.Ready && !Calibrate.Running)
            {
                var h = FindWindow(null, "AirPlay Video Stream");
                RECT area;
                if (h != IntPtr.Zero && IsWindowVisible(h)) { InClient(h, new POINT(), out area); Capture(h, area); return (IntPtr)1; }
            }
            if (Captured) return (IntPtr)1;
        }
        if (!Captured && !DirectInside) return CallNextHookEx(IntPtr.Zero, code, w, l);

        if (k.vk == 0x56 && down && lctrl) { App.Post(App.PasteClipboard); return (IntPtr)1; }   // Ctrl+V types the laptop's clipboard
        if (k.vk == 0xA2) lctrl = down;
        if (k.vk == 0xA4) lalt = down;
        if (lctrl && lalt) { Release(); return (IntPtr)1; }                       // Left Ctrl + Left Alt too

        // Same keys as the Mac's Command+1/2/3 and Command + - 0.
        if (!down && k.vk == shortcutHeld) { shortcutHeld = 0; return (IntPtr)1; }
        if (down && lctrl && Shell.IsShortcut((int)k.vk))
        {
            if (shortcutHeld != k.vk) { int vk = (int)k.vk; shortcutHeld = k.vk; App.Post(() => Shell.RunShortcut(vk)); }   // not again on key repeat
            return (IntPtr)1;
        }

        byte bit = ModBit(k.vk);
        if (bit != 0)
        {
            byte before = mods;
            mods = (byte)(down ? mods | bit : mods & ~bit);
            if (mods != before) Hid.SendKeys(mods, keys);
            return (IntPtr)1;
        }
        byte usage;
        if (Map.TryGetValue(k.vk, out usage))
        {
            bool has = keys.Contains(usage);
            if (down && !has && keys.Count < 6) { keys.Add(usage); Hid.SendKeys(mods, keys); }
            else if (!down && has) { keys.Remove(usage); Hid.SendKeys(mods, keys); }
        }
        return (IntPtr)1;
    }
}

// Mac mode: the laptop mouse as a finger on Henge's trackpad (one finger drags the Mac's pointer, a tap clicks).
// The finger starts in the middle, follows the mouse, and lifts before an edge; the next movement puts it down
// in the middle again, so the pointer can travel any distance. It also lifts after a short pause, so a click
// is always a clean tap. Speed: %APPDATA%\iPhoneControl\mac-pad-speed.txt (default 1.0).
static class MacPad
{
    const int CX = 16384, CY = 21000;                 // middle, clear of Henge's control bar at the top
    const int MinX = 3500, MaxX = 29267, MinY = 9500, MaxY = 31500;
    const double Part = 16.0 / 9.0 * 1290.0 / 2796.0; // the Mac's share of the phone's width (as Input.MacX)
    static readonly object gate = new object();
    static double fx, fy;
    static bool down, held, rightHeld;
    static int lastMove;
    static readonly double Speed = ReadSpeed();
    static System.Threading.Timer idle;

    static double ReadSpeed()
    {
        try
        {
            var f = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "iPhoneControl", "mac-pad-speed.txt");
            double v;
            if (File.Exists(f) && double.TryParse(File.ReadAllText(f).Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v) && v > 0.1 && v < 10) return v;
        }
        catch { }
        return 1.0;
    }

    static void Put(double x, double y) { Hid.SetPosition((int)Math.Round(x), (int)Math.Round(y)); }

    public static void Move(int dx, int dy, int width, int height)
    {
        if (width <= 0 || height <= 0 || (dx == 0 && dy == 0)) return;
        lock (gate)
        {
            double kx = 32767.0 * Part / width * Speed, ky = 32767.0 / height * Speed;
            if (!down)
            {
                fx = CX; fy = CY;
                Put(fx, fy);
                Hid.SetButtons(1);
                down = true;
            }
            fx += dx * kx; fy += dy * ky;
            if (held)
            {
                // Dragging something: the finger can't lift without dropping it, so it stops at the edge.
                fx = Math.Max(MinX, Math.Min(MaxX, fx)); fy = Math.Max(MinY, Math.Min(MaxY, fy));
                Put(fx, fy);
            }
            else if (fx < MinX || fx > MaxX || fy < MinY || fy > MaxY)
            {
                Hid.SetButtons(0);                       // lifts while moving: the next movement starts in the middle
                down = false;
            }
            else Put(fx, fy);
            lastMove = Environment.TickCount;
            if (!held)
            {
                if (idle == null) idle = new System.Threading.Timer(_ => LiftIfIdle(), null, 150, System.Threading.Timeout.Infinite);
                else idle.Change(150, System.Threading.Timeout.Infinite);
            }
        }
    }

    static void LiftIfIdle()
    {
        lock (gate)
        {
            if (down && !held && unchecked(Environment.TickCount - lastMove) >= 140) { Hid.SetButtons(0); down = false; }
        }
    }

    // A button: a fresh finger in the middle (a tap, or hold-and-move to drag). Right = Control held over Bluetooth.
    public static void Press(bool right)
    {
        lock (gate)
        {
            if (down) { Hid.SetButtons(0); down = false; System.Threading.Thread.Sleep(30); }
            if (right) { rightHeld = true; Hid.SendKeys(0x01, new List<byte>()); System.Threading.Thread.Sleep(40); }
            fx = CX; fy = CY;
            Put(fx, fy);
            Hid.SetButtons(1);
            down = true; held = true;
        }
    }

    public static void Let()
    {
        lock (gate)
        {
            if (down) Hid.SetButtons(0);
            down = false; held = false;
            if (rightHeld) { rightHeld = false; System.Threading.Thread.Sleep(30); Hid.SendKeys(0, new List<byte>()); }
        }
    }

    public static void Lift() { Let(); }
}

// ---------- Small status window ----------
static class App
{
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    static readonly object logLock = new object();
    static readonly string LogPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "iphone-control.log");

    public static Form MainForm;

    public static void Post(Action a)
    {
        var f = MainForm;
        if (f != null && f.IsHandleCreated) f.BeginInvoke(a);
    }

    public static void Log(string s)
    {
        lock (logLock) { try { File.AppendAllText(LogPath, DateTime.Now.ToString("HH:mm:ss ") + s + Environment.NewLine); } catch { } }
    }

    public static string Notice = "";
    public static DateTime NoticeUntil = DateTime.MinValue;
    static readonly string TeachFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "iPhoneControl", "show-iphone.txt");

    // The placeholder sits behind the live picture, so show a small pop-up as well when the picture is on.
    public static void Say(string text, int seconds)
    {
        Notice = text;
        NoticeUntil = DateTime.Now.AddSeconds(seconds);
        if (Direct.VideoLive) Post(() => Toast.Show(0, 0, "iPhone", text, "", "", ""));
    }

    public static void PointerToCorner()
    {
        for (int i = 0; i < 60; i++) Hid.AddMove(-127, -127);
    }

    public static void SaveTeaching(List<string> steps)
    {
        bool hasTap = steps.Exists(l => l.StartsWith("b "));
        if (!hasTap) { Say("Nothing saved: no taps were recorded. Press Teach and try again.", 8); return; }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(TeachFile));
            File.WriteAllLines(TeachFile, steps);
            Log("teaching saved: " + steps.Count + " steps");
            Say("Saved. Stop mirroring on the iPhone, then press Show iPhone to try it.", 15);
        }
        catch (Exception ex) { Log("teaching not saved: " + ex.Message); Say("Couldn't save the teaching.", 8); }
    }

    // Replays what you taught, then checks whether the mirror window really opened.
    public static void ShowIPhone()
    {
        if (Input.MirrorOpen) { Say("The iPhone screen is already showing.", 5); return; }
        if (!File.Exists(TeachFile)) { Say("Teach it first: start mirroring on the iPhone, then press Teach.", 10); return; }
        var steps = File.ReadAllLines(TeachFile);
        Hid.KeepOn(60);
        Say("Opening the iPhone screen. The iPhone must be unlocked.", 20);
        WithHid(() => Task.Run(async () => {
            Wake();
            await Task.Delay(500);
            PointerToCorner();
            await Task.Delay(2000);
            var clock = Stopwatch.StartNew();
            foreach (var line in steps)
            {
                var p = line.Split(' ');
                long at = long.Parse(p[1]);
                while (clock.ElapsedMilliseconds < at) await Task.Delay(1);
                if (p[0] == "m") Hid.AddMove(int.Parse(p[2]), int.Parse(p[3]));
                else if (p[0] == "b") Hid.SetButtons(byte.Parse(p[2]));
            }
            Hid.SetButtons(0);
            for (int i = 0; i < 80 && !Input.MirrorOpen; i++) await Task.Delay(100);
            bool ok = Input.MirrorOpen;
            Log("show iphone: " + (ok ? "mirror opened" : "mirror did not open"));
            Say(ok ? "iPhone screen is showing." : "It didn't open. Unlock the iPhone and try again, or press Teach again.", 10);
        }));
    }

    // Turns the controller on if needed, waits for the iPhone, then runs the action.
    public static void WithHid(Action action)
    {
        if (Hid.Connected) { action(); return; }
        Say("iPhone isn't connected. Plug in the cable, or keep it on the same Wi-Fi.", 8);
    }

    public static bool HasTeaching { get { return File.Exists(TeachFile); } }

    public static void Darkest()
    {
        Task.Run(async () => {
            for (int i = 0; i < 20; i++) { Hid.SendSystem(0x70); await Task.Delay(60); }
        });
    }

    public static void AppSwitcher()
    {
        if (Direct.Ready) { Direct.Send("c"); return; }   // the real Home button, twice
        Task.Run(async () => {
            Hid.SendKeys(0x08, new List<byte> { 0x2B });   // Command + Tab
            Hid.SendKeys(0x08, new List<byte>());
            await Task.Delay(700);
            Hid.SendKeys(0, new List<byte>());
        });
    }

    public static void Shortcut(byte key)
    {
        Hid.SendKeys(0x08, new List<byte> { key });    // Command + key
        Hid.SendKeys(0, new List<byte>());
    }

    // One key chord over the Bluetooth keyboard, e.g. Command+Shift+U = mods 0x0A, key 0x18.
    public static async Task<bool> KeyBluetooth(byte mods, byte key)
    {
        Hid.BluetoothUntil = DateTime.Now.AddSeconds(90);
        for (int i = 0; i < 200 && !Hid.BluetoothConnected; i++) await Task.Delay(100);
        if (!Hid.BluetoothConnected) { Log("bluetooth keys: not connected"); return false; }
        if (mods != 0) { Hid.SendKeysBluetooth(mods, new List<byte>()); await Task.Delay(40); }
        Hid.SendKeysBluetooth(mods, new List<byte> { key });
        await Task.Delay(60);
        Hid.SendKeysBluetooth(mods, new List<byte>());
        await Task.Delay(30);
        Hid.SendKeysBluetooth(0, new List<byte>());
        Log("bluetooth keys: chord " + mods.ToString("x2") + " " + key.ToString("x2"));
        return true;
    }

    // Types over the Bluetooth keyboard (see Hid.SendKeysBluetooth); false if Bluetooth didn't connect in 20 s.
    public static async Task<bool> TypeBluetooth(string text, bool enter)
    {
        Hid.BluetoothUntil = DateTime.Now.AddSeconds(90);
        for (int i = 0; i < 200 && !Hid.BluetoothConnected; i++) await Task.Delay(100);
        if (!Hid.BluetoothConnected) { Log("bluetooth keys: not connected"); return false; }
        await Task.Delay(500);
        foreach (char c in text)
        {
            byte m, k;
            if (!ToUsage(c, out m, out k)) continue;
            Hid.SendKeysBluetooth(m, new List<byte> { k });
            Hid.SendKeysBluetooth(0, new List<byte>());
            await Task.Delay(40);
        }
        if (enter) { Hid.SendKeysBluetooth(0, new List<byte> { 0x28 }); Hid.SendKeysBluetooth(0, new List<byte>()); }
        Log("bluetooth keys: typed " + text.Length + " characters" + (enter ? " + Return" : ""));
        return true;
    }

    static void Tap(byte mods, byte key)
    {
        Hid.SendKeys(mods, new List<byte> { key });
        Hid.SendKeys(0, new List<byte>());
    }

    // Wakes the screen without typing anything into whatever is open.
    // Opens Safari directly and uses its address bar. Never Search: that sends the private link to a search engine.
    public static void OpenOnPhone(string url)
    {
        foreach (char c in url)
        {
            byte m, k;
            if (!ToUsage(c, out m, out k)) { Say("That link can't be typed on the iPhone.", 8); return; }
        }
        if (!Direct.Ready) { Say("iPhone isn't connected. Plug in the cable, or keep it on the same Wi-Fi.", 8); return; }
        Task.Run(async () => {
            Direct.Opened = Direct.OpenFailed = false;
            Direct.Send("o com.apple.mobilesafari");
            for (int i = 0; i < 80 && !Direct.Opened && !Direct.OpenFailed; i++) await Task.Delay(100);
            if (!Direct.Opened) { Say("Couldn't open Safari. Unlock the iPhone and try again.", 8); return; }
            await Task.Delay(1400);
            Shortcut(0x0F);                 // Command + L: Safari's address bar
            await Task.Delay(500);
            await TypeText(url);
            await Task.Delay(200);
            Tap(0, 0x28);                   // Enter
            Log("opened file page on the iPhone");
        });
    }

    public static void Wake()
    {
        Hid.Pulse();
    }

    // Types the laptop's clipboard into the iPhone (US keyboard layout, English symbols).
    public static void PasteClipboard()
    {
        string text = null;
        try { if (Clipboard.ContainsText()) text = Clipboard.GetText(); } catch { }
        if (string.IsNullOrEmpty(text)) return;
        if (text.Length > 2000) text = text.Substring(0, 2000);
        Task.Run(async () => {
            Hid.SendKeys(0, new List<byte>());
            int skipped = 0;
            foreach (char c in text)
            {
                byte m, k;
                if (c == '\r') continue;
                if (ToUsage(c, out m, out k)) { Tap(m, k); await Task.Delay(12); } else skipped++;
            }
            Log("pasted " + text.Length + " characters, skipped " + skipped);
        });
    }

    static string ScreenshotFolder { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "iPhone Screenshots"); } }

    public static void Screenshot()
    {
        if (!Direct.Ready) { Say("iPhone isn't connected, so there's nothing to capture.", 6); return; }
        Directory.CreateDirectory(ScreenshotFolder);
        Direct.Send("x " + Path.Combine(ScreenshotFolder, "iPhone " + DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss") + ".png"));
    }

    public static void ScreenshotDone(string path)
    {
        Log("screenshot saved");
        Post(() => {
            try { using (var bmp = new Bitmap(path)) Clipboard.SetImage(bmp); } catch { }
            Say("Screenshot saved and copied. Find it in Pictures, iPhone Screenshots.", 5);
        });
    }

    static bool ToUsage(char c, out byte mods, out byte key)
    {
        mods = 0; key = 0;
        if (c >= '1' && c <= '9') key = (byte)(0x1E + c - '1');
        else if (c == '0') key = 0x27;
        else if (c >= 'a' && c <= 'z') key = (byte)(0x04 + c - 'a');
        else if (c >= 'A' && c <= 'Z') { key = (byte)(0x04 + c - 'A'); mods = 0x02; }
        else if (c == ' ') key = 0x2C;
        else if (c == '\n') key = 0x28;
        else if (c == '\t') key = 0x2B;
        else
        {
            const string plain = "-=[]\\;'`,./", shifted = "_+{}|:\"~<>?";
            const string plainUsage = "\x2D\x2E\x2F\x30\x31\x33\x34\x35\x36\x37\x38";
            const string top = "!@#$%^&*()";
            int i;
            if ((i = plain.IndexOf(c)) >= 0) key = (byte)plainUsage[i];
            else if ((i = shifted.IndexOf(c)) >= 0) { key = (byte)plainUsage[i]; mods = 0x02; }
            else if ((i = top.IndexOf(c)) >= 0) { key = (byte)(0x1E + i); mods = 0x02; }
            else return false;
        }
        return true;
    }

    // Asks for the passcode each time. It is never saved or logged.
    public static async Task TypeText(string text)
    {
        foreach (char c in text)
        {
            byte m, k;
            if (ToUsage(c, out m, out k)) { Tap(m, k); await Task.Delay(25); }
        }
    }

    // iOS ignores these two keys unless they are held down.
    public static async Task HoldSystem(ushort usage, int ms)
    {
        Hid.RawConsumer(usage);
        await Task.Delay(ms);
        Hid.RawConsumer(0);
    }

    public static void LockKey() { WithHid(() => { var ignored = HoldSystem(0x30, 400); }); }

    // Tested on the lock screen with Side Button set to Type to Siri. Text is never logged.
    public static void AskSiri(string ask, Action<string> say)
    {
        foreach (char c in ask)
        {
            byte m, k;
            if (!ToUsage(c, out m, out k)) { say("Only English letters and symbols can be typed. Nothing was sent."); return; }
        }
        if (Direct.Ready)
        {
            // Siri may open for voice or for typing, and blind typing could land in the wrong place.
            var ignored = HoldSystem(0xCF, 1500);
            say("Siri is opening. Speak to the phone, or type in the iPhone window if a text box appears.");
            return;
        }
        Hid.KeepOn(30);
        say("Sending...");
        Task.Run(async () => {
            for (int i = 0; i < 100 && !Hid.Connected; i++) await Task.Delay(100);
            if (!Hid.Connected) { say("The iPhone didn't connect. Nothing was sent."); return; }
            await HoldSystem(0x30, 400);   // Lock first, so no chat or text box on the phone can receive the keys
            await Task.Delay(1200);
            Wake();
            await Task.Delay(900);
            await HoldSystem(0xCF, 1500);  // Voice Command: opens Siri
            await Task.Delay(1800);
            await TypeText(ask);
            await Task.Delay(200);
            Tap(0, 0x28);                  // Enter
            Log("Siri request sent");
            say("Sent. The answer shows in the iPhone window.");
        });
    }

    // Brings up the passcode screen and leaves the typing to the person, who can see it.
    // Never types a code blindly: this can't tell whether the phone is locked, and on an unlocked phone
    // the digits would land in whatever is open, such as a chat.
    public static void Unlock()
    {
        WithHid(() => Task.Run(async () => {
            Wake();
            await Task.Delay(900);
            await Drive.DragTo(215, 933, 215, 250, 160);
            Log("unlock: passcode screen requested");
            Say("Put the mouse on the iPhone and type your passcode, or look at the phone for Face ID.", 8);
        }));
    }

    [STAThread]
    static void Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--hid") { Hid.ChildMain(); return; }
        bool isFirst;
        var single = new System.Threading.Mutex(true, "IPhoneControl-SingleInstance", out isFirst);
        if (!isFirst) return;
        SetProcessDPIAware();
        Application.EnableVisualStyles();
        Log("--- started");
        Shell.Run();
        GC.KeepAlive(single);
    }
}
