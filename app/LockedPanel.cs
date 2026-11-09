// A small window for using the iPhone while it is locked: Siri, music, volume, notifications, sound on the laptop.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Media.Audio;

// Plays the iPhone's Bluetooth sound on the laptop instead of its own speaker.
static class PhoneAudio
{
    static AudioPlaybackConnection connection;

    public static bool IsOn
    {
        get
        {
            var c = connection;
            if (c == null) return false;
            try { return c.State == AudioPlaybackConnectionState.Opened; } catch { return false; }
        }
    }

    public static void Off()
    {
        var c = connection;
        connection = null;
        if (c != null) { try { c.Dispose(); } catch { } App.Log("laptop sound off"); }
    }

    // Sound needs the Classic Bluetooth link, which often sleeps while the low-energy one stays up (error 0x8007001F).
    // Asking the paired phone for its services makes Windows connect to it, with no prompt on either side.
    static async Task WakeClassicLink()
    {
        try
        {
            var paired = await DeviceInformation.FindAllAsync(BluetoothDevice.GetDeviceSelectorFromPairingState(true));
            foreach (var d in paired)
            {
                if (d.Name.IndexOf("iPhone", StringComparison.OrdinalIgnoreCase) < 0) continue;
                using (var phone = await BluetoothDevice.FromIdAsync(d.Id))
                    if (phone != null && phone.ConnectionStatus == BluetoothConnectionStatus.Disconnected)
                        await phone.GetRfcommServicesAsync(BluetoothCacheMode.Uncached);
            }
        }
        catch (Exception ex) { App.Log("laptop sound: couldn't wake Bluetooth: " + ex.Message); }
    }

    public static async Task<string> On()
    {
        Off();
        await WakeClassicLink();
        var found = await DeviceInformation.FindAllAsync(AudioPlaybackConnection.GetDeviceSelector());
        App.Log("laptop sound: " + found.Count + " sources found");
        DeviceInformation phone = null;
        foreach (var d in found) if (d.Name.IndexOf("iPhone", StringComparison.OrdinalIgnoreCase) >= 0) phone = d;
        if (phone == null) return "Windows doesn't offer the iPhone as a sound source.";
        // The Bluetooth sound link is often asleep, so the first try can fail while it wakes.
        string failure = null;
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            var c = AudioPlaybackConnection.TryCreateFromId(phone.Id);
            if (c == null) return "Windows refused the iPhone as a sound source.";
            var starting = c.StartAsync();
            while (starting.Status == Windows.Foundation.AsyncStatus.Started) await Task.Delay(20);
            starting.GetResults();
            var r = await c.OpenAsync();
            App.Log("laptop sound open " + attempt + ": " + r.Status + (r.ExtendedError == null ? "" : " " + r.ExtendedError.Message));
            if (r.Status == AudioPlaybackConnectionOpenResultStatus.Success) { connection = c; return null; }
            failure = "Couldn't connect sound: " + r.Status;
            c.Dispose();
            await Task.Delay(1500);
        }
        return failure;
    }
}

class LockedPanel : Form
{
    public static LockedPanel Instance;
    static readonly string[] Presets = { "What time is it", "Turn on the flashlight", "Turn off the flashlight", "What's the weather" };

    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint key);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);

    readonly Label status = new Label(), message = new Label();
    readonly TextBox ask = new TextBox();
    readonly FlowLayoutPanel askRow = new FlowLayoutPanel(), presetRow = new FlowLayoutPanel();
    readonly CheckBox sound = new CheckBox();
    readonly ListBox recent = new ListBox();
    readonly FlowLayoutPanel root = new FlowLayoutPanel();
    readonly Timer timer = new Timer { Interval = 1000 };
    const int Wide = 450;

    public static void Create()
    {
        Instance = new LockedPanel();
        var h = Instance.Handle;   // the hotkey works before the window is first shown
        if (!RegisterHotKey(h, 1, 3, 0x49)) App.Log("Ctrl+Alt+I is taken by another app");
        if (!RegisterHotKey(h, 2, 3, 0x4F)) App.Log("Ctrl+Alt+O is taken by another app");
    }

    public static void Toggle()
    {
        if (Instance.Visible) { Instance.Hide(); return; }
        Instance.Show();
        Instance.Activate();
    }

    public static void AddNotice(string app, string title, string text)
    {
        if (Instance == null) return;
        Instance.recent.Items.Insert(0, DateTime.Now.ToString("HH:mm") + "  " + app + ": " + title + " " + text);
        while (Instance.recent.Items.Count > 20) Instance.recent.Items.RemoveAt(20);
    }

    static readonly string SoundOffFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "iPhoneControl", "laptop-sound.off");
    static DateTime nextSoundTry = DateTime.MinValue;
    static bool soundBusy, soundFailureSaid;

    // Connected: the phone's sound plays here. Not connected: the phone takes its sound back.
    public static async void FollowConnection()
    {
        if (Instance == null || soundBusy) return;
        bool want = Direct.VideoLive && Instance.sound.Checked;
        if (!want)
        {
            if (PhoneAudio.IsOn) { PhoneAudio.Off(); App.Log("laptop sound: back to the iPhone"); }
            soundFailureSaid = false;
            UseStream(false);
            return;
        }
        if (PhoneAudio.IsOn) { UseStream(false); return; }
        if (DateTime.Now < nextSoundTry) return;
        soundBusy = true;
        nextSoundTry = DateTime.Now.AddSeconds(20);
        string error = null;
        try { error = await PhoneAudio.On(); }
        catch (Exception ex) { error = ex.Message; }
        soundBusy = false;
        if (error == null) { soundFailureSaid = false; App.Log("laptop sound: on"); UseStream(false); return; }
        if (!soundFailureSaid) { soundFailureSaid = true; App.Log("laptop sound: " + error + ", using the stream for now"); }
        UseStream(Direct.VideoLive && Instance.sound.Checked);
    }

    // Apple's stream is only the backup: it can't silence the phone's speaker, and it follows the phone's volume.
    static bool streamSent, streamKnown;
    static void UseStream(bool on)
    {
        if (!Direct.Ready) { streamKnown = false; return; }
        if (streamKnown && on == streamSent) return;
        streamKnown = true;
        streamSent = on;
        Direct.Send(on ? "a 1" : "a 0");
    }

    public static void Say(string text)
    {
        if (Instance != null) App.Post(() => Instance.message.Text = text);
    }

    LockedPanel()
    {
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96f, 96f);
        Text = "iPhone Locked Panel";
        Font = new Font("Segoe UI", 10f);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        StartPosition = FormStartPosition.CenterScreen;
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

        root.FlowDirection = FlowDirection.TopDown;
        root.WrapContents = false;
        root.AutoSize = true;
        root.Padding = new Padding(10);
        Controls.Add(root);

        Line(status, "");
        status.Font = new Font(Font, FontStyle.Bold);

        Row(askRow);
        ask.Width = 350;
        askRow.Controls.Add(ask);
        var send = Btn("Send", () => Send(ask.Text));
        askRow.Controls.Add(send);
        AcceptButton = send;
        Row(presetRow);
        foreach (var p in Presets) { var words = p; presetRow.Controls.Add(Btn(words, () => Send(words))); }

        var music = new FlowLayoutPanel();
        Row(music);
        music.Controls.Add(Btn("Previous", () => PhoneLink.Command(4)));
        music.Controls.Add(Btn("Play / Pause", () => PhoneLink.Command(2)));
        music.Controls.Add(Btn("Next", () => PhoneLink.Command(3)));
        music.Controls.Add(Btn("Vol -", () => App.WithHid(() => Hid.SendSystem(0xEA))));
        music.Controls.Add(Btn("Vol +", () => App.WithHid(() => Hid.SendSystem(0xE9))));

        var phone = new FlowLayoutPanel();
        Row(phone);
        phone.Controls.Add(Btn("Wake", () => App.WithHid(App.Wake)));
        phone.Controls.Add(Btn("Lock", App.LockKey));
        phone.Controls.Add(Btn("Unlock...", App.Unlock));

        sound.Text = "Play iPhone sound on this laptop while connected";
        sound.AutoSize = true;
        sound.Checked = !File.Exists(SoundOffFile);
        sound.CheckedChanged += (s, e) => {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(SoundOffFile));
                if (sound.Checked) File.Delete(SoundOffFile); else File.WriteAllText(SoundOffFile, "");
            }
            catch (Exception ex) { App.Log("sound setting not saved: " + ex.Message); }
            nextSoundTry = DateTime.MinValue;
        };
        root.Controls.Add(sound);

        Line(new Label(), "Recent notifications (not saved):");
        recent.Width = Wide;
        recent.Height = 110;
        recent.IntegralHeight = false;
        root.Controls.Add(recent);

        Line(message, "");
        message.ForeColor = Color.DimGray;
        message.Height = 42;

        timer.Tick += (s, e) => UpdateStatus();
        VisibleChanged += (s, e) => { timer.Enabled = Visible; if (Visible) UpdateStatus(); };
        FormClosing += (s, e) => { if (e.CloseReason != CloseReason.ApplicationExitCall && e.CloseReason != CloseReason.WindowsShutDown) { e.Cancel = true; Hide(); } };
    }

    void Line(Label l, string text)
    {
        l.Text = text;
        l.Width = Wide;
        l.AutoSize = false;
        l.Height = 24;
        root.Controls.Add(l);
    }

    void Row(FlowLayoutPanel p)
    {
        p.AutoSize = true;
        p.MaximumSize = new Size(Wide + 10, 0);
        p.WrapContents = true;
        p.Margin = new Padding(0, 2, 0, 2);
        root.Controls.Add(p);
    }

    static Button Btn(string text, Action a)
    {
        var b = new Button { Text = text, AutoSize = true, Height = 30 };
        b.Click += (s, e) => a();
        return b;
    }

    void UpdateStatus()
    {
        string link = Hid.Connected ? "Controller on" : "Controller off (starts when needed)";
        string battery = PhoneLink.Battery >= 0 ? "Battery " + PhoneLink.Battery + "%" : "Battery unknown";
        status.Text = battery + "  |  " + link;
    }

    void Send(string text)
    {
        text = text.Trim();
        if (text.Length == 0) return;
        ask.Clear();
        App.AskSiri(text, Say);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x312) { if (m.WParam.ToInt32() == 2) AppPicker.Toggle(); else Toggle(); }
        base.WndProc(ref m);
    }

    protected override void Dispose(bool disposing)
    {
        if (IsHandleCreated) { UnregisterHotKey(Handle, 1); UnregisterHotKey(Handle, 2); }
        PhoneAudio.Off();
        base.Dispose(disposing);
    }
}
