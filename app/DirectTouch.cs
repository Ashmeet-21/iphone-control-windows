// The iPhone's screen, real touches and keys over USB or Wi-Fi through Apple's developer services,
// so AssistiveTouch isn't needed.
// The Python side is ..\touch\bridge.py, kept separate because pymobiledevice3 is GPL-3.0.
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

static class Direct
{
    static readonly string Dir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "touch"));
    static Process bridge;
    static DateTime nextTry = DateTime.MinValue;
    static string lastError = "";
    static readonly System.Collections.Concurrent.BlockingCollection<string> outgoing = new System.Collections.Concurrent.BlockingCollection<string>();

    public static volatile bool Enabled = true;
    public static volatile bool Ready;
    public static volatile bool VideoLive;
    const int GraceSeconds = 25;
    static DateTime lastAlive = DateTime.MinValue;
    static volatile bool everFailed;
    // No USB or Wi-Fi link for a while, so AirPlay and Bluetooth may take over.
    public static bool Failing
    {
        get { return everFailed && !Ready && (DateTime.Now - lastAlive).TotalSeconds > GraceSeconds; }
        set { everFailed = value; }
    }
    public static volatile string Link = "";

    static Direct()
    {
        var writer = new Thread(() => {
            foreach (var line in outgoing.GetConsumingEnumerable())
            {
                try { var b = bridge; if (b != null && !b.HasExited) b.StandardInput.WriteLine(line); } catch { }
            }
        });
        writer.IsBackground = true;
        writer.Start();
    }

    public static void Send(string line) { outgoing.Add(line); }
    public static volatile bool Opened, OpenFailed;
    public static volatile bool Landscape;
    public static volatile bool PictureDark;     // a sleeping phone sends all black

    // Called from the app's timer. Keeps trying, so the phone shows up by itself once it's reachable.
    public static void Tick()
    {
        if (VideoLive && Failing) { VideoLive = false; VideoWindow.Shut(); App.Log("direct: no link, falling back"); }
        bool running = bridge != null && !bridge.HasExited;
        if (Enabled && !running && DateTime.Now >= nextTry) Start();
        else if (!Enabled && running) Stop();
    }

    static void Start()
    {
        nextTry = DateTime.Now.AddSeconds(20);
        string python = Path.Combine(Dir, "venv", "Scripts", "python.exe");
        if (!File.Exists(python)) { Failing = true; Report("touch tool isn't installed"); return; }
        var info = new ProcessStartInfo(python, "-u bridge.py") {
            WorkingDirectory = Dir, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true
        };
        Process p;
        try { p = Process.Start(info); if (p == null) throw new InvalidOperationException("Process.Start returned no process"); }
        catch (Exception ex) { Failing = true; App.Log("direct: couldn't start bridge: " + ex.GetType().Name); App.Say("Couldn't start the iPhone connection tool. Try again in a moment.", 8); return; }
        bridge = p;
        var reader = new Thread(() => {
            try
            {
                string line;
                while ((line = p.StandardOutput.ReadLine()) != null)
                {
                    if (line == "READY") { Ready = true; everFailed = false; lastAlive = DateTime.Now; lastError = ""; App.Log("direct: ready over " + Link); Send("l"); }
                    else if (line == "VIDEO") { VideoLive = true; lastAlive = DateTime.Now; App.Log("direct: picture on"); App.Post(VideoWindow.Open); }
                    else if (line.StartsWith("STAT ")) App.Log("direct: " + line.Substring(5));
                    else if (line.StartsWith("LINK ")) Link = line.Substring(5);
                    else if (line.StartsWith("TURNED ")) App.Log("direct: " + line);
                    else if (line.StartsWith("ORIENT ")) Landscape = line == "ORIENT 1";
                    else if (line.StartsWith("PHOTO")) PhotoWindow.Line(line);
                    else if (line.StartsWith("SEND")) SendWindow.Line(line);
                    else if (line.StartsWith("APPSHARE ")) Apps.ShareArrived(line);
                    else if (line.StartsWith("APP ")) Apps.Arrived(line);
                    else if (line == "APPSDONE") Apps.ListDone();
                    else if (line == "ICONS") Apps.IconsDone();
                    else if (line == "OPENED") Opened = true;
                    else if (line.StartsWith("OPENFAILED")) { OpenFailed = true; App.Log("direct: couldn't open app"); }
                    else if (line.StartsWith("SHOT ")) App.ScreenshotDone(line.Substring(5));
                    else if (line.StartsWith("SHOTFAILED")) { App.Log("direct: screenshot: " + line.Substring(10)); App.Say("Couldn't take a screenshot yet. Try again in a moment.", 6); }
                    else if (line == "RETRY") nextTry = DateTime.Now;
                    else if (line == "MOUNTING") App.Log("direct: loading Apple's developer image");
                    else if (line.StartsWith("ERROR ")) { Failing = true; Report(line.Substring(6)); }
                }
            }
            catch { }
            Ended(p);
        });
        reader.IsBackground = true;
        reader.Start();
    }

    static void Ended(Process p)
    {
        bool wasLive = Ready;
        Ready = false;
        if (wasLive) lastAlive = DateTime.Now;
        if (bridge == p) { everFailed = true; nextTry = wasLive ? DateTime.Now.AddSeconds(1) : nextTry; }
        if (wasLive) { App.Log("direct: link ended"); PhotoWindow.LinkLost(); SendWindow.LinkLost(); }
    }

    static void Report(string error)
    {
        if (error == lastError) return;     // it keeps retrying, so only log changes
        lastError = error;
        App.Log("direct: " + error);
        if (error.Contains("phone or VoIP call"))
            App.Say("The iPhone is on a call, and iOS doesn't allow mirroring during calls. It comes back by itself after the call.", 15);
        else if (error.Contains("not found on Wi-Fi"))
            App.Say("Can't see the iPhone on Wi-Fi. Wake it, and check it's on the same network as this laptop.", 15);
    }

    public static void Stop()
    {
        var p = bridge;
        Ready = false;
        VideoLive = false;
        if (p == null) return;
        try
        {
            if (!p.HasExited)
            {
                outgoing.Add("q");
                if (!p.WaitForExit(5000) && !p.HasExited) p.Kill();
            }
        }
        catch { }
        bridge = null;
        App.Log("direct: off");
    }
}

// Shows frames from the bridge. The phone body and hover handling find it by this title.
class VideoWindow : Form
{
    const string SharedName = "iPhoneControlVideo";
    const int Header = 16;
    static VideoWindow instance;

    MemoryMappedFile shared;
    MemoryMappedViewAccessor view;
    IntPtr pixels;
    Thread poll;
    volatile bool closing;
    volatile bool redraw;
    IntPtr windowHandle;
    volatile int boxWidth, boxHeight;
    Size sentSize;

    public static void Open()
    {
        // A new link means a new bridge, which starts at its default 430x933 picture: tell it the window size again.
        if (instance != null) { instance.sentSize = Size.Empty; instance.SendSize(); return; }
        instance = new VideoWindow();
        instance.Show();
    }

    public static void Shut()
    {
        var w = instance;
        instance = null;
        if (w == null) return;
        w.closing = true;
        w.Hide();
        w.Dispose();
    }

    VideoWindow()
    {
        Text = "AirPlay Video Stream";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        BackColor = Color.Black;
        StartPosition = FormStartPosition.Manual;
        Location = new Point(-2000, -2000);
        Size = new Size(430, 933);
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Opaque, true);
        shared = MemoryMappedFile.OpenExisting(SharedName, MemoryMappedFileRights.Read);
        view = shared.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
        pixels = view.SafeMemoryMappedViewHandle.DangerousGetHandle();
        Resize += (s, e) => SendSize();
        SendSize();
        poll = new Thread(Poll);
        poll.IsBackground = true;
        poll.Start();
    }

    void SendSize()
    {
        boxWidth = ClientSize.Width;
        boxHeight = ClientSize.Height;
        redraw = true;
        if (ClientSize.Width <= 0 || ClientSize.Height <= 0) return;
        // Mac mode shows only the 16:9 middle of the wide phone picture (Draw crops it). The bridge fits the whole
        // picture inside the box, so a box this wide would shrink it to the window's width and Draw would then stretch
        // the middle back up (blurry Mac). A much wider box lets the height decide: the middle arrives at window size.
        var ask = new Size(Shell.MacLook ? ClientSize.Width * 3 : ClientSize.Width, ClientSize.Height);
        if (ask == sentSize) return;
        sentSize = ask;
        Direct.Send("z " + ask.Width + " " + ask.Height);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BitmapHeader
    {
        public int size, width, height;
        public short planes, bits;
        public int compression, imageSize, xPpm, yPpm, used, important;
    }
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] static extern int SetStretchBltMode(IntPtr dc, int mode);
    [DllImport("gdi32.dll")] static extern int StretchDIBits(IntPtr dc, int x, int y, int w, int h, int sx, int sy, int sw, int sh, IntPtr bits, ref BitmapHeader info, uint usage, uint op);
    [DllImport("gdi32.dll")] static extern IntPtr GetStockObject(int id);
    [DllImport("user32.dll")] static extern int FillRect(IntPtr dc, ref Input.RECT r, IntPtr brush);

    // Drawing stays off the main thread: that thread also runs the mouse and keyboard hooks,
    // and Windows silently removes a hook that responds too slowly.
    int lastLook;

    bool LooksBlack()
    {
        int w = Marshal.ReadInt32(pixels, 4), h = Marshal.ReadInt32(pixels, 8);
        if (w <= 0 || h <= 0) return false;
        for (int y = h / 48; y < h; y += h / 24 + 1)
            for (int x = w / 24; x < w; x += w / 12 + 1)
            {
                int bgr = Marshal.ReadInt32(pixels, Header + (y * w + x) * 4);
                if ((bgr & 0xFF) > 12 || ((bgr >> 8) & 0xFF) > 12 || ((bgr >> 16) & 0xFF) > 12) return false;
            }
        return true;
    }

    void Poll()
    {
        int last = 0;
        while (!closing)
        {
            int now = Marshal.ReadInt32(pixels);
            if (now != last || redraw)
            {
                last = now;
                redraw = false;
                Draw();
            }
            if (unchecked(Environment.TickCount - lastLook) > 500)
            {
                lastLook = Environment.TickCount;
                Direct.PictureDark = LooksBlack();
            }
            Thread.Sleep(4);
        }
    }

    void Draw()
    {
        IntPtr hwnd = windowHandle;
        int boxW = boxWidth, boxH = boxHeight;
        if (hwnd == IntPtr.Zero || boxW <= 0 || boxH <= 0) return;
        int fw = Marshal.ReadInt32(pixels, 4), fh = Marshal.ReadInt32(pixels, 8);
        if (fw <= 0 || fh <= 0) return;
        IntPtr dc = GetDC(hwnd);
        if (dc == IntPtr.Zero) return;
        try
        {
            // Fit without stretching.
            int sw = fw, sx = 0;
            if (Shell.MacLook && fw > fh && fh * 16 / 9 < fw) { sw = fh * 16 / 9; sx = (fw - sw) / 2; }
            double scale = Math.Min((double)boxW / sw, (double)boxH / fh);
            int w = (int)Math.Round(sw * scale), h = (int)Math.Round(fh * scale);
            int x = (boxW - w) / 2, y = (boxH - h) / 2;
            var info = new BitmapHeader { size = 40, width = fw, height = -fh, planes = 1, bits = 32 };
            SetStretchBltMode(dc, 3);
            StretchDIBits(dc, x, y, w, h, sx, 0, sw, fh, IntPtr.Add(pixels, Header), ref info, 0, 0x00CC0020);
            if (x > 0 || y > 0)
            {
                var a = new Input.RECT { l = 0, t = 0, r = x > 0 ? x : boxW, b = y > 0 ? y : boxH };
                var b = new Input.RECT { l = x > 0 ? x + w : 0, t = y > 0 ? y + h : 0, r = boxW, b = boxH };
                IntPtr black = GetStockObject(4);
                FillRect(dc, ref a, black);
                FillRect(dc, ref b, black);
            }
        }
        finally { ReleaseDC(hwnd, dc); }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        windowHandle = Handle;
    }

    protected override void OnPaintBackground(PaintEventArgs e) { }

    protected override void OnPaint(PaintEventArgs e) { redraw = true; }

    protected override void Dispose(bool disposing)
    {
        closing = true;
        if (disposing)
        {
            try { if (view != null) view.Dispose(); } catch { }
            try { if (shared != null) shared.Dispose(); } catch { }
        }
        base.Dispose(disposing);
    }
}
