// The iPhone's apps on the laptop: real names and icons for notifications, and a search box that opens any app.
// The list comes from the bridge and is kept in %APPDATA%\iPhoneControl so it's ready before the phone connects.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

static class Apps
{
    static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "iPhoneControl");
    static readonly string ListFile = Path.Combine(Dir, "apps.txt");
    static readonly string IconDir = Path.Combine(Dir, "icons");
    static readonly string ShareFile = Path.Combine(Dir, "apps-share.txt");
    // These accept files but aren't places anyone would send a document.
    static readonly HashSet<string> NotDestinations = new HashSet<string> {
        "com.apple.Fitness", "com.hdfcbank.ios.now", "com.jio.jiomart", "com.tatadigital.tcp", "io.tailscale.ipn.ios", "com.crystalnix.ServerAuditor"
    };
    static HashSet<string> sharing = new HashSet<string>(), sharingArriving = new HashSet<string>();
    static readonly object gate = new object();
    static SortedDictionary<string, string> names;     // bundle id -> name
    static SortedDictionary<string, string> arriving = new SortedDictionary<string, string>();
    static readonly Dictionary<string, Image> icons = new Dictionary<string, Image>();

    static void Load()
    {
        if (names != null) return;
        names = new SortedDictionary<string, string>();
        try { sharing = new HashSet<string>(File.ReadAllLines(ShareFile)); } catch { }
        try
        {
            foreach (var line in File.ReadAllLines(ListFile, Encoding.UTF8))
            {
                int tab = line.IndexOf('\t');
                if (tab > 0) names[line.Substring(0, tab)] = line.Substring(tab + 1);
            }
        }
        catch { }
    }

    // "APP <bundle> <name in base64>", from the bridge's reader thread.
    public static void Arrived(string line)
    {
        var p = line.Split(' ');
        if (p.Length != 3) return;
        try { lock (gate) arriving[p[1]] = Encoding.UTF8.GetString(Convert.FromBase64String(p[2])); }
        catch { }
    }

    public static void ShareArrived(string line)
    {
        lock (gate) sharingArriving.Add(line.Substring(9));
    }

    // Apps that can receive files, by name.
    public static List<KeyValuePair<string, string>> Destinations()
    {
        lock (gate)
        {
            Load();
            return names.Where(a => sharing.Contains(a.Key) && !NotDestinations.Contains(a.Key))
                .OrderBy(a => a.Value, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
    }

    public static void ListDone()
    {
        lock (gate)
        {
            if (arriving.Count == 0) return;
            sharing = sharingArriving;
            sharingArriving = new HashSet<string>();
            try { File.WriteAllLines(ShareFile, sharing); } catch { }
            names = arriving;
            arriving = new SortedDictionary<string, string>();
            try { File.WriteAllLines(ListFile, names.Select(a => a.Key + "\t" + a.Value), Encoding.UTF8); } catch { }
            App.Log("apps: " + names.Count + " listed");
        }
    }

    public static void IconsDone()
    {
        App.Post(() => {
            icons.Clear();
            AppPicker.Repaint();
        });
    }

    public static string NameFor(string bundle)
    {
        lock (gate)
        {
            Load();
            string name;
            return bundle != null && names.TryGetValue(bundle, out name) ? name : null;
        }
    }

    public static List<KeyValuePair<string, string>> All()
    {
        lock (gate)
        {
            Load();
            return names.OrderBy(a => a.Value, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
    }

    // UI thread only.
    public static Image IconFor(string bundle)
    {
        if (string.IsNullOrEmpty(bundle)) return null;
        Image image;
        if (icons.TryGetValue(bundle, out image)) return image;
        try
        {
            var file = Path.Combine(IconDir, bundle + ".png");
            if (File.Exists(file)) using (var data = new MemoryStream(File.ReadAllBytes(file))) using (var loaded = Image.FromStream(data)) image = new Bitmap(loaded);
        }
        catch { image = null; }
        icons[bundle] = image;
        return image;
    }

    public static void Open(string bundle)
    {
        if (string.IsNullOrEmpty(bundle)) return;
        Shell.ShowPhone();
        if (!Direct.Ready) { App.Say("iPhone isn't connected. Plug in the cable, or keep it on the same Wi-Fi.", 8); return; }
        Hid.Pulse();
        Task.Run(async () => {
            Direct.Opened = Direct.OpenFailed = false;
            Direct.Send("o " + bundle);
            for (int i = 0; i < 80 && !Direct.Opened && !Direct.OpenFailed; i++) await Task.Delay(100);
            if (!Direct.Opened) App.Say("Couldn't open that app. Unlock the iPhone and try again.", 8);
        });
    }
}

// Type a few letters, press Enter, and the app opens in the phone window.
class AppPicker : Form
{
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

    // A lone Alt tap is the documented way to be allowed to take the foreground.
    void TakeFocus()
    {
        keybd_event(0xA4, 0, 0, UIntPtr.Zero);
        keybd_event(0xA4, 0, 2, UIntPtr.Zero);
        SetForegroundWindow(Handle);
        search.Focus();
        var giveUp = new Timer { Interval = 400 };
        giveUp.Tick += (s, e) => { giveUp.Stop(); giveUp.Dispose(); if (!IsDisposed && !ContainsFocus) Close(); };
        giveUp.Start();
    }

    static AppPicker instance;
    readonly TextBox search = new TextBox();
    readonly ListBox list = new ListBox();
    readonly Label empty = new Label();
    List<KeyValuePair<string, string>> all;
    float k = 1f;
    int holderWidth { get { return S(444); } }

    int S(int v) { return (int)(v * k); }

    public static void Toggle()
    {
        if (instance != null && !instance.IsDisposed && instance.Visible) { instance.Close(); return; }
        Direct.Send("l");     // picks up apps installed since the last connection
        instance = new AppPicker();
        instance.Show();
        instance.Activate();
        SetForegroundWindow(instance.Handle);
        instance.search.Focus();
        // Windows can refuse focus when another app is in front. Without focus it could never close by itself.
        var check = new Timer { Interval = 400 };
        var opened = instance;
        check.Tick += (s, e) => {
            check.Stop();
            check.Dispose();
            if (!opened.IsDisposed && !opened.ContainsFocus) opened.TakeFocus();
        };
        check.Start();
    }

    public static void Repaint()
    {
        if (instance != null && !instance.IsDisposed && instance.Visible) instance.list.Invalidate();
    }

    AppPicker()
    {
        using (var g = Graphics.FromHwnd(IntPtr.Zero)) k = g.DpiX / 96f;
        Text = "Open an iPhone app";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.FromArgb(32, 32, 36);
        ClientSize = new Size(S(460), S(404));
        using (var shape = BodyForm.Rounded(new RectangleF(0, 0, Width, Height), S(14))) Region = new Region(shape);
        var area = Screen.PrimaryScreen.WorkingArea;
        Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + (area.Height - Height) / 3);

        search.SetBounds(S(16), S(14), S(428), S(30));
        search.BorderStyle = BorderStyle.None;
        search.BackColor = BackColor;
        search.ForeColor = Color.White;
        search.Font = new Font("Segoe UI", 15f);
        search.TextChanged += (s, e) => Filter();
        search.KeyDown += SearchKey;

        // The list is a little wider than its holder, which hides the bright Windows scrollbar. The wheel still works.
        var holder = new Panel { Left = S(8), Top = S(54), Width = S(444), Height = S(342) };
        holder.Controls.Add(list);
        list.SetBounds(0, 0, holder.Width + SystemInformation.VerticalScrollBarWidth, holder.Height);
        list.Font = new Font("Segoe UI", 11f);
        list.BorderStyle = BorderStyle.None;
        list.BackColor = BackColor;
        list.DrawMode = DrawMode.OwnerDrawFixed;
        list.ItemHeight = S(42);
        list.IntegralHeight = false;
        list.DrawItem += DrawRow;
        list.MouseClick += (s, e) => { if (list.IndexFromPoint(e.Location) >= 0) Choose(); };
        list.MouseMove += (s, e) => { int i = list.IndexFromPoint(e.Location); if (i >= 0 && i != list.SelectedIndex) list.SelectedIndex = i; };

        empty.SetBounds(S(16), S(90), S(428), S(60));
        empty.ForeColor = Color.Silver;
        empty.Font = new Font("Segoe UI", 10.5f);
        empty.TextAlign = ContentAlignment.TopCenter;

        Controls.AddRange(new Control[] { search, empty, holder });
        Deactivate += (s, e) => Close();
        all = Apps.All();
        Filter();
    }

    void Filter()
    {
        var words = search.Text.Trim();
        list.BeginUpdate();
        list.Items.Clear();
        foreach (var a in all)
            if (words.Length == 0 || a.Value.IndexOf(words, StringComparison.CurrentCultureIgnoreCase) >= 0) list.Items.Add(a);
        list.EndUpdate();
        // Names that start with the search go first, so Enter opens what you meant.
        if (list.Items.Count > 0)
        {
            int best = 0;
            for (int i = 0; i < list.Items.Count; i++)
                if (((KeyValuePair<string, string>)list.Items[i]).Value.StartsWith(words, StringComparison.CurrentCultureIgnoreCase)) { best = i; break; }
            list.SelectedIndex = best;
        }
        bool any = list.Items.Count > 0;
        list.Visible = any;
        empty.Visible = !any;
        empty.Text = all.Count == 0 ? "Connect the iPhone once so its apps can be listed." : "No app with that name.";
    }

    void SearchKey(object sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; Close(); }
        else if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; Choose(); }
        else if (e.KeyCode == Keys.Down && list.SelectedIndex < list.Items.Count - 1) { e.Handled = true; list.SelectedIndex++; }
        else if (e.KeyCode == Keys.Up && list.SelectedIndex > 0) { e.Handled = true; list.SelectedIndex--; }
    }

    void Choose()
    {
        if (list.SelectedIndex < 0) return;
        var bundle = ((KeyValuePair<string, string>)list.SelectedItem).Key;
        Close();
        Apps.Open(bundle);
    }

    void DrawRow(object sender, DrawItemEventArgs e)
    {
        if (e.Index < 0) return;
        var a = (KeyValuePair<string, string>)list.Items[e.Index];
        bool picked = (e.State & DrawItemState.Selected) != 0;
        using (var back = new SolidBrush(picked ? Color.FromArgb(10, 100, 215) : BackColor)) e.Graphics.FillRectangle(back, e.Bounds);
        int size = S(32), x = e.Bounds.Left + S(8), y = e.Bounds.Top + (e.Bounds.Height - size) / 2;
        var icon = Apps.IconFor(a.Key);
        if (icon != null)
        {
            e.Graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            e.Graphics.DrawImage(icon, x, y, size, size);
        }
        var text = new Rectangle(x + size + S(10), e.Bounds.Top, holderWidth - x - size - S(18), e.Bounds.Height);
        TextRenderer.DrawText(e.Graphics, a.Value, list.Font, text, Color.White, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }
}
