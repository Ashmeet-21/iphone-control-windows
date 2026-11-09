// Copying photos from the iPhone to this laptop, over the bridge's USB or Wi-Fi link.
// Nothing copies until the person chooses how many and where. File names are never logged.
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;

class PhotoWindow : Form
{
    static PhotoWindow open;
    static readonly string FolderFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "iPhoneControl", "photo-folder.txt");

    readonly ComboBox how = new ComboBox();
    readonly Label place = new Label(), status = new Label();
    readonly Button change = new Button(), go = new Button(), openFolder = new Button();
    readonly ProgressBar bar = new ProgressBar();
    string folder;
    bool running;

    static readonly string[] Labels = { "Latest 20", "Latest 50", "Latest 200", "Everything not copied yet" };
    static readonly string[] Codes = { "20", "50", "200", "new" };

    public static void Toggle()
    {
        if (open != null && !open.IsDisposed) { open.Activate(); return; }
        open = new PhotoWindow();
        open.Show();
        open.Activate();
    }

    PhotoWindow()
    {
        float k;
        using (var g = Graphics.FromHwnd(IntPtr.Zero)) k = g.DpiX / 96f;
        Func<int, int> S = v => (int)(v * k);
        Text = "Copy photos from iPhone";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;
        Font = new Font("Segoe UI", 10f);
        ClientSize = new Size(S(460), S(236));

        folder = LoadFolder();
        how.DropDownStyle = ComboBoxStyle.DropDownList;
        how.Items.AddRange(Labels);
        how.SelectedIndex = 0;
        how.SetBounds(S(16), S(16), S(428), S(28));

        place.SetBounds(S(16), S(56), S(340), S(44));
        place.AutoEllipsis = true;
        change.Text = "Change...";
        change.SetBounds(S(360), S(58), S(84), S(30));
        change.Click += (s, e) => PickFolder();

        bar.SetBounds(S(16), S(108), S(428), S(18));
        status.SetBounds(S(16), S(132), S(428), S(50));
        status.Text = "Photos already on this laptop are skipped.";

        go.Text = "Copy";
        go.SetBounds(S(344), S(192), S(100), S(32));
        go.Click += (s, e) => { if (running) Direct.Send("Pc"); else Start(); };
        openFolder.Text = "Open folder";
        openFolder.SetBounds(S(226), S(192), S(110), S(32));
        openFolder.Click += (s, e) => { try { Directory.CreateDirectory(folder); Process.Start("explorer.exe", "\"" + folder + "\""); } catch (Exception ex) { App.Log("photos: can't open folder: " + ex.GetType().Name); } };

        Controls.AddRange(new Control[] { how, place, change, bar, status, go, openFolder });
        AcceptButton = go;
        ShowFolder();
        FormClosing += (s, e) => { if (running) Direct.Send("Pc"); };
    }

    static string LoadFolder()
    {
        try { var saved = File.ReadAllText(FolderFile, Encoding.UTF8).Trim(); if (saved.Length > 0) return saved; } catch { }
        // Not the Pictures folder: on this laptop OneDrive owns it, and phone photos shouldn't upload unasked.
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "iPhone Photos");
    }

    void ShowFolder() { place.Text = "Save to: " + folder; }

    void PickFolder()
    {
        using (var d = new FolderBrowserDialog { SelectedPath = Directory.Exists(folder) ? folder : Environment.GetFolderPath(Environment.SpecialFolder.MyPictures) })
        {
            if (d.ShowDialog(this) != DialogResult.OK) return;
            folder = d.SelectedPath;
            ShowFolder();
            try { File.WriteAllText(FolderFile, folder, Encoding.UTF8); } catch { }
        }
    }

    void Start()
    {
        if (!Direct.Ready) { status.Text = "iPhone isn't connected. Plug in the cable, or keep it on the same Wi-Fi."; return; }
        SetRunning(true);
        bar.Value = 0;
        status.Text = "Looking through the camera roll...";
        App.Log("photos: copy started (" + Codes[how.SelectedIndex] + ")");
        Direct.Send("P " + Codes[how.SelectedIndex] + " " + Convert.ToBase64String(Encoding.UTF8.GetBytes(folder)));
    }

    void SetRunning(bool on)
    {
        running = on;
        go.Text = on ? "Cancel" : "Copy";
        how.Enabled = change.Enabled = !on;
    }

    static string FormatSize(long bytes)
    {
        return bytes >= 1L << 30 ? (bytes / (double)(1L << 30)).ToString("0.0") + " GB" : (bytes / (double)(1 << 20)).ToString("0") + " MB";
    }

    // The three calls below come from the bridge's reader thread.
    public static void Line(string line)
    {
        var p = line.Split(' ');
        App.Post(() => { if (open != null && !open.IsDisposed) open.Handle_(p); else if (p[0] != "PHOTOS") Report(p); });
    }

    public static void LinkLost()
    {
        App.Post(() => {
            if (open == null || open.IsDisposed || !open.running) return;
            open.SetRunning(false);
            open.status.Text = "The connection to the iPhone was lost, so the copy stopped. Files already finished are safe. Copy again to pick up the rest.";
            App.Log("photos: link lost during copy");
        });
    }

    static void Report(string[] p) { App.Log("photos: " + string.Join(" ", p)); }

    void Handle_(string[] p)
    {
        if (p[0] == "PHOTOS")
        {
            long done = long.Parse(p[3]), total = long.Parse(p[4]);
            int files = int.Parse(p[2]);
            if (files == 0) return;
            bar.Value = total > 0 ? (int)Math.Min(100, done * 100 / total) : 100;
            status.Text = "Copying " + Math.Min(int.Parse(p[1]) + 1, files) + " of " + files + "  (" + FormatSize(done) + " of " + FormatSize(total) + ")";
            return;
        }
        SetRunning(false);
        Report(p);
        if (p[0] == "PHOTOSFAILED")
        {
            status.Text = p[1] == "space"
                ? "Not enough room: needs " + FormatSize(long.Parse(p[2])) + " but only " + FormatSize(long.Parse(p[3])) + " is free. Pick a smaller amount or another folder."
                : p[1] == "folder" ? "Couldn't use that folder. Pick another one."
                : "Couldn't read the camera roll. Unlock the iPhone and try again.";
            return;
        }
        int copied = int.Parse(p[1]), skipped = int.Parse(p[2]), failed = int.Parse(p[3]);
        string result = copied + " copied, " + skipped + " already here";
        if (failed > 0) result += ", " + failed + " failed";
        if (p[4] == "cancelled") result = "Cancelled. " + result + ".";
        else if (p[4] == "laptop") result += ". Stopped because this laptop couldn't save a file: check the free space and the folder.";
        else if (failed > 0) result += ". Unlock the iPhone and copy again to retry those.";
        else result += ".";
        if (p[4] == "-") bar.Value = 100;
        status.Text = result;
    }
}

// Files from this laptop to the iPhone. iOS has no shared folder, so the person picks an app to receive them.
class SendWindow : Form
{
    static SendWindow open;
    const string Page = "";     // the Safari page route, for anything: Photos, or apps not listed
    static readonly string[] MediaTypes = { ".jpg", ".jpeg", ".png", ".heic", ".gif", ".mov", ".mp4", ".m4v" };
    static string lastChoice;

    readonly string[] files;
    readonly ComboBox where = new ComboBox();
    readonly Label what = new Label(), status = new Label();
    readonly Button go = new Button(), viewFiles = new Button();
    readonly ProgressBar bar = new ProgressBar();
    readonly System.Collections.Generic.List<string> bundles = new System.Collections.Generic.List<string>();
    bool running;

    public static void Open(string[] files)
    {
        var real = files.Where(File.Exists).ToArray();
        if (real.Length == 0) { App.Say("Folders can't be sent. Drop the files inside them instead.", 6); return; }
        if (open != null && !open.IsDisposed) { if (open.running) { open.Activate(); return; } open.Close(); }
        open = new SendWindow(real);
        open.Show();
        open.Activate();
    }

    SendWindow(string[] files)
    {
        this.files = files;
        float k;
        using (var g = Graphics.FromHwnd(IntPtr.Zero)) k = g.DpiX / 96f;
        Func<int, int> S = v => (int)(v * k);
        Text = "Send to iPhone";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;
        Font = new Font("Segoe UI", 10f);
        ClientSize = new Size(S(460), S(212));

        long bytes = files.Sum(f => new FileInfo(f).Length);
        what.Text = (files.Length == 1 ? Path.GetFileName(files[0]) : files.Length + " files") + "  (" + FormatSize(bytes) + ")";
        what.AutoEllipsis = true;
        what.UseMnemonic = false;
        what.SetBounds(S(16), S(14), S(428), S(24));

        where.DropDownStyle = ComboBoxStyle.DropDownList;
        where.SetBounds(S(16), S(44), S(428), S(28));
        foreach (var a in Apps.Destinations()) { where.Items.Add(a.Value); bundles.Add(a.Key); }
        where.Items.Add("Safari page: any file, can save to Photos (same Wi-Fi)");
        bundles.Add(Page);
        bool media = files.All(f => MediaTypes.Contains(Path.GetExtension(f).ToLowerInvariant()));
        int remembered = lastChoice == null ? -1 : bundles.IndexOf(lastChoice);
        // Only the page can reach the Photos library, so pictures and videos start there.
        where.SelectedIndex = media ? bundles.Count - 1 : remembered >= 0 ? remembered : 0;

        bar.SetBounds(S(16), S(84), S(428), S(18));
        status.SetBounds(S(16), S(108), S(428), S(50));
        status.Text = "Files land in that app's folder, and show in Files under On My iPhone.";

        go.Text = "Send";
        go.SetBounds(S(344), S(168), S(100), S(32));
        go.Click += (s, e) => { if (running) Direct.Send("Fc"); else Start(); };
        viewFiles.Text = "Show in Files";
        viewFiles.SetBounds(S(216), S(168), S(120), S(32));
        viewFiles.Visible = false;
        viewFiles.Click += (s, e) => { Apps.Open("com.apple.DocumentsApp"); Close(); };

        Controls.AddRange(new Control[] { what, where, bar, status, go, viewFiles });
        AcceptButton = go;
        FormClosing += (s, e) => { if (running) Direct.Send("Fc"); };
    }

    void Start()
    {
        var bundle = bundles[where.SelectedIndex];
        lastChoice = bundle;
        if (bundle == Page) { Close(); Shell.SendToPhone(files); return; }
        if (!Direct.Ready) { status.Text = "iPhone isn't connected. Plug in the cable, or keep it on the same Wi-Fi."; return; }
        running = true;
        go.Text = "Cancel";
        where.Enabled = false;
        viewFiles.Visible = false;
        bar.Value = 0;
        status.Text = "Starting...";
        App.Log("send: " + files.Length + " file(s) started");
        Direct.Send("F " + bundle + " " + string.Join(",", files.Select(f => Convert.ToBase64String(Encoding.UTF8.GetBytes(f)))));
    }

    void Finish(string text)
    {
        running = false;
        go.Text = "Send";
        where.Enabled = true;
        status.Text = text;
    }

    public static void LinkLost()
    {
        App.Post(() => {
            if (open == null || open.IsDisposed || !open.running) return;
            open.Finish("The connection to the iPhone was lost, so sending stopped. Files already finished are safe; check the last one in Files.");
            App.Log("send: link lost");
        });
    }

    public static void Line(string line)
    {
        var p = line.Split(' ');
        if (p[0] != "SEND") App.Log("send: " + line);
        App.Post(() => { if (open != null && !open.IsDisposed) open.Update_(p); });
    }

    static string FormatSize(long bytes) { return bytes >= 1L << 30 ? (bytes / (double)(1L << 30)).ToString("0.0") + " GB" : (bytes / (double)(1 << 20)).ToString("0.0") + " MB"; }

    void Update_(string[] p)
    {
        if (p[0] == "SEND")
        {
            int count = int.Parse(p[2]);
            long done = long.Parse(p[3]), total = long.Parse(p[4]);
            bar.Value = total > 0 ? (int)Math.Min(100, done * 100 / total) : 0;
            status.Text = "Sending " + Math.Min(int.Parse(p[1]) + 1, Math.Max(count, 1)) + " of " + count + "  (" + FormatSize(done) + " of " + FormatSize(total) + ")";
        }
        else if (p[0] == "SENDFAILED")
        {
            Finish(p[1] == "space"
                ? "Not enough room on the iPhone: needs " + FormatSize(long.Parse(p[2])) + " but only " + FormatSize(long.Parse(p[3])) + " is free."
                : "Couldn't reach that app on the iPhone. Unlock the iPhone and try again, or use the Safari page.");
        }
        else if (p[0] == "SENDDONE")
        {
            int sent = int.Parse(p[1]), failed = int.Parse(p[2]);
            string text = p[3] == "cancelled" ? "Cancelled. " + sent + " sent; the unfinished file was not kept." : sent + " sent" + (failed > 0 ? ", " + failed + " failed. Check they still exist on this laptop, and that the iPhone is unlocked." : ".");
            if (failed == 0 && p[3] == "-") bar.Value = 100;
            Finish(text);
            viewFiles.Visible = sent > 0;
        }
    }
}
