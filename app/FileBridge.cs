// Moves files and text between the laptop and iPhone over your home network.
// The laptop serves one private page. Its address has a long random code, a new one each
// time, and the page shuts down after 15 quiet minutes. Traffic is not encrypted, so this is
// meant for a home network, not public Wi-Fi.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

static class FileBridge
{
    public static Action<string> Log = s => { };
    public static Action<string, string> Notify = (a, b) => { };
    public static Action<string> SetClipboard = s => { };
    public static string SaveFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "From iPhone");

    const long MaxUpload = 4L * 1024 * 1024 * 1024;
    static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(15);
    static readonly object gate = new object();
    static readonly SemaphoreSlim clients = new SemaphoreSlim(8, 8);
    static TcpListener listener;
    static string token;
    static string baseUrl;
    static DateTime lastActivity;
    static readonly List<string> offered = new List<string>();

    // The address on the home network: skips VPNs, Tailscale and the iPhone's own hotspot.
    public static string HomeAddress()
    {
        foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (n.OperationalStatus != OperationalStatus.Up) continue;
            if (n.NetworkInterfaceType != NetworkInterfaceType.Ethernet && n.NetworkInterfaceType != NetworkInterfaceType.Wireless80211) continue;
            var d = n.Description + " " + n.Name;
            if (d.IndexOf("tailscale", StringComparison.OrdinalIgnoreCase) >= 0 || d.IndexOf("vpn", StringComparison.OrdinalIgnoreCase) >= 0 ||
                d.IndexOf("virtual", StringComparison.OrdinalIgnoreCase) >= 0 || d.IndexOf("Apple Mobile", StringComparison.OrdinalIgnoreCase) >= 0) continue;
            var p = n.GetIPProperties();
            if (!p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any))) continue;
            foreach (var a in p.UnicastAddresses)
            {
                if (a.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var s = a.Address.ToString();
                if (s.StartsWith("192.168.") || s.StartsWith("10.") || (s.StartsWith("172.") && !s.StartsWith("172.20.10."))) return s;
            }
        }
        return null;
    }

    // Starts the page if needed and adds any files on offer. Returns its address, or null.
    public static string Open(IEnumerable<string> files)
    {
        lock (gate)
        {
            if (files != null) foreach (var f in files) if (File.Exists(f) && !offered.Contains(f)) offered.Add(f);
            lastActivity = DateTime.Now;
            if (listener != null) return baseUrl;
            var ip = HomeAddress();
            if (ip == null) { Log("file page: no home network address"); return null; }
            var bytes = new byte[16];
            using (var r = RandomNumberGenerator.Create()) r.GetBytes(bytes);
            token = BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
            listener = new TcpListener(IPAddress.Parse(ip), 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            baseUrl = "http://" + ip + ":" + port + "/" + token;
            var t = new Thread(AcceptLoop) { IsBackground = true };
            t.Start(listener);
            var w = new Thread(IdleWatch) { IsBackground = true };
            w.Start();
            Log("file page open on " + ip + ":" + port);      // the code itself is never logged
            return baseUrl;
        }
    }

    public static void Close()
    {
        lock (gate)
        {
            if (listener == null) return;
            try { listener.Stop(); } catch { }
            listener = null; token = null; baseUrl = null;
            offered.Clear();
            Log("file page closed");
        }
    }

    static void IdleWatch()
    {
        while (true)
        {
            Thread.Sleep(30000);
            lock (gate)
            {
                if (listener == null) return;
                if (DateTime.Now - lastActivity < IdleLimit) continue;
            }
            Close();
            return;
        }
    }

    static void AcceptLoop(object o)
    {
        var l = (TcpListener)o;
        while (true)
        {
            TcpClient c;
            try { c = l.AcceptTcpClient(); } catch { return; }
            if (!clients.Wait(0))
            {
                using (c) { try { Send(c.GetStream(), 503, "text/plain", "Busy"); } catch { } }
                continue;
            }
            if (!ThreadPool.QueueUserWorkItem(state => {
                try { Serve((TcpClient)state); }
                finally { clients.Release(); }
            }, c)) { clients.Release(); c.Close(); }
        }
    }

    static void Serve(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 60000;
                client.SendTimeout = 60000;
                var net = client.GetStream();
                var head = ReadHeaders(net);
                if (head == null) return;
                var lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
                var first = lines[0].Split(' ');
                if (first.Length < 2) { Send(net, 400, "text/plain", "Bad request"); return; }
                string method = first[0], target = first[1];
                long length = 0;
                foreach (var h in lines.Skip(1))
                    if (h.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) long.TryParse(h.Substring(15).Trim(), out length);
                Route(net, method, target, length);

                // Close politely: hanging up on unread data can destroy the reply we just sent.
                client.Client.Shutdown(SocketShutdown.Send);
                client.ReceiveTimeout = 2000;
                var waste = new byte[8192];
                long drained = 0;
                int got;
                while (drained < 1024 * 1024 && (got = net.Read(waste, 0, waste.Length)) > 0) drained += got;
            }
            catch (Exception ex) { Log("file page error: " + ex.GetType().Name); }
        }
    }

    static string ReadHeaders(Stream s)
    {
        var buf = new List<byte>(1024);
        int b;
        while (buf.Count < 16384 && (b = s.ReadByte()) >= 0)
        {
            buf.Add((byte)b);
            int n = buf.Count;
            if (n >= 4 && buf[n - 4] == 13 && buf[n - 3] == 10 && buf[n - 2] == 13 && buf[n - 1] == 10)
                return Encoding.ASCII.GetString(buf.ToArray(), 0, n - 4);
        }
        return null;
    }

    static void Route(Stream net, string method, string target, long length)
    {
        string code; List<string> files;
        lock (gate) { code = token; files = offered.ToList(); lastActivity = DateTime.Now; }
        string query = "";
        int q = target.IndexOf('?');
        if (q >= 0) { query = target.Substring(q + 1); target = target.Substring(0, q); }
        var parts = target.Trim('/').Split('/');

        // Compared in constant time. Wrong codes get the same reply as pages that don't exist.
        if (code == null || parts.Length == 0 || !Same(parts[0], code)) { Send(net, 404, "text/plain", "Not found"); return; }

        if (method == "GET" && parts.Length == 1) { Send(net, 200, "text/html; charset=utf-8", Page(files)); return; }
        if (method == "GET" && parts.Length == 3 && parts[1] == "f")
        {
            int i;
            if (!int.TryParse(parts[2], out i) || i < 0 || i >= files.Count) { Send(net, 404, "text/plain", "Not found"); return; }
            SendFile(net, files[i]);
            return;
        }
        if (method == "POST" && parts.Length == 2 && parts[1] == "upload")
        {
            if (length <= 0 || length > MaxUpload) { Send(net, 413, "text/plain", "Too large"); return; }
            string name = "file";
            foreach (var kv in query.Split('&'))
                if (kv.StartsWith("name=")) name = Uri.UnescapeDataString(kv.Substring(5));
            var saved = Receive(net, name, length);
            Send(net, saved == null ? 500 : 200, "text/plain", saved == null ? "Failed" : "Saved");
            if (saved != null) Notify("File from iPhone", Path.GetFileName(saved));
            return;
        }
        if (method == "POST" && parts.Length == 2 && parts[1] == "text")
        {
            if (length <= 0 || length > 1024 * 1024) { Send(net, 413, "text/plain", "Too large"); return; }
            var data = ReadExact(net, (int)length);
            if (data == null) { Send(net, 400, "text/plain", "Incomplete"); return; }
            SetClipboard(Encoding.UTF8.GetString(data));
            Send(net, 200, "text/plain", "Copied");
            Notify("Text from iPhone", "Copied to the laptop's clipboard.");
            return;
        }
        Send(net, 404, "text/plain", "Not found");
    }

    static bool Same(string a, string b)
    {
        if (a.Length != b.Length) return false;
        int diff = 0;
        for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
        return diff == 0;
    }

    static byte[] ReadExact(Stream s, int length)
    {
        var data = new byte[length];
        int got = 0, n;
        while (got < length && (n = s.Read(data, got, length - got)) > 0) got += n;
        return got == length ? data : null;
    }

    // Keeps only the name, removes anything unsafe, and never overwrites an existing file.
    public static string SafeName(string name)
    {
        name = (name ?? "").Replace('\\', '/');
        name = name.Substring(name.LastIndexOf('/') + 1);
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        name = name.Trim().TrimEnd('.');
        if (name.Length == 0 || name.Trim('.').Length == 0) name = "file";
        var stem = Path.GetFileNameWithoutExtension(name).ToUpperInvariant();
        string[] reserved = { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };
        if (reserved.Contains(stem)) name = "_" + name;
        if (name.Length > 150) name = name.Substring(name.Length - 150);
        return name;
    }

    static string Receive(Stream net, string name, long length)
    {
        Directory.CreateDirectory(SaveFolder);
        var clean = SafeName(name);
        string final = Path.Combine(SaveFolder, clean);
        for (int i = 1; File.Exists(final); i++)
            final = Path.Combine(SaveFolder, Path.GetFileNameWithoutExtension(clean) + " (" + i + ")" + Path.GetExtension(clean));
        string part = final + ".part";
        long left = length;
        try
        {
            using (var f = new FileStream(part, FileMode.CreateNew, FileAccess.Write))
            {
                var buf = new byte[81920];
                int n;
                while (left > 0 && (n = net.Read(buf, 0, (int)Math.Min(buf.Length, left))) > 0)
                {
                    f.Write(buf, 0, n);
                    left -= n;
                    lock (gate) lastActivity = DateTime.Now;
                }
            }
            if (left != 0) { File.Delete(part); Log("upload cut off"); return null; }
            File.Move(part, final);
            Log("received a file of " + length + " bytes");     // names stay out of the log
            return final;
        }
        catch (Exception ex)
        {
            Log("upload failed: " + ex.GetType().Name);
            try { if (File.Exists(part)) File.Delete(part); } catch { }
            return null;
        }
    }

    static void SendFile(Stream net, string path)
    {
        if (!File.Exists(path)) { Send(net, 404, "text/plain", "That file has moved or been deleted."); return; }
        using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            string name = Path.GetFileName(path);
            string ascii = new string(name.Select(c => c < 128 && c != '"' && c != '\\' && c >= 32 ? c : '_').ToArray());
            var head = "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: " + f.Length +
                "\r\nContent-Disposition: attachment; filename=\"" + ascii + "\"; filename*=UTF-8''" + Uri.EscapeDataString(name) +
                "\r\nX-Content-Type-Options: nosniff\r\nConnection: close\r\n\r\n";
            var hb = Encoding.UTF8.GetBytes(head);
            net.Write(hb, 0, hb.Length);
            var buf = new byte[81920];
            int n;
            while ((n = f.Read(buf, 0, buf.Length)) > 0)
            {
                net.Write(buf, 0, n);
                lock (gate) lastActivity = DateTime.Now;
            }
        }
        Log("sent a file to the iPhone");
    }

    static void Send(Stream net, int status, string type, string body)
    {
        var b = Encoding.UTF8.GetBytes(body);
        string reason = status == 200 ? "OK" : status == 404 ? "Not Found" : status == 413 ? "Too Large" : status == 400 ? "Bad Request" : status == 503 ? "Service Unavailable" : "Error";
        var h = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + " " + reason + "\r\nContent-Type: " + type + "\r\nContent-Length: " + b.Length +
            "\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nX-Content-Type-Options: nosniff\r\nConnection: close\r\n\r\n");
        net.Write(h, 0, h.Length);
        net.Write(b, 0, b.Length);
    }

    static string Page(List<string> files)
    {
        var list = new StringBuilder();
        for (int i = 0; i < files.Count; i++)
            list.Append("<a class=row href=\"f/" + i + "\" download>" + WebUtility.HtmlEncode(Path.GetFileName(files[i])) + "<span>Download</span></a>");
        if (files.Count == 0) list.Append("<p class=none>Nothing waiting. Drag a file onto the phone on your laptop.</p>");
        // The address has no trailing slash, so links are built from the page's own path.
        return @"<!doctype html><html><head><meta charset=utf-8><meta name=viewport content='width=device-width,initial-scale=1'><title>Laptop</title><style>
:root{color-scheme:light dark}body{font:17px -apple-system,sans-serif;margin:0 auto;max-width:560px;padding:24px 16px;background:Canvas;color:CanvasText}
h1{font-size:30px;margin:8px 0 20px}h2{font-size:15px;font-weight:600;opacity:.6;margin:28px 0 8px;text-transform:uppercase}
.row{display:flex;justify-content:space-between;gap:12px;padding:14px;border-radius:12px;background:rgba(127,127,127,.14);margin-bottom:8px;text-decoration:none;color:inherit;word-break:break-word}
.row span{color:#0a84ff;white-space:nowrap}.none{opacity:.6}
button,.pick{display:block;width:100%;box-sizing:border-box;padding:14px;border:0;border-radius:12px;background:#0a84ff;color:#fff;font:600 17px -apple-system,sans-serif;text-align:center;margin-top:8px}
input[type=file]{display:none}textarea{width:100%;box-sizing:border-box;height:110px;padding:12px;border-radius:12px;border:1px solid rgba(127,127,127,.4);font:17px -apple-system,sans-serif;background:transparent;color:inherit}
#s{margin-top:14px;min-height:22px;opacity:.75}</style></head><body><h1>Laptop</h1>
<h2>From laptop</h2>" + list + @"
<h2>Send to laptop</h2><label class=pick>Choose photos or files<input id=f type=file multiple></label>
<h2>Send text to laptop</h2><textarea id=t placeholder='Paste text here'></textarea><button id=b>Copy to laptop</button><div id=s></div>
<script>
const base=location.pathname.replace(/\/$/,''),s=document.getElementById('s');
document.querySelectorAll('a.row').forEach(a=>{a.href=base+'/'+a.getAttribute('href')});
document.getElementById('f').onchange=async e=>{let n=0,all=[...e.target.files];for(const x of all){s.textContent='Sending '+(++n)+' of '+all.length+'...';
const r=await fetch(base+'/upload?name='+encodeURIComponent(x.name),{method:'POST',body:x}).catch(()=>null);if(!r||!r.ok){s.textContent='Failed on '+x.name;return}}s.textContent='Sent to Downloads\\From iPhone.';e.target.value=''};
document.getElementById('b').onclick=async()=>{const v=document.getElementById('t').value;if(!v)return;const r=await fetch(base+'/text',{method:'POST',body:v}).catch(()=>null);s.textContent=r&&r.ok?'Copied to the laptop.':'That did not work.'};
</script></body></html>";
    }
}
