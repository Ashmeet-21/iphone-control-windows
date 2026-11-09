// iPhone notifications on the laptop, using Apple's Notification Center Service (ANCS).
// It runs over the same Bluetooth pairing, and iOS keeps it working while the phone is locked.
// Notification text is shown on screen only. It is never written to the log.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

static class Ancs
{
    static readonly Guid ServiceId = new Guid("7905F431-B5CE-4E99-A40F-4B1E122D00D0");
    static readonly Guid SourceId = new Guid("9FBF120D-6301-42D9-8C58-25E699A21DBD");
    static readonly Guid ControlId = new Guid("69D1D8F3-45E1-49A8-9821-9BBDFDAAD9D9");
    static readonly Guid DataId = new Guid("22EAC6E9-24D6-4BB5-BE44-B36ACE7C7BFB");
    const int AttributeCount = 5;

    // Kept in fields so they aren't garbage collected while subscribed.
    static BluetoothLEDevice device;
    static GattSession session;
    static DateTime nextTry = DateTime.MinValue;
    static bool starting;
    static GattDeviceService service;
    static GattCharacteristic source, control, data;

    public static volatile bool Enabled = true;
    public static volatile bool Running;
    public static string State = "Notifications: starting";

    class Pending { public uint Uid; public byte Flags; public byte Category; }
    static readonly ConcurrentQueue<Pending> queue = new ConcurrentQueue<Pending>();
    static readonly List<byte> incoming = new List<byte>();
    static readonly object incomingLock = new object();
    static TaskCompletionSource<bool> reply;

    static byte[] Read(IBuffer b)
    {
        var bytes = new byte[b.Length];
        DataReader.FromBuffer(b).ReadBytes(bytes);
        return bytes;
    }

    static IBuffer Buf(byte[] b)
    {
        var w = new DataWriter();
        w.WriteBytes(b);
        return w.DetachBuffer();
    }

    // Called by the main timer: keeps trying while the iPhone is out of reach.
    public static void Tick()
    {
        string id = Hid.DeviceId;
        if (Running || starting || string.IsNullOrEmpty(id) || DateTime.Now < nextTry) return;
        starting = true;
        nextTry = DateTime.Now.AddSeconds(15);
        Task.Run(async () => {
            try { await Start(id); }
            catch (Exception ex) { App.Log("ANCS start failed: " + ex.Message); State = "Notifications: can't reach iPhone"; }
            finally { starting = false; }
        });
    }

    // Closes the Bluetooth link for a moment. While this app holds the link open the iPhone isn't told
    // the mouse and keyboard have gone. Notifications reconnect a few seconds later.
    public static void ResetLink()
    {
        if (starting) return;
        Stop();
        nextTry = DateTime.Now.AddSeconds(4);
        App.Log("bluetooth link reset");
    }

    public static void Stop()
    {
        Running = false;
        State = "Notifications: iPhone out of reach, retrying";
        PhoneLink.Stop();
        try { if (session != null) session.Dispose(); } catch { }
        session = null;
        try { if (service != null) service.Dispose(); } catch { }
        try { if (device != null) device.Dispose(); } catch { }
        service = null; device = null; source = control = data = null;
    }

    // Returns true once subscribed. Safe to call again if the phone wasn't ready.
    public static async Task<bool> Start(string deviceId)
    {
        device = await BluetoothLEDevice.FromIdAsync(deviceId);
        if (device == null) { State = "Notifications: couldn't open iPhone"; return false; }
        session = await GattSession.FromDeviceIdAsync(device.BluetoothDeviceId);
        session.MaintainConnection = true;
        device.ConnectionStatusChanged += (dev, o) => {
            App.Log("iPhone link: " + dev.ConnectionStatus);
            if (dev.ConnectionStatus == BluetoothConnectionStatus.Disconnected && Running) Stop();
        };
        var services = await device.GetGattServicesForUuidAsync(ServiceId, BluetoothCacheMode.Uncached);
        if (services.Status != GattCommunicationStatus.Success || services.Services.Count == 0)
        {
            State = "Notifications: allow them on the iPhone (Settings > Bluetooth > HOME)";
            App.Log("ANCS service: " + services.Status + " count=" + services.Services.Count);
            return false;
        }
        service = services.Services[0];
        source = await One(SourceId);
        control = await One(ControlId);
        data = await One(DataId);
        if (source == null || control == null || data == null)
        {
            State = "Notifications: allow them on the iPhone (Settings > Bluetooth > HOME)";
            return false;
        }
        data.ValueChanged += (s, a) => OnData(Read(a.CharacteristicValue));
        source.ValueChanged += (s, a) => OnSource(Read(a.CharacteristicValue));
        var d = await data.WriteClientCharacteristicConfigurationDescriptorAsync(GattClientCharacteristicConfigurationDescriptorValue.Notify);
        var n = await source.WriteClientCharacteristicConfigurationDescriptorAsync(GattClientCharacteristicConfigurationDescriptorValue.Notify);
        App.Log("ANCS subscribe: data=" + d + " source=" + n);
        if (d != GattCommunicationStatus.Success || n != GattCommunicationStatus.Success)
        {
            State = "Notifications: iPhone refused (" + n + ")";
            return false;
        }
        Running = true;
        State = "Notifications: on";
        await PhoneLink.Start(device);
        var ignored = Task.Run(() => Worker());
        return true;
    }

    static async Task<GattCharacteristic> One(Guid id)
    {
        var r = await service.GetCharacteristicsForUuidAsync(id, BluetoothCacheMode.Uncached);
        App.Log("ANCS char: " + r.Status + " count=" + r.Characteristics.Count);
        return r.Status == GattCommunicationStatus.Success && r.Characteristics.Count > 0 ? r.Characteristics[0] : null;
    }

    static void OnSource(byte[] b)
    {
        if (b.Length < 8) return;
        byte evt = b[0], flags = b[1], category = b[2];
        uint uid = BitConverter.ToUInt32(b, 4);
        if (evt == 2) { App.Post(() => Toast.CloseFor(uid)); return; }   // removed on the phone
        if (evt != 0 || (flags & 0x04) != 0 || !Enabled) return;         // skip ones that already existed
        queue.Enqueue(new Pending { Uid = uid, Flags = flags, Category = category });
    }

    // Asks for one notification's details at a time, as the protocol requires.
    static async Task Worker()
    {
        while (Running)
        {
            Pending p;
            if (!queue.TryDequeue(out p)) { await Task.Delay(100); continue; }
            try
            {
                lock (incomingLock) incoming.Clear();
                current = p;
                reply = new TaskCompletionSource<bool>();
                var u = BitConverter.GetBytes(p.Uid);
                var cmd = new byte[] { 0, u[0], u[1], u[2], u[3],
                    0,                 // app id
                    1, 64, 0,          // title, up to 64 bytes
                    3, 0, 1,           // message, up to 256 bytes
                    6,                 // positive action label
                    7 };               // negative action label
                await control.WriteValueAsync(Buf(cmd), GattWriteOption.WriteWithResponse);
                await Task.WhenAny(reply.Task, Task.Delay(4000));
            }
            catch (Exception ex) { App.Log("ANCS request failed: " + ex.Message); }
        }
    }

    static Pending current;

    static void OnData(byte[] b)
    {
        string[] values = null;
        Pending p = current;
        lock (incomingLock)
        {
            incoming.AddRange(b);
            values = TryParse(incoming);
            if (values != null) incoming.Clear();
        }
        if (values == null || p == null) return;
        var t = reply;
        if (t != null) t.TrySetResult(true);
        App.Post(() => Toast.Show(p.Uid, p.Category, Apps.NameFor(values[0]) ?? Pretty(values[0]), values[1], values[2],
            (p.Flags & 0x08) != 0 ? values[3] : "", (p.Flags & 0x10) != 0 ? values[4] : "", values[0]));
    }

    // Format: command, uid (4), then for each attribute: id, length (2), bytes.
    static string[] TryParse(List<byte> b)
    {
        int at = 5;
        var v = new string[AttributeCount];
        for (int i = 0; i < AttributeCount; i++)
        {
            if (b.Count < at + 3) return null;
            int len = b[at + 1] | (b[at + 2] << 8);
            if (b.Count < at + 3 + len) return null;
            v[i] = Encoding.UTF8.GetString(b.ToArray(), at + 3, len);
            at += 3 + len;
        }
        return v;
    }

    // com.apple.MobileSMS -> MobileSMS, net.whatsapp.WhatsApp -> WhatsApp
    static string Pretty(string bundle)
    {
        if (string.IsNullOrEmpty(bundle)) return "iPhone";
        int dot = bundle.LastIndexOf('.');
        return dot >= 0 && dot < bundle.Length - 1 ? bundle.Substring(dot + 1) : bundle;
    }

    // action: 0 = positive (such as Answer), 1 = negative (such as Decline or Clear)
    public static void Act(uint uid, byte action)
    {
        var c = control;
        if (c == null) return;
        var u = BitConverter.GetBytes(uid);
        var cmd = new byte[] { 2, u[0], u[1], u[2], u[3], action };
        Task.Run(async () => {
            try { await c.WriteValueAsync(Buf(cmd), GattWriteOption.WriteWithResponse); }
            catch (Exception ex) { App.Log("ANCS action failed: " + ex.Message); }
        });
    }
}

// A popup in the corner that doesn't take focus from what you're doing.
class Toast : Form
{
    static readonly List<Toast> open = new List<Toast>();
    readonly uint uid;

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get {
            var p = base.CreateParams;
            p.ExStyle |= 0x08000000 | 0x00000080;   // no activate, not in Alt+Tab
            return p;
        }
    }

    Toast(uint id, byte category, string app, string title, string message, string yes, string no, string bundle)
    {
        uid = id;
        FormBorderStyle = FormBorderStyle.None;
        TopMost = true;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.FromArgb(32, 32, 36);
        ForeColor = Color.White;
        Font = new Font("Segoe UI", 10f);
        ClientSize = new Size(360, 132);

        var head = new Label { Text = app, Left = 12, Top = 8, Width = 300, Height = 18, ForeColor = Color.FromArgb(170, 170, 180), Font = new Font("Segoe UI", 8.5f) };
        var close = new Button { Text = "x", Left = 326, Top = 4, Width = 28, Height = 24, FlatStyle = FlatStyle.Flat, ForeColor = Color.White };
        close.FlatAppearance.BorderSize = 0;
        close.Click += (s, e) => Close();
        var titleLabel = new Label { Text = title, Left = 12, Top = 26, Width = 336, Height = 22, Font = new Font("Segoe UI", 10.5f, FontStyle.Bold), AutoEllipsis = true };
        var body = new Label { Text = message, Left = 12, Top = 48, Width = 336, Height = 42, AutoEllipsis = true };
        Controls.AddRange(new Control[] { head, close, titleLabel, body });

        var icon = Apps.IconFor(bundle);
        if (icon != null)
        {
            Controls.Add(new PictureBox { Image = icon, Left = 12, Top = 7, Width = 20, Height = 20, SizeMode = PictureBoxSizeMode.Zoom });
            head.Left = 38;
            head.Width = 280;
        }
        // Clicking the notification opens its app in the phone window, as on a Mac.
        if (!string.IsNullOrEmpty(bundle))
        {
            foreach (Control c in Controls.Cast<Control>().Where(c => c != close).Concat(new Control[] { this }))
            {
                c.Cursor = Cursors.Hand;
                c.Click += (s, e) => { Close(); Apps.Open(bundle); };
            }
        }

        int x = 12;
        if (!string.IsNullOrEmpty(yes)) { Controls.Add(ActionButton(yes, x, 0)); x += 130; }
        if (!string.IsNullOrEmpty(no)) Controls.Add(ActionButton(no, x, 1));

        var timer = new Timer { Interval = category == 1 ? 30000 : 10000 };   // calls stay up longer
        timer.Tick += (s, e) => { timer.Stop(); Close(); };
        timer.Start();
        FormClosed += (s, e) => { timer.Dispose(); open.Remove(this); Arrange(); };
    }

    Button ActionButton(string text, int x, byte action)
    {
        var b = new Button { Text = text, Left = x, Top = 94, Width = 122, Height = 30, FlatStyle = FlatStyle.Flat, AutoEllipsis = true };
        b.Click += (s, e) => { Ancs.Act(uid, action); Close(); };
        return b;
    }

    public static void Show(uint id, byte category, string app, string title, string message, string yes, string no, string bundle = "")
    {
        if (id != 0) { Shell.RememberNotification(app, title, message); LockedPanel.AddNotice(app, title, message); }
        if (open.Count >= 4) open[0].Close();
        var t = new Toast(id, category, app, title, message, yes, no, bundle);
        using (var g = t.CreateGraphics()) { float k = g.DpiX / 96f; t.Scale(new SizeF(k, k)); }
        open.Add(t);
        Arrange();
        t.Show();
    }

    public static void CloseFor(uint id)
    {
        foreach (var t in open.Where(o => o.uid == id).ToList()) t.Close();
    }

    static void Arrange()
    {
        var area = Screen.PrimaryScreen.WorkingArea;
        int y = area.Bottom - 12;
        foreach (var t in open.AsEnumerable().Reverse())
        {
            y -= t.Height;
            t.Location = new Point(area.Right - t.Width - 12, y);
            y -= 8;
        }
    }
}
