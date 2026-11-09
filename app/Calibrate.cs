// Measures how far the iPhone's pointer travels for a given amount of mouse movement,
// by comparing mirror frames before and after a move. It never clicks.
// Frames stay in memory for one comparison. Only the distances are saved.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

// Moves the iPhone's pointer to a position on the phone window using measured step sizes.
// iOS speeds the pointer up with larger steps, so each step size has its own distance.
// It has no feedback from the phone: it works the position out, and corrects at the edges.
static class PointerDriver
{
    static readonly int[] Steps = { 1, 2, 4, 8, 16, 32 };
    static readonly double[] Gains = { 0.5, 0.507, 0.603, 0.82, 1.147, 1.9 };   // window px per count at 430 wide
    public static double Scale = 1.0;
    const double DownRatio = 0.7;
    static readonly object gate = new object();
    public static double EstX, EstY, TargetX, TargetY;
    public static bool Known;

    static double Gain(int c)
    {
        for (int i = 1; i < Steps.Length; i++)
            if (c <= Steps[i])
                return Gains[i - 1] + (Gains[i] - Gains[i - 1]) * (c - Steps[i - 1]) / (double)(Steps[i] - Steps[i - 1]);
        return Gains[Gains.Length - 1];
    }

    public static double Travel(int c) { return c * Gain(c) * Scale; }

    public static void Reset(double x, double y) { lock (gate) { EstX = TargetX = x; EstY = TargetY = y; Known = true; } }
    public static void Aim(double x, double y) { lock (gate) { TargetX = x; TargetY = y; } }
    public static void Add(double dx, double dy, double w, double h)
    {
        lock (gate) { TargetX = Math.Max(0, Math.Min(w, TargetX + dx)); TargetY = Math.Max(0, Math.Min(h, TargetY + dy)); }
    }

    // One movement report along the direct line. Returns false once the pointer is there.
    public static bool Tick()
    {
        int cx, cy;
        lock (gate)
        {
            double ex = TargetX - EstX, ey = (TargetY - EstY) / DownRatio;   // in across-equivalent distance
            double want = Math.Sqrt(ex * ex + ey * ey);
            if (want < 3) return false;
            int pick = 0;
            double best = want;
            for (int c = 1; c <= 32; c++)
            {
                double miss = Math.Abs(want - Travel(c));
                if (miss < best) { best = miss; pick = c; }
            }
            if (pick == 0) return false;
            cx = (int)Math.Round(pick * ex / want);
            cy = (int)Math.Round(pick * ey / want);
            if (cx == 0 && cy == 0) return false;
            double mag = Math.Sqrt(cx * cx + cy * cy);
            double perCount = Travel(Math.Max(1, (int)Math.Round(mag))) / Math.Max(1.0, Math.Round(mag));
            EstX += cx * perCount;
            EstY += cy * perCount * DownRatio;
        }
        Hid.AddMove(cx, cy);
        return true;
    }
}

static class Calibrate
{
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);

    public static volatile bool Running;
    public static readonly string ResultFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "iPhoneControl", "pointer-measure.txt");
    public static readonly string RequestFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "iPhoneControl", "measure.request");

    class Frame { public int W, H; public byte[] L; }

    static Frame Grab(Rectangle r)
    {
        using (var bmp = new Bitmap(r.Width, r.Height, PixelFormat.Format24bppRgb))
        {
            using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(r.Location, Point.Empty, r.Size);
            var d = bmp.LockBits(new Rectangle(0, 0, r.Width, r.Height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            var raw = new byte[d.Stride * r.Height];
            Marshal.Copy(d.Scan0, raw, 0, raw.Length);
            bmp.UnlockBits(d);
            var f = new Frame { W = r.Width, H = r.Height, L = new byte[r.Width * r.Height] };
            for (int y = 0; y < r.Height; y++)
                for (int x = 0; x < r.Width; x++)
                {
                    int i = y * d.Stride + x * 3;
                    f.L[y * r.Width + x] = (byte)((raw[i] + raw[i + 1] * 2 + raw[i + 2]) / 4);
                }
            return f;
        }
    }

    // Finds the groups of changed pixels along one direction. The first and last groups
    // are the pointer's old and new positions.
    static double Measure(Frame a, Frame b, bool horizontal, out int groups, out int changed)
    {
        int len = horizontal ? a.W : a.H;
        var counts = new int[len];
        changed = 0;
        for (int y = 2; y < a.H - 2; y++)
            for (int x = 2; x < a.W - 2; x++)
            {
                int i = y * a.W + x;
                if (Math.Abs(a.L[i] - b.L[i]) > 10) { counts[horizontal ? x : y]++; changed++; }
            }
        var centers = new List<double>();
        int start = -1, gap = 0, last = -1;
        double sum = 0, weight = 0;
        for (int p = 0; p < len; p++)
        {
            if (counts[p] >= 2)
            {
                if (start < 0) { start = p; sum = 0; weight = 0; }
                sum += p * counts[p]; weight += counts[p]; last = p; gap = 0;
            }
            else if (start >= 0 && ++gap > 4)
            {
                if (last - start >= 4) centers.Add(sum / weight);
                start = -1;
            }
        }
        if (start >= 0 && last - start >= 4) centers.Add(sum / weight);
        groups = centers.Count;
        return centers.Count >= 2 ? centers[centers.Count - 1] - centers[0] : -1;
    }

    // Where the pointer landed: the middle of the changed pixels, leaving out the corner it started in.
    static bool Locate(Frame a, Frame b, out double px, out double py)
    {
        var xs = new List<int>();
        var ys = new List<int>();
        for (int y = 2; y < a.H - 2; y++)
            for (int x = 2; x < a.W - 2; x++)
            {
                if (x < 60 && y < 60) continue;
                int i = y * a.W + x;
                if (Math.Abs(a.L[i] - b.L[i]) > 10) { xs.Add(x); ys.Add(y); }
            }
        px = py = 0;
        if (xs.Count < 30) return false;
        xs.Sort(); ys.Sort();
        px = xs[xs.Count / 2];
        py = ys[ys.Count / 2];
        return true;
    }

    static async Task<long> Send(int step, int total, bool x, bool y)
    {
        var clock = Stopwatch.StartNew();
        for (int i = 0; i < total / step; i++)
        {
            Hid.AddMove(x ? step : 0, y ? step : 0);
            await Task.Delay(20);
        }
        return clock.ElapsedMilliseconds;
    }

    static async Task Home()
    {
        for (int i = 0; i < 40; i++) Hid.AddMove(-127, -127);
        await Task.Delay(2200);
        await Send(8, 96, true, true);       // away from the corner, onto clear screen
        await Task.Delay(800);
    }

    public static void Start(IntPtr video, Rectangle slot)
    {
        if (Running) return;
        Running = true;
        Task.Run(async () => {
            var o = new StringBuilder();
            var limit = Stopwatch.StartNew();
            o.AppendLine("screen " + slot.Width + "x" + slot.Height);
            try
            {
                SetWindowPos(video, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);   // keep it uncovered while measuring
                int[,] tests = {
                    // step, total, axis (0 = across, 1 = down)
                    {16,120,1}
                };
                for (int t = 0; t < tests.GetLength(0); t++)
                    for (int rep = 0; rep < 2; rep++)
                    {
                        if (!Hid.Connected) { o.AppendLine("stopped: iPhone disconnected"); return; }
                        await Home();
                        var before = Grab(slot);
                        bool across = tests[t, 2] == 0;
                        long ms = await Send(tests[t, 0], tests[t, 1], across, !across);
                        await Task.Delay(800);
                        var after = Grab(slot);
                        int groups, changed;
                        double dist = Measure(before, after, across, out groups, out changed);
                        o.AppendLine(string.Format("step={0} total={1} {2} rep={3} ms={4} moved={5:F1}px groups={6} changed={7}",
                            tests[t, 0], tests[t, 1], across ? "across" : "down", rep, ms, dist, groups, changed));
                        File.WriteAllText(ResultFile, o.ToString());
                    }
                // Aim test: go to known spots from the corner and see where the pointer really lands.
                PointerDriver.Scale = slot.Width / 430.0;
                double[,] spots = { {0.25,0.25},{0.75,0.25},{0.5,0.5},{0.25,0.75},{0.75,0.75} };
                double total = 0;
                int found = 0;
                for (int t = 0; t < spots.GetLength(0); t++)
                    for (int rep = 0; rep < 2; rep++)
                    {
                        if (!Hid.Connected) { o.AppendLine("stopped: iPhone disconnected"); return; }
                        if (limit.Elapsed.TotalMinutes > 4) { o.AppendLine("stopped: time limit"); return; }
                        for (int i = 0; i < 40; i++) Hid.AddMove(-127, -127);
                        await Task.Delay(2200);
                        var before = Grab(slot);
                        PointerDriver.Reset(0, 0);
                        double tx = spots[t, 0] * slot.Width, ty = spots[t, 1] * slot.Height;
                        PointerDriver.Aim(tx, ty);
                        int reports = 0;
                        while (reports < 120 && PointerDriver.Tick()) { reports++; await Task.Delay(20); }
                        await Task.Delay(800);
                        var after = Grab(slot);
                        double px, py;
                        if (Locate(before, after, out px, out py))
                        {
                            double miss = Math.Sqrt((px - tx) * (px - tx) + (py - ty) * (py - ty));
                            total += miss; found++;
                            o.AppendLine(string.Format("aim target=({0:F0},{1:F0}) landed=({2:F0},{3:F0}) off by={4:F0}px reports={5}", tx, ty, px, py, miss, reports));
                        }
                        else o.AppendLine(string.Format("aim target=({0:F0},{1:F0}) pointer not found", tx, ty));
                        File.WriteAllText(ResultFile, o.ToString());
                    }
                if (found > 0) o.AppendLine(string.Format("aim average off by {0:F0}px across {1} tries", total / found, found));
                o.AppendLine("DONE");
            }
            catch (Exception ex) { o.AppendLine("failed: " + ex.GetType().Name + " " + ex.Message); }
            finally
            {
                SetWindowPos(video, new IntPtr(-2), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
                File.WriteAllText(ResultFile, o.ToString());
                Running = false;
                App.Log("pointer measurement finished");
            }
        });
    }
}
