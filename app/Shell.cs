// The Mac-style window: just a phone on the screen, with a bar that appears when you reach for it.
// Move the mouse onto the phone to use it, move it off to leave.
// Window-stacking technique (video window owned by a drawn device body) learned from
// gbulog/pcairplay, MIT licensed. The artwork here is drawn in code, no Apple assets.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

// The device body: a per-pixel transparent window with a soft shadow and side buttons.
class BodyForm : Form
{
    [StructLayout(LayoutKind.Sequential)] struct PT { public int x, y; }
    [StructLayout(LayoutKind.Sequential)] struct SZ { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] struct BLEND { public byte op, flags, alpha, format; }
    [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr h, IntPtr dst, ref PT pos, ref SZ size, IntPtr src, ref PT srcPos, int key, ref BLEND b, int flags);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr o);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);

    protected override CreateParams CreateParams
    {
        get { var p = base.CreateParams; p.ExStyle |= 0x00080000; return p; }
    }

    public static GraphicsPath Rounded(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        float d = radius * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    // pad = room for shadow and buttons, edge = thickness of the frame around the screen
    public void Draw(Rectangle window, int pad, int edge, float screenRadius, float k, bool mac, int deck)
    {
        using (var bmp = new Bitmap(window.Width, window.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var body = new RectangleF(pad, pad, window.Width - pad * 2, window.Height - pad * 2 - deck);
            float radius = screenRadius + edge;
            if (mac) { DrawMacBook(g, body, deck, pad, k); Present(window, bmp); return; }

            // Soft drop shadow
            for (int i = pad - 2; i > 0; i -= 2)
            {
                var s = body; s.Inflate(i, i); s.Offset(0, 3 * k);
                using (var path = Rounded(s, radius + i))
                using (var b = new SolidBrush(Color.FromArgb(Math.Max(2, (pad - i) / 2), 0, 0, 0)))
                    g.FillPath(b, path);
            }

            // Side buttons: action button and volume on the left, power on the right
            Color metal = Color.FromArgb(138, 138, 146);
            Action<float, float, float, bool> button = (y, h, w, left) => {
                var r = new RectangleF(left ? body.Left - w : body.Right - 1, body.Top + y * k, w + 1, h * k);
                using (var path = Rounded(r, 1.5f * k))
                using (var b = new SolidBrush(metal)) g.FillPath(b, path);
            };
            float bw = 4 * k;
            button(120, 28, bw, true);
            button(172, 52, bw, true);
            button(236, 52, bw, true);
            button(190, 84, bw, false);

            // Chassis with a brushed metal rim
            using (var path = Rounded(body, radius))
            {
                using (var b = new SolidBrush(Color.FromArgb(255, 8, 8, 9))) g.FillPath(b, path);
                using (var rim = new LinearGradientBrush(body, Color.FromArgb(168, 168, 174), Color.FromArgb(66, 66, 72), 60f))
                using (var pen = new Pen(rim, 2.2f * k)) g.DrawPath(pen, path);
            }

            Present(window, bmp);
        }
    }

    // A black lid with a thin rim, on a silver base that sticks out a little each side.
    static void DrawMacBook(Graphics g, RectangleF lid, int deck, int pad, float k)
    {
        var whole = new RectangleF(lid.Left - 12 * k, lid.Top, lid.Width + 24 * k, lid.Height + deck);
        for (int i = pad - 2; i > 0; i -= 2)
        {
            var s = whole; s.Inflate(i, i); s.Offset(0, 4 * k);
            using (var path = Rounded(s, 10 * k + i))
            using (var b = new SolidBrush(Color.FromArgb(Math.Max(2, (pad - i) / 2), 0, 0, 0)))
                g.FillPath(b, path);
        }
        using (var path = Rounded(lid, 13 * k))
        {
            using (var b = new SolidBrush(Color.FromArgb(255, 8, 8, 9))) g.FillPath(b, path);
            using (var pen = new Pen(Color.FromArgb(255, 112, 112, 118), 1.6f * k)) g.DrawPath(pen, path);
        }
        var bas = new RectangleF(whole.Left, lid.Bottom - 2 * k, whole.Width, deck + 2 * k);
        using (var path = new GraphicsPath())
        {
            float r = bas.Height * 0.7f, t = 2 * k;
            path.AddLine(bas.Left, bas.Top, bas.Right, bas.Top);
            path.AddLine(bas.Right, bas.Top, bas.Right, bas.Top + t);
            path.AddArc(bas.Right - r * 2, bas.Bottom - r * 2, r * 2, r * 2, 0, 90);
            path.AddArc(bas.Left, bas.Bottom - r * 2, r * 2, r * 2, 90, 90);
            path.CloseFigure();
            using (var b = new LinearGradientBrush(bas, Color.FromArgb(255, 214, 215, 219), Color.FromArgb(255, 122, 123, 128), 90f))
                g.FillPath(b, path);
        }
        float gap = lid.Width * 0.14f;
        var notch = new RectangleF(lid.Left + (lid.Width - gap) / 2, bas.Top, gap, deck * 0.34f);
        using (var path = new GraphicsPath())
        {
            float r = notch.Height;
            path.AddLine(notch.Left, notch.Top, notch.Right, notch.Top);
            path.AddArc(notch.Right - r * 2, notch.Bottom - r * 2, r * 2, r * 2, 0, 90);
            path.AddArc(notch.Left, notch.Bottom - r * 2, r * 2, r * 2, 90, 90);
            path.CloseFigure();
            using (var b = new SolidBrush(Color.FromArgb(255, 150, 151, 156))) g.FillPath(b, path);
        }
    }

    void Present(Rectangle window, Bitmap bmp)
    {
        {
            IntPtr screen = GetDC(IntPtr.Zero), mem = CreateCompatibleDC(screen), hbmp = bmp.GetHbitmap(Color.FromArgb(0)), old = SelectObject(mem, hbmp);
            var pos = new PT { x = window.X, y = window.Y };
            var size = new SZ { cx = window.Width, cy = window.Height };
            var src = new PT();
            var blend = new BLEND { op = 0, flags = 0, alpha = 255, format = 1 };
            UpdateLayeredWindow(Handle, screen, ref pos, ref size, mem, ref src, 0, ref blend, 2);
            SelectObject(mem, old); DeleteObject(hbmp); DeleteDC(mem); ReleaseDC(IntPtr.Zero, screen);
        }
    }
}

// A button that doesn't draw the square focus outline.
static class ButtonLook
{
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
    public static void SetStyle_NoFocusCue(this Button b)
    {
        b.HandleCreated += (s, e) => SendMessage(b.Handle, 0x0127, (IntPtr)0x00010001, IntPtr.Zero);   // WM_CHANGEUISTATE: hide focus
    }
}

static class Shell
{
    [StructLayout(LayoutKind.Sequential)] struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string title);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr h, int i, int v);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] static extern IntPtr SetOwner(IntPtr h, int i, IntPtr v);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] static extern int SetWindowRgn(IntPtr h, IntPtr rgn, bool redraw);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out Input.RECT r);
    [DllImport("gdi32.dll")] static extern IntPtr CreateRoundRectRgn(int l, int t, int r, int b, int w, int h);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point p);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr h, uint flags);

    const string MirrorTitle = "AirPlay Video Stream";
    const double PhoneAspect = 1290.0 / 2796.0;   // iPhone 15 Plus screen

    static BodyForm body;
    static Form bar, placeholder;
    static Label title, message, big;
    static Button connectButton;
    static Label dateLabel, batteryLabel, recentLabel, musicLabel;
    static readonly List<string> recent = new List<string>();

    // Kept in memory only, and gone when the app closes.
    public static void RememberNotification(string app, string head, string text)
    {
        var line = app + ": " + (string.IsNullOrEmpty(head) ? text : head);
        recent.Insert(0, line.Length > 70 ? line.Substring(0, 70) + "..." : line);
        if (recent.Count > 6) recent.RemoveAt(recent.Count - 1);
    }

    static void UpdatePocketScreen()
    {
        if (!placeholder.Visible) return;
        big.Text = DateTime.Now.ToString("h:mm");
        dateLabel.Text = DateTime.Now.ToString("dddd, MMMM d");
        batteryLabel.Text = PhoneLink.Battery >= 0 ? "iPhone battery " + PhoneLink.Battery + "%" : "";
        musicLabel.Text = PhoneLink.NowPlaying;
        recentLabel.Text = recent.Count > 0 ? string.Join("\n\n", recent) : "New notifications will appear here.";
    }
    static NotifyIcon tray;
    static ContextMenuStrip menu;
    static ToolStripMenuItem controller, notifications, awake, pocket, keepDark, nowPlaying, autoLock, lockOnPcLockItem, darkTableItem;
    static readonly string DarkFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "iPhoneControl", "keep-dark.on");
    static readonly string AutoLockFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "iPhoneControl", "auto-lock-minutes.txt");
    static readonly string LockOnPcLockFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "iPhoneControl", "lock-on-pc-lock.on");
    static int autoLockMinutes = 5;
    static bool lockOnPcLock = true, idleLockSent, pcSessionLocked, pcLockSent, sessionSwitchRegistered;
    static bool darkTableMode;

    static void DarkenPhone() { App.WithHid(App.Darkest); App.Log("brightness: lowest"); }

    // iOS doesn't say what the level was, so this returns to about the middle.
    static void BrightenPhone()
    {
        App.WithHid(() => System.Threading.Tasks.Task.Run(async () => {
            for (int i = 0; i < 8; i++) { Hid.SendSystem(0x6F); await System.Threading.Tasks.Task.Delay(60); }
        }));
        App.Log("brightness: middle");
    }

    public static void UnlockPhone()
    {
        awake.Checked = true;
        lastUse = DateTime.Now;
        App.Unlock();
        if (keepDark.Checked) DarkenPhone();
    }

    static float k = 1f;
    static Point anchor;          // top-left of the phone's screen
    static bool hidden, wasCaptured;
    static IntPtr styled = IntPtr.Zero;
    static int savedStyle, savedEx;
    static Size lastSize = Size.Empty, drawnSize = Size.Empty;
    static DateTime lastMirror = DateTime.MinValue, lastUse = DateTime.Now, started = DateTime.Now;
    static int ticks, pulseTicks;

    static int S(int v) { return (int)(v * k); }
    static int Pad { get { return S(30); } }
    static int Edge { get { return S(11); } }
    static int ScreenRadius { get { return MacLook ? S(8) : S(44) * Math.Max(sizePercent, 60) / 100; } }

    static Button BarButton(string glyph, string tip, int x, EventHandler click)
    {
        var b = new Button {
            Text = glyph, Left = x, Top = S(4), Width = S(32), Height = S(28), FlatStyle = FlatStyle.Flat,
            ForeColor = Color.Gainsboro, BackColor = Color.FromArgb(44, 44, 48), Font = new Font("Segoe MDL2 Assets", 10f), TabStop = false
        };
        b.FlatAppearance.BorderSize = 0;
        b.FlatAppearance.MouseOverBackColor = Color.FromArgb(70, 70, 76);
        b.Click += click;
        new ToolTip().SetToolTip(b, tip);
        return b;
    }

    static ToolStripMenuItem Item(string text, Action a)
    {
        var i = new ToolStripMenuItem(text);
        i.Click += (s, e) => a();
        return i;
    }

    static ToolStripMenuItem Toggle(string text, bool on)
    {
        return new ToolStripMenuItem(text) { CheckOnClick = true, Checked = on };
    }

    static ToolStripMenuItem Keyed(string text, string keys, Action a)
    {
        var i = Item(text, a);
        i.ShortcutKeyDisplayString = keys;
        return i;
    }

    public static bool IsShortcut(int vk)
    {
        return vk == 0x31 || vk == 0x32 || vk == 0x33 || vk == 0x30 || vk == 0xBB || vk == 0xBD || vk == 0x6B || vk == 0x6D;
    }

    public static void RunShortcut(int vk)
    {
        switch (vk)
        {
            case 0x31: App.WithHid(() => App.Shortcut(0x0B)); break;     // Home
            case 0x32: App.WithHid(App.AppSwitcher); break;
            case 0x33: App.WithHid(() => App.Shortcut(0x2C)); break;     // Search
            case 0xBB: case 0x6B: Resize(sizePercent + SizeStep); break;
            case 0xBD: case 0x6D: Resize(sizePercent - SizeStep); break;
            case 0x30: Resize(ActualPercent()); break;
        }
    }

    public static void ShowPhone() { App.Post(() => { if (hidden) ShowAll(); }); }

    // ---- Window size and place, kept for next time ----
    const int SizeStep = 10, SizeLeast = 60, SizeMost = 100;
    const int PhonePointsTall = 932;
    static readonly string WindowFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "iPhoneControl", "window.txt");
    static int sizePercent = SizeMost;

    // Mac's Actual Size: one phone point per screen point, or as near as this screen allows.
    static int ActualPercent()
    {
        int most = Screen.FromPoint(anchor).WorkingArea.Height - S(118);
        return S(PhonePointsTall) * 100 / Math.Max(most, 1);
    }

    static void Resize(int percent)
    {
        percent = Math.Max(SizeLeast, Math.Min(SizeMost, percent));
        if (percent == sizePercent) return;
        var old = ScreenSize();
        var mid = new Point(anchor.X + old.Width / 2, anchor.Y + old.Height / 2);
        sizePercent = percent;
        Recenter(mid);
        App.Log("window size: " + percent + "%");
        SaveWindow();
    }

    static void Recenter(Point mid)
    {
        var now = ScreenSize();
        var area = Screen.FromPoint(mid).WorkingArea;
        int m = Edge + S(50);
        anchor = new Point(
            Math.Max(area.Left + Edge, Math.Min(mid.X - now.Width / 2, area.Right - now.Width - Edge)),
            Math.Max(area.Top + m, Math.Min(mid.Y - now.Height / 2, area.Bottom - now.Height - Edge - Deck)));
        Input.Release();
        Layout(true);
    }

    static void SaveWindow()
    {
        try { File.WriteAllText(WindowFile, sizePercent + " " + anchor.X + " " + anchor.Y); } catch { }
    }

    static void LoadWindow()
    {
        try
        {
            var p = File.ReadAllText(WindowFile).Trim().Split(' ');
            sizePercent = Math.Max(SizeLeast, Math.Min(SizeMost, int.Parse(p[0])));
            var place = new Point(int.Parse(p[1]), int.Parse(p[2]));
            // A screen that has since been unplugged mustn't take the phone with it.
            foreach (var s in Screen.AllScreens) if (s.WorkingArea.Contains(place)) anchor = place;
        }
        catch { }
    }

    static void BuildMenu()
    {
        menu = new ContextMenuStrip();
        try {
            int saved;
            if (File.Exists(AutoLockFile) && int.TryParse(File.ReadAllText(AutoLockFile).Trim(), out saved) && (saved == 0 || saved == 1 || saved == 5 || saved == 10 || saved == 15 || saved == 30)) autoLockMinutes = saved;
        } catch { }
        controller = Toggle("Mouse and keyboard control", true);
        notifications = Toggle("Notifications", true);
        awake = Toggle("Keep iPhone awake while the mouse is on it", true);
        pocket = Toggle("Lock iPhone when I leave (1 minute, or when hidden)", false);
        autoLock = new ToolStripMenuItem("Auto-lock iPhone after inactivity");
        foreach (int minutes in new[] { 1, 5, 10, 15, 30, 0 }) {
            int value = minutes;
            string label = minutes == 0 ? "Never" : minutes + (minutes == 1 ? " minute" : " minutes");
            var choice = new ToolStripMenuItem(label) { Checked = autoLockMinutes == minutes, CheckOnClick = false, Tag = minutes };
            choice.Click += (s, e) => SetAutoLockMinutes(value);
            autoLock.DropDownItems.Add(choice);
        }
        try { lockOnPcLock = !File.Exists(LockOnPcLockFile) || File.ReadAllText(LockOnPcLockFile).Trim() == "1"; } catch { lockOnPcLock = true; }
        lockOnPcLockItem = new ToolStripMenuItem("Lock iPhone when this PC locks") { Checked = lockOnPcLock, CheckOnClick = true };
        lockOnPcLockItem.CheckedChanged += (s, e) => {
            lockOnPcLock = lockOnPcLockItem.Checked;
            try { Directory.CreateDirectory(Path.GetDirectoryName(LockOnPcLockFile)); File.WriteAllText(LockOnPcLockFile, lockOnPcLock ? "1" : "0"); } catch { }
        };
        keepDark = Toggle("Keep iPhone screen dark while I use it here", File.Exists(DarkFile));
        keepDark.CheckedChanged += (s, e) => {
            try { if (keepDark.Checked) File.WriteAllText(DarkFile, ""); else File.Delete(DarkFile); } catch { }
            if (keepDark.Checked) DarkenPhone(); else BrightenPhone();
        };
        nowPlaying = new ToolStripMenuItem("Nothing playing") { Enabled = false };

        controller.CheckedChanged += (s, e) => {
            Input.DirectInputOn = controller.Checked;
            App.Say(controller.Checked ? "Mouse and keyboard now control the iPhone." : "Mouse and keyboard no longer control the iPhone. The picture stays on.", 6);
        };
        notifications.CheckedChanged += (s, e) => Ancs.Enabled = notifications.Checked;
        pocket.CheckedChanged += (s, e) => { lastUse = DateTime.Now; App.Log("pocket mode: " + pocket.Checked); };

        var phone = new ToolStripMenuItem("iPhone");
        phone.DropDownItems.Add(Keyed("Home", "Ctrl+1", () => RunShortcut(0x31)));
        phone.DropDownItems.Add(Keyed("App Switcher", "Ctrl+2", () => RunShortcut(0x32)));
        phone.DropDownItems.Add(Keyed("Search", "Ctrl+3", () => RunShortcut(0x33)));
        phone.DropDownItems.Add(new ToolStripSeparator());
        phone.DropDownItems.Add(Item("Lock", LockPhone));
        phone.DropDownItems.Add(Item("Unlock", UnlockPhone));
        darkTableItem = new ToolStripMenuItem("Dark table mode") { CheckOnClick = true };
        darkTableItem.ToolTipText = "The iPhone stays unlocked with its screen at the lowest brightness, so you can use it from here while it lies on the table. It is NOT locked: anyone holding it can use it. It locks for real when Windows locks or after the auto-lock time.";
        darkTableItem.CheckedChanged += (s, e) => { if (darkTableItem.Checked) StartDarkTable(); else StopDarkTable(true); };
        phone.DropDownItems.Add(darkTableItem);
        phone.DropDownItems.Add(Item("Wake", () => { awake.Checked = true; lastUse = DateTime.Now; App.WithHid(App.Wake); App.Say("Waking the iPhone.", 3); }));
        phone.DropDownItems.Add(Item("Dim all the way", () => { App.WithHid(App.Darkest); App.Say("Dimming the iPhone.", 3); }));
        phone.DropDownItems.Add(Item("Brighter", () => { App.WithHid(() => Hid.SendSystem(0x6F)); App.Say("A little brighter.", 3); }));

        var view = new ToolStripMenuItem("View");
        view.DropDownItems.Add(Keyed("Larger", "Ctrl+=", () => RunShortcut(0xBB)));
        view.DropDownItems.Add(Keyed("Actual Size", "Ctrl+0", () => RunShortcut(0x30)));
        view.DropDownItems.Add(Keyed("Smaller", "Ctrl+-", () => RunShortcut(0xBD)));

#if MAC_MODE   // Mac mode is for Henge (macOS running on the phone); left out of the public build
        macItem = Toggle("Mac mode (MacBook screen)", macMode);
        macItem.CheckedChanged += (s, e) => SetMacMode(macItem.Checked);
        view.DropDownItems.Add(new ToolStripSeparator());
        view.DropDownItems.Add(macItem);
#endif

        var sound = new ToolStripMenuItem("Music and volume");
        sound.DropDownItems.Add(nowPlaying);
        sound.DropDownItems.Add(Item("Play / Pause", () => PhoneLink.Command(2)));
        sound.DropDownItems.Add(Item("Next", () => PhoneLink.Command(3)));
        sound.DropDownItems.Add(Item("Previous", () => PhoneLink.Command(4)));
        sound.DropDownItems.Add(new ToolStripSeparator());
        sound.DropDownItems.Add(Item("Volume up", () => App.WithHid(() => Hid.SendSystem(0xE9))));
        sound.DropDownItems.Add(Item("Volume down", () => App.WithHid(() => Hid.SendSystem(0xEA))));
        sound.DropDownItems.Add(Item("Mute", () => { App.WithHid(() => Hid.SendSystem(0xE2)); App.Say("Mute switched.", 3); }));

        var settings = new ToolStripMenuItem("Settings");
        settings.DropDownItems.Add(controller);
        settings.DropDownItems.Add(notifications);
        settings.DropDownItems.Add(awake);
        settings.DropDownItems.Add(pocket);
        settings.DropDownItems.Add(autoLock);
        settings.DropDownItems.Add(lockOnPcLockItem);
        settings.DropDownItems.Add(keepDark);
        menu.Items.Add(Item("Show iPhone", () => {
            ShowAll();
            if (!Direct.VideoLive) App.Say("Looking for your iPhone. Plug in the cable, or keep it on the same Wi-Fi.", 8);
        }));
        menu.Items.Add(Item("Locked phone panel (Ctrl+Alt+I)", LockedPanel.Toggle));
        menu.Items.Add(Item("Open an iPhone app... (Ctrl+Alt+O)", AppPicker.Toggle));
        menu.Items.Add(Item("Screenshot", App.Screenshot));
        menu.Items.Add(Item("Copy photos to this laptop...", PhotoWindow.Toggle));
        menu.Items.Add(Item("Send files to iPhone...", PickFiles));
        menu.Items.Add(Item("Get files from iPhone", () => SendToPhone(null)));
        menu.Items.Add(phone);
        menu.Items.Add(view);
        menu.Items.Add(sound);
        menu.Items.Add(settings);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Item("Quit", () => body.Close()));
    }

    static void PickFiles()
    {
        using (var d = new OpenFileDialog { Multiselect = true, Title = "Send to iPhone" })
            if (d.ShowDialog(body) == DialogResult.OK) SendWindow.Open(d.FileNames);
    }

    public static void SendToPhone(IEnumerable<string> files)
    {
        var url = FileBridge.Open(files);
        if (url == null) { App.Say("Couldn't find your home network.", 8); Local("Couldn't start", "This laptop isn't on a home network right now."); return; }
        Local("Opening on your iPhone", "Keep the iPhone unlocked and on the same Wi-Fi.");
        App.OpenOnPhone(url);
    }

    static void Local(string head, string text)
    {
        App.Post(() => Toast.Show(0, 0, "iPhone Mirroring", head, text, "", ""));
    }

    // ---- Dragging files onto the phone ----
    static Form dropZone;
    static bool leftWasDown, dragBeganOutside;
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);

    static void BuildDropZone()
    {
        dropZone = new Form {
            FormBorderStyle = FormBorderStyle.None, BackColor = Color.FromArgb(10, 60, 130), Opacity = 0.9, ShowInTaskbar = false,
            StartPosition = FormStartPosition.Manual, TopMost = true, AllowDrop = true
        };
        var text = new Label { Dock = DockStyle.Fill, Text = "Drop to send to iPhone", ForeColor = Color.White, Font = new Font("Segoe UI", 15f), TextAlign = ContentAlignment.MiddleCenter, AllowDrop = true };
        dropZone.Controls.Add(text);
        DragEventHandler enter = (s, e) => e.Effect = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        DragEventHandler drop = (s, e) => {
            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            dropZone.Hide();
            // Finish after the drop returns, so Explorer isn't left waiting.
            if (files != null && files.Length > 0) App.Post(() => SendWindow.Open(files));
        };
        foreach (Control c in new Control[] { dropZone, text }) { c.DragEnter += enter; c.DragDrop += drop; }
    }

    static void UpdateDropZone(Rectangle slot)
    {
        bool down = (GetAsyncKeyState(1) & 0x8000) != 0;
        var c = Cursor.Position;
        if (down && !leftWasDown) dragBeganOutside = !slot.Contains(c);
        leftWasDown = down;
        bool show = down && dragBeganOutside && slot.Contains(c) && !hidden && !Input.Captured;
        if (show && !dropZone.Visible)
        {
            dropZone.Bounds = slot;
            SetWindowRgn(dropZone.Handle, CreateRoundRectRgn(0, 0, slot.Width + 1, slot.Height + 1, ScreenRadius * 2, ScreenRadius * 2), true);
            dropZone.Show();
        }
        else if (!down && dropZone.Visible) dropZone.Hide();
    }

    // ---- Turning the phone sideways ----
    // The phone reports which way up it is, through the bridge.
    static bool landscape;

    static void CheckRotation()
    {
        if (Direct.Landscape == landscape) return;
        var old = ScreenSize();
        var mid = new Point(anchor.X + old.Width / 2, anchor.Y + old.Height / 2);
        landscape = !landscape;
        App.Log("rotation: " + (landscape ? "landscape" : "portrait"));
        Recenter(mid);
    }

    public static void LockPhone()
    {
        if (!Hid.Connected) { awake.Checked = false; idleLockSent = false; App.Log("lock requested without an iPhone connection"); App.Say("iPhone isn't connected, so it couldn't be locked.", 5); return; }
        awake.Checked = false;
        idleLockSent = true;
        bool wasDark = darkTableMode;
        if (wasDark) StopDarkTable(false);
        Hid.KeepOn(3); // leave time for the lock press and its release to reach the phone
        if (keepDark.Checked || wasDark) BrightenPhone();   // so it isn't black when next unlocked
        App.LockKey();
        App.Log("locked");
        App.Say("iPhone locked.", 3);
    }

    // iOS won't take input from this app while the phone is locked (only Apple's own Mac
    // mirroring can), so this is the closest thing: the phone stays unlocked with its screen
    // as dark as it goes, kept awake by the app, and locks for real when Windows locks or the
    // app's auto-lock time passes (LockPhone ends this mode).
    static void StartDarkTable()
    {
        if (darkTableMode) return;
        if (!Hid.Connected && !Direct.Ready)
        {
            App.Say("Connect the iPhone first, then turn on dark table mode.", 6);
            darkTableItem.Checked = false;
            return;
        }
        darkTableMode = true;
        idleLockSent = false;
        DarkenPhone();
        App.Log("dark table mode: on");
        App.Say(autoLockMinutes > 0
            ? "Dark table mode: the iPhone stays unlocked with its screen dark. It locks when Windows locks or after " + autoLockMinutes + " min idle."
            : "Dark table mode: the iPhone stays unlocked with its screen dark. Auto-lock is set to Never, so it only locks when Windows locks.", 10);
    }

    static void StopDarkTable(bool brighten)
    {
        if (!darkTableMode) return;
        darkTableMode = false;
        if (darkTableItem.Checked) darkTableItem.Checked = false;   // re-enters with darkTableMode already off
        if (brighten && !keepDark.Checked) BrightenPhone();
        App.Log("dark table mode: off");
    }

    static void SetAutoLockMinutes(int minutes)
    {
        autoLockMinutes = minutes;
        foreach (ToolStripMenuItem choice in autoLock.DropDownItems) choice.Checked = (int)choice.Tag == minutes;
        try { Directory.CreateDirectory(Path.GetDirectoryName(AutoLockFile)); File.WriteAllText(AutoLockFile, minutes.ToString()); } catch { }
        idleLockSent = false;
        App.Log("auto-lock after inactivity: " + (minutes == 0 ? "never" : minutes + " minutes"));
    }

    static bool ReadLastInputIdle(out uint idleMilliseconds)
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf(typeof(LASTINPUTINFO)) };
        if (!GetLastInputInfo(ref info)) { idleMilliseconds = 0; return false; }
        idleMilliseconds = unchecked((uint)Environment.TickCount - info.dwTime);
        // GetLastInputInfo may report a non-monotonic timestamp; don't mistake a future tick for long idleness.
        if (idleMilliseconds > int.MaxValue) idleMilliseconds = 0;
        return true;
    }

    static void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason != SessionSwitchReason.SessionLock && e.Reason != SessionSwitchReason.SessionUnlock) return;
        App.Post(() => {
            if (e.Reason == SessionSwitchReason.SessionUnlock) { pcSessionLocked = false; pcLockSent = false; return; }
            pcSessionLocked = true;
            pcLockSent = false;
            if (lockOnPcLock && Hid.Connected) { pcLockSent = true; LockPhone(); }
            else if (lockOnPcLock) App.Log("PC locked while iPhone was disconnected; will lock when it reconnects");
        });
    }

    static void UpdateAutoLock()
    {
        if (pcSessionLocked && lockOnPcLock && !pcLockSent)
        {
            Hid.KeepOn(30);
            if (Hid.Connected) { pcLockSent = true; LockPhone(); }
        }
        if (autoLockMinutes <= 0) { idleLockSent = false; return; }
        uint idle;
        if (!ReadLastInputIdle(out idle)) return;
        if (idle < (uint)(autoLockMinutes * 60 * 1000)) { idleLockSent = false; return; }
        if (!idleLockSent && Hid.Connected) LockPhone();
    }

    static void ShowAll()
    {
        hidden = false;
        var h = FindWindow(null, MirrorTitle);
        if (h != IntPtr.Zero) ShowWindow(h, 5);
        body.Show();
        drawnSize = Size.Empty;
        Layout(true);
    }

    static void HideAll()
    {
        if (pocket.Checked && awake.Checked && Hid.Connected) LockPhone();
        hidden = true;
        Input.Release();
        var h = FindWindow(null, MirrorTitle);
        if (h != IntPtr.Zero) ShowWindow(h, 0);
        Input.SetMirror(IntPtr.Zero, new Input.RECT());
        placeholder.Hide();
        bar.Hide();
        body.Hide();
    }

    // ---- Mac mode: a Mac running in Henge, shown as a MacBook ----
    // Only while the phone is sideways, which is when Henge's Mac fills the screen.
    static readonly string MacFlag = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "iPhoneControl", "mac-mode.on");
#if MAC_MODE
    static bool macMode = System.IO.File.Exists(MacFlag);
#else
    static bool macMode = false;
#endif
    static ToolStripMenuItem macItem = null;
    public static bool MacLook { get { return macMode && landscape; } }
    static int Deck { get { return MacLook ? S(22) : 0; } }

    public static void SetMacMode(bool on)
    {
        if (on == macMode) return;
        var old = ScreenSize();
        var mid = new Point(anchor.X + old.Width / 2, anchor.Y + old.Height / 2);
        macMode = on;
        if (macItem != null && macItem.Checked != on) macItem.Checked = on;
        try { if (on) System.IO.File.WriteAllText(MacFlag, ""); else System.IO.File.Delete(MacFlag); } catch { }
        App.Log("mac mode: " + (on ? "on" : "off"));
        if (on && !landscape && Direct.Ready) Direct.Send("r left");   // Henge's Mac fills the screen sideways
        Recenter(mid);
    }

    static Size ScreenSize()
    {
        var area = Screen.FromPoint(anchor).WorkingArea;
        int height = area.Height - S(118);
        height = height * sizePercent / 100;
        if (MacLook)
        {
            int macWide = area.Width * 85 / 100 * sizePercent / 100;
            int macTall = macWide * 9 / 16;
            int room = height - Deck;
            if (macTall > room) { macTall = room; macWide = macTall * 16 / 9; }
            return new Size(macWide, macTall);
        }
        if (!landscape) return new Size((int)(height * PhoneAspect), height);
        int wide = area.Width * 75 / 100 * sizePercent / 100;   // big enough to read a Mac in Henge, still leaves some room
        int tall = (int)(wide * PhoneAspect);
        if (tall > height) { tall = height; wide = (int)(height / PhoneAspect); }
        return new Size(wide, tall);
    }

    static Rectangle BodyWindow(Size screen)
    {
        int m = Pad + Edge;
        return new Rectangle(anchor.X - m, anchor.Y - m, screen.Width + m * 2, screen.Height + m * 2 + Deck);
    }

    // The video must sit directly above the phone body, or the body hides it.
    static void KeepVideoAboveBody(IntPtr h)
    {
        const uint Prev = 3;
        for (IntPtr w = GetWindow(h, Prev); w != IntPtr.Zero; w = GetWindow(w, Prev))
        {
            if (w != body.Handle) continue;
            SetWindowPos(h, GetWindow(body.Handle, Prev), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);   // no move, no size, no activate
            return;
        }
    }

    static void Layout(bool force)
    {
        if (hidden) return;
        var size = ScreenSize();
        var win = BodyWindow(size);
        if (force || drawnSize != size) { body.Draw(win, Pad, Edge, ScreenRadius, k, MacLook, Deck); drawnSize = size; }
        else if (body.Location != win.Location) body.Location = win.Location;
        bar.Location = new Point(anchor.X + (size.Width - bar.Width) / 2, anchor.Y - Edge - bar.Height - S(8));

        var h = FindWindow(null, MirrorTitle);
        bool mirror = h != IntPtr.Zero && IsWindowVisible(h);
        var slot = new Rectangle(anchor, size);

        if (!mirror)
        {
            Input.SetMirror(IntPtr.Zero, new Input.RECT());
            if (placeholder.Bounds != slot)
            {
                placeholder.Bounds = slot;
                SetWindowRgn(placeholder.Handle, CreateRoundRectRgn(0, 0, size.Width + 1, size.Height + 1, ScreenRadius * 2, ScreenRadius * 2), true);
            }
            if (!placeholder.Visible) placeholder.Show(body);
            return;
        }
        if (placeholder.Visible) placeholder.Hide();

        if (h != styled)
        {
            // Turn UxPlay's plain video window into the phone's screen.
            savedStyle = GetWindowLong(h, -16);
            savedEx = GetWindowLong(h, -20);
            SetWindowLong(h, -16, savedStyle & ~(0x00C00000 | 0x00040000 | 0x00020000 | 0x00010000 | 0x00080000));
            SetWindowLong(h, -20, (savedEx | 0x00000080) & ~0x00040000);
            SetOwner(h, -8, body.Handle);
            styled = h;
            lastSize = Size.Empty;
        }
        Input.RECT now;
        GetWindowRect(h, out now);
        bool moved = now.l != anchor.X || now.t != anchor.Y || now.r - now.l != size.Width || now.b - now.t != size.Height;
        if (moved || lastSize != size || force)
        {
            SetWindowPos(h, IntPtr.Zero, anchor.X, anchor.Y, size.Width, size.Height, 0x0004 | 0x0010 | 0x0020 | 0x0040);
            SetWindowRgn(h, CreateRoundRectRgn(0, 0, size.Width + 1, size.Height + 1, ScreenRadius * 2, ScreenRadius * 2), true);
            lastSize = size;
        }
        KeepVideoAboveBody(h);
        Input.SetMirror(h, new Input.RECT { l = anchor.X, t = anchor.Y, r = anchor.X + size.Width, b = anchor.Y + size.Height });
    }

    // The bar stays out of the way until the pointer goes near the top of the phone.
    static void UpdateBar(bool open)
    {
        if (hidden) return;
        var c = Cursor.Position;
        var zone = bar.Bounds;
        zone.Inflate(S(90), S(26));
        bool show = !open || menu.Visible || (!Input.Captured && zone.Contains(c));
        if (show && !bar.Visible) bar.Show(body);
        else if (!show && bar.Visible) bar.Hide();
    }

    static void Tick()
    {
        var h = FindWindow(null, MirrorTitle);
        bool open = h != IntPtr.Zero && IsWindowVisible(h);
        if (hidden && h != IntPtr.Zero && h != styled) { ShowAll(); open = true; }   // mirroring started from the phone
        if (open) lastMirror = DateTime.Now;
        bool mirroring = (DateTime.Now - lastMirror).TotalSeconds < 5;
        Direct.Tick();
        LockedPanel.FollowConnection();
        bool want = (DateTime.Now < Hid.KeepUntil && !Direct.Ready) || DateTime.Now < Hid.BluetoothUntil || MacLook;   // Mac mode: keys reach Henge's Mac only over Bluetooth
        if (want && !Hid.Running) Hid.Start();
        else if (!want && Hid.Running && !Input.Captured) { Hid.Stop(); Ancs.ResetLink(); }

        Ancs.Tick();
#if DRIVE   // scripted test steps from %APPDATA%\iPhoneControl\drive.in; developer builds only
        Drive.Tick();
#endif
        // While the mouse is on the phone: wake it if it has gone to sleep, otherwise a nudge every 20 seconds so it stays on.
        Layout(false);
        UpdateBar(open);
        if (open && Hid.Connected && !Calibrate.Running && !PointerMode.Exact && File.Exists(Calibrate.RequestFile))
        {
            try { File.Delete(Calibrate.RequestFile); } catch { }
            Input.Release();
            Calibrate.Start(h, new Rectangle(anchor, ScreenSize()));
        }
        var phoneSize = ScreenSize();
        var phoneSlot = new Rectangle(anchor, phoneSize);
        UpdateDropZone(phoneSlot);
        if (open && !hidden && !Calibrate.Running) CheckRotation();
        Input.Watchdog();
        Input.CheckHook();

        bool onPhone = Input.Captured || Input.DirectInside;
        if ((awake.Checked && onPhone) || darkTableMode)   // dark table mode keeps it from auto-locking (a pulse every 20 s)
        {
            pulseTicks++;
            if (Input.NothingHeld && Hid.Connected && (pulseTicks >= 80 || (pulseTicks % 8 == 0 && Direct.PictureDark))) { pulseTicks = 0; Hid.Pulse(); }
        }
        else pulseTicks = 0;
        if (wasCaptured && !onPhone) lastUse = DateTime.Now;
        wasCaptured = onPhone;
        if (onPhone) lastUse = DateTime.Now;
        if (pocket.Checked && awake.Checked && !onPhone && Hid.Connected && (DateTime.Now - lastUse).TotalSeconds > 60) LockPhone();

        // A tiny nudge every 20 seconds counts as activity, so the phone doesn't auto-lock.
        if (onPhone && ++ticks >= 80)
        {
            ticks = 0;
            if (awake.Checked && !Direct.Ready && Hid.Connected && open && !Calibrate.Running && Input.NothingHeld) { Hid.AddMove(1, 0); System.Threading.Tasks.Task.Delay(120).ContinueWith(t => Hid.AddMove(-1, 0)); }
        }
        else if (!onPhone) ticks = 0;

        UpdateAutoLock();

        // UxPlay's own settings window isn't part of the experience.

        string pct = PhoneLink.Battery >= 0 ? "  " + PhoneLink.Battery + "%" : "";
        title.Text = "iPhone" + pct;
        title.ForeColor = PhoneLink.Battery >= 0 && PhoneLink.Battery <= 20 ? Color.Salmon : Color.Gainsboro;
        nowPlaying.Text = PhoneLink.NowPlaying;
        UpdatePocketScreen();
        connectButton.Visible = false;

        if (DateTime.Now < App.NoticeUntil) message.Text = App.Notice;
        else message.Text = "Looking for your iPhone. Plug in the cable, or keep it on the same Wi-Fi as this laptop.";
    }

    static void RestoreVideoWindow()
    {
        var h = FindWindow(null, MirrorTitle);
        if (h == IntPtr.Zero || h != styled) return;
        SetOwner(h, -8, IntPtr.Zero);
        SetWindowRgn(h, IntPtr.Zero, true);
        SetWindowLong(h, -16, savedStyle);
        SetWindowLong(h, -20, savedEx);
        SetWindowPos(h, IntPtr.Zero, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0004 | 0x0010 | 0x0020);
    }

    public static void Run()
    {
        using (var g = Graphics.FromHwnd(IntPtr.Zero)) k = g.DpiX / 96f;
        BuildMenu();

        var area = Screen.PrimaryScreen.WorkingArea;
        anchor = new Point(0, area.Top + S(64));
        anchor.X = area.Left + (area.Width - ScreenSize().Width) / 2;
        LoadWindow();

        body = new BodyForm {
            Text = "iPhone Mirroring", FormBorderStyle = FormBorderStyle.None,
            StartPosition = FormStartPosition.Manual, ShowInTaskbar = true
        };
        try { body.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

        placeholder = new Form { FormBorderStyle = FormBorderStyle.None, BackColor = Color.Black, ShowInTaskbar = false, StartPosition = FormStartPosition.Manual };
        big = new Label { Text = "iPhone", ForeColor = Color.White, BackColor = Color.Black, Font = new Font("Segoe UI Light", 44f), TextAlign = ContentAlignment.MiddleCenter };
        message = new Label { ForeColor = Color.Silver, BackColor = Color.Black, Font = new Font("Segoe UI", 10f), TextAlign = ContentAlignment.TopCenter };
        var connect = new Button { Text = "Connect", ForeColor = Color.White, BackColor = Color.FromArgb(10, 110, 230), FlatStyle = FlatStyle.Flat, Font = new Font("Segoe UI", 10.5f) };
        connect.FlatAppearance.BorderSize = 0;
        connect.FlatAppearance.BorderColor = Color.FromArgb(10, 110, 230);
        connect.TabStop = false;
        connect.SetStyle_NoFocusCue();
        connect.Click += (s, e) => App.ShowIPhone();
        connectButton = connect;
        placeholder.Controls.AddRange(new Control[] { big, message, connect });
        // The Pocket Screen: live details that reach the laptop over Bluetooth, even with the phone locked.
        dateLabel = new Label { ForeColor = Color.Silver, BackColor = Color.Black, Font = new Font("Segoe UI", 12f), TextAlign = ContentAlignment.MiddleCenter };
        batteryLabel = new Label { ForeColor = Color.Silver, BackColor = Color.Black, Font = new Font("Segoe UI", 10f), TextAlign = ContentAlignment.MiddleCenter };
        recentLabel = new Label { ForeColor = Color.Gainsboro, BackColor = Color.FromArgb(24, 24, 27), Font = new Font("Segoe UI", 10f), Padding = new Padding(S(10)), AutoEllipsis = true };
        musicLabel = new Label { ForeColor = Color.White, BackColor = Color.Black, Font = new Font("Segoe UI", 10f), TextAlign = ContentAlignment.MiddleCenter, AutoEllipsis = true };
        Func<string, byte, Button> mediaButton = (glyph, command) => {
            var b = new Button { Text = glyph, ForeColor = Color.White, BackColor = Color.FromArgb(38, 38, 42), FlatStyle = FlatStyle.Flat, Font = new Font("Segoe MDL2 Assets", 12f), TabStop = false };
            b.FlatAppearance.BorderSize = 0;
            b.Click += (s, e) => PhoneLink.Command(command);
            return b;
        };
        var prev = mediaButton("\uE892", 4);
        var play = mediaButton("\uE768", 2);
        var next = mediaButton("\uE893", 3);
        placeholder.Controls.AddRange(new Control[] { dateLabel, batteryLabel, recentLabel, musicLabel, prev, play, next });
        placeholder.Resize += (s, e) => {
            int w = placeholder.ClientSize.Width, h = placeholder.ClientSize.Height, m = S(24);
            big.SetBounds(m, S(44), w - m * 2, S(84));
            dateLabel.SetBounds(m, S(128), w - m * 2, S(28));
            batteryLabel.SetBounds(m, S(156), w - m * 2, S(24));
            recentLabel.SetBounds(m, S(194), w - m * 2, h - S(194) - S(308));
            musicLabel.SetBounds(m, h - S(304), w - m * 2, S(26));
            int mw = S(56), my = h - S(274);
            prev.SetBounds(w / 2 - mw * 3 / 2 - S(6), my, mw, S(38));
            play.SetBounds(w / 2 - mw / 2, my, mw, S(38));
            next.SetBounds(w / 2 + mw / 2 + S(6), my, mw, S(38));
            message.SetBounds(m, h - S(224), w - m * 2, S(92));
            connect.SetBounds((w - S(150)) / 2, h - S(122), S(150), S(40));
            SetWindowRgn(connect.Handle, CreateRoundRectRgn(0, 0, S(150) + 1, S(40) + 1, S(40), S(40)), true);
        };

        bar = new Form {
            FormBorderStyle = FormBorderStyle.None, BackColor = Color.FromArgb(44, 44, 48), ShowInTaskbar = false,
            StartPosition = FormStartPosition.Manual, Size = new Size(S(318), S(36))
        };
        title = new Label { Left = S(12), Top = 0, Width = S(92), Height = S(36), ForeColor = Color.Gainsboro, Font = new Font("Segoe UI", 9.5f), TextAlign = ContentAlignment.MiddleLeft, Text = "iPhone" };
        bool dragging = false; Point grab = Point.Empty;
        MouseEventHandler down = (s, e) => { dragging = true; grab = Cursor.Position; };
        MouseEventHandler move = (s, e) => {
            if (!dragging) return;
            var c = Cursor.Position;
            anchor.Offset(c.X - grab.X, c.Y - grab.Y);
            grab = c;
            Layout(false);
        };
        MouseEventHandler up = (s, e) => { if (dragging) SaveWindow(); dragging = false; };
        foreach (Control c in new Control[] { bar, title }) { c.MouseDown += down; c.MouseMove += move; c.MouseUp += up; }
        Button more = null;
        bar.Controls.Add(title);
        bar.Controls.Add(BarButton("\uE80F", "Home", S(106), (s, e) => App.WithHid(() => App.Shortcut(0x0B))));
        bar.Controls.Add(BarButton("\uE7C4", "App Switcher", S(140), (s, e) => App.WithHid(App.AppSwitcher)));
        bar.Controls.Add(BarButton("\uE785", "Unlock", S(174), (s, e) => UnlockPhone()));
        bar.Controls.Add(BarButton("\uE72E", "Lock", S(208), (s, e) => LockPhone()));
        more = BarButton("\uE712", "Menu", S(242), (s, e) => menu.Show(more, new Point(0, more.Height)));
        bar.Controls.Add(more);
        bar.Controls.Add(BarButton("\uE711", "Hide (stays in the system tray)", S(276), (s, e) => HideAll()));
        bar.HandleCreated += (s, e) => SetWindowRgn(bar.Handle, CreateRoundRectRgn(0, 0, bar.Width + 1, bar.Height + 1, S(16), S(16)), true);

        LockedPanel.Create();
        tray = new NotifyIcon { Text = "iPhone Mirroring", Visible = true, ContextMenuStrip = menu };
        try { tray.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { tray.Icon = SystemIcons.Application; }
        tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) ShowAll(); };

        App.MainForm = body;
        BuildDropZone();
        FileBridge.Log = App.Log;
        FileBridge.Notify = Local;
        FileBridge.SetClipboard = text => App.Post(() => { try { Clipboard.SetText(text); } catch { } });
        if (string.IsNullOrEmpty(Hid.DeviceId)) Hid.KeepOn(120);
        var timer = new Timer { Interval = 250 };
        timer.Tick += (s, e) => Tick();
        body.Shown += (s, e) => {
            if (!sessionSwitchRegistered) { SystemEvents.SessionSwitch += OnSessionSwitch; sessionSwitchRegistered = true; }
            Input.Install();
            Layout(true);
            timer.Start();
        };
        body.FormClosing += (s, e) => {
            timer.Stop();
            if (sessionSwitchRegistered) { SystemEvents.SessionSwitch -= OnSessionSwitch; sessionSwitchRegistered = false; }
            SaveWindow();
            if (pocket.Checked && awake.Checked && Hid.Connected) { LockPhone(); System.Threading.Thread.Sleep(700); }   // lets the hold finish
            Input.Release();
            Input.Uninstall();
            Hid.Stop();
            Direct.Stop();
            VideoWindow.Shut();
            PhoneAudio.Off();
            Ancs.Stop();
            FileBridge.Close();
            RestoreVideoWindow();
            tray.Visible = false;
            tray.Dispose();
        };
        Application.Run(body);
    }
}
