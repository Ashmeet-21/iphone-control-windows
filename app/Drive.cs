// Drives the iPhone from a command file, for scripted steps and testing. Coordinates are mirror points (430x933).
// Commands, one per line: tap x y | down x y | up | move x y | drag x1 y1 x2 y2 [ms] | key mods keycode
//                         sys usage | press usage | release | wait ms | type text | turn left|right    (mods, keycode, usage in hex)
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;

static class Drive
{
    static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "iPhoneControl");
    static readonly string InFile = Path.Combine(Dir, "drive.in");
    public static volatile bool Running;

    static int X(double x) { return Input.ToAxis(x, 430); }
    static int Y(double y) { return Input.ToAxis(y, 933); }
    static double D(string s) { return double.Parse(s, CultureInfo.InvariantCulture); }
    static byte H(string s) { return byte.Parse(s, NumberStyles.HexNumber); }

    public static void Tick()
    {
        if (Running || !File.Exists(InFile)) return;
        string[] lines;
        try { lines = File.ReadAllLines(InFile); File.Delete(InFile); }
        catch { return; }
        Running = true;
        Input.Release();
        Hid.KeepOn(90);
        Task.Run(async () => {
            try
            {
                for (int i = 0; i < 100 && !Hid.Connected; i++) await Task.Delay(100);
                foreach (var line in lines) await Run(line.Trim());
                App.Log("drive done: " + lines.Length + " steps");
            }
            catch (Exception ex) { App.Log("drive failed: " + ex.Message); }
            finally { Hid.SetButtons(0); Hid.RawConsumer(0); Running = false; }
        });
    }

    public static async Task TapAt(double x, double y)
    {
        Hid.SetPosition(X(x), Y(y));
        await Task.Delay(150);
        Hid.SetButtons(1);
        await Task.Delay(70);
        Hid.SetButtons(0);
    }

    public static async Task DragTo(double x1, double y1, double x2, double y2, int ms)
    {
        Hid.SetPosition(X(x1), Y(y1));
        await Task.Delay(150);
        Hid.SetButtons(1);
        await Task.Delay(80);
        int steps = Math.Max(4, ms / 8);
        for (int i = 1; i <= steps; i++)
        {
            Hid.SetPosition(X(x1 + (x2 - x1) * i / steps), Y(y1 + (y2 - y1) * i / steps));
            await Task.Delay(8);
        }
        await Task.Delay(60);
        Hid.SetButtons(0);
    }

    static async Task Run(string line)
    {
        if (line.Length == 0) return;
        int gap = line.IndexOf(' ');
        string op = gap < 0 ? line : line.Substring(0, gap);
        string rest = gap < 0 ? "" : line.Substring(gap + 1);
        var p = rest.Split(' ');
        switch (op)
        {
            case "tap": await TapAt(D(p[0]), D(p[1])); break;
            case "down": Hid.SetPosition(X(D(p[0])), Y(D(p[1]))); await Task.Delay(150); Hid.SetButtons(1); break;
            case "up": Hid.SetButtons(0); break;
            case "move": Hid.SetPosition(X(D(p[0])), Y(D(p[1]))); break;
            case "drag": await DragTo(D(p[0]), D(p[1]), D(p[2]), D(p[3]), p.Length > 4 ? int.Parse(p[4]) : 300); break;
            case "key":
                Hid.SendKeys(H(p[0]), new List<byte> { H(p[1]) });
                await Task.Delay(40);
                Hid.SendKeys(0, new List<byte>());
                break;
            case "sys": Hid.SendSystem(ushort.Parse(p[0], NumberStyles.HexNumber)); break;
            case "press": Hid.RawConsumer(ushort.Parse(p[0], NumberStyles.HexNumber)); break;
            case "release": Hid.RawConsumer(0); break;
            case "turn": Direct.Send("r " + p[0]); break;
            case "wheel": Direct.Send("w " + p[0]); break;
            case "side": Direct.Send("h " + p[0]); break;
            case "shortcut": { int vk = int.Parse(p[0], NumberStyles.HexNumber); App.Post(() => Shell.RunShortcut(vk)); break; }
            case "picker": App.Post(AppPicker.Toggle); break;
            case "photos": App.Post(PhotoWindow.Toggle); break;
            case "raw": Direct.Send(rest); break;
            case "lockphone": App.Post(Shell.LockPhone); break;
            case "unlockphone": App.Post(Shell.UnlockPhone); break;
            case "send": App.Post(() => SendWindow.Open(new[] { rest })); break;
            case "open": Apps.Open(p[0]); break;
            case "toast": App.Post(() => Toast.Show(0, 0, Apps.NameFor(p[0]) ?? p[0], "Test", "Click me", "", "", p[0])); break;
            case "wait": await Task.Delay(int.Parse(p[0])); break;
            case "mac": { bool on = p[0] == "on"; App.Post(() => Shell.SetMacMode(on)); break; }
            case "type": await App.TypeText(rest); break;
            case "bttype": await App.TypeBluetooth(rest, false); break;      // over Bluetooth, for Henge's Mac
            case "btenter": await App.TypeBluetooth(rest, true); break;      // same, then Return (rest may be empty)
            case "btkey": await App.KeyBluetooth(H(p[0]), H(p[1])); break;   // one chord over Bluetooth: mods key (hex)
            default: App.Log("drive: unknown step " + op); break;
        }
    }
}
