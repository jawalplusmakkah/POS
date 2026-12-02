using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

internal static class MobileShop
{
    private const int Port = 38765;
    private static readonly object Lock = new object();
    private static string dataDir;
    private static string backupDir;
    private static byte[] html;
    private static DateTime lastPing = DateTime.MinValue;
    private static bool pinged = false;

    [STAThread]
    private static void Main()
    {
        try { Run(); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Mobile Shop Manager"); }
    }

    private static void Run()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string root = Path.Combine(local, "MobileShop");
        dataDir = Path.Combine(root, "data");
        backupDir = Path.Combine(root, "backups");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(backupDir);

        string url = "http://127.0.0.1:" + Port + "/";
        HttpListener listener = new HttpListener();
        listener.Prefixes.Add(url);
        bool started = false;
        try { listener.Start(); started = true; }
        catch (HttpListenerException ex)
        {
            if (ex.ErrorCode == 5)
            {
                MessageBox.Show("Windows blocked the local server.\n\nRight-click MobileShop.exe and choose 'Run as administrator' once.", "Mobile Shop Manager");
                return;
            }
            started = false; // port already in use: the software is already running
        }

        if (started)
        {
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.html"))
            using (MemoryStream ms = new MemoryStream())
            {
                s.CopyTo(ms);
                html = ms.ToArray();
            }
            Thread t = new Thread(delegate () { Serve(listener); });
            t.IsBackground = true;
            t.Start();
        }

        OpenWindow(url, root);

        if (started)
        {
            DateTime begin = DateTime.UtcNow;
            while (true)
            {
                Thread.Sleep(1000);
                lock (Lock)
                {
                    if (!pinged && (DateTime.UtcNow - begin).TotalSeconds > 90) break;
                    if (pinged && (DateTime.UtcNow - lastPing).TotalSeconds > 150) break;
                }
            }
            try { listener.Stop(); } catch (Exception) { }
        }
    }

    private static void OpenWindow(string url, string root)
    {
        string pf = Environment.GetEnvironmentVariable("ProgramFiles") ?? "";
        string pf86 = Environment.GetEnvironmentVariable("ProgramFiles(x86)") ?? "";
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] candidates = new string[] {
            Path.Combine(pf86, @"Microsoft\Edge\Application\msedge.exe"),
            Path.Combine(pf, @"Microsoft\Edge\Application\msedge.exe"),
            Path.Combine(pf, @"Google\Chrome\Application\chrome.exe"),
            Path.Combine(pf86, @"Google\Chrome\Application\chrome.exe"),
            Path.Combine(local, @"Google\Chrome\Application\chrome.exe")
        };
        string exe = null;
        foreach (string c in candidates)
        {
            if (File.Exists(c)) { exe = c; break; }
        }
        if (exe != null)
        {
            string profile = Path.Combine(root, "BrowserProfile");
            ProcessStartInfo psi = new ProcessStartInfo(exe,
                "--app=" + url + " --user-data-dir=\"" + profile + "\" --no-first-run --no-default-browser-check --start-maximized");
            psi.UseShellExecute = false;
            Process.Start(psi);
        }
        else
        {
            Process.Start(url);
        }
    }

    private static void Serve(HttpListener listener)
    {
        while (listener.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = listener.GetContext(); }
            catch (Exception) { return; }
            ThreadPool.QueueUserWorkItem(delegate (object o) { Handle((HttpListenerContext)o); }, ctx);
        }
    }

    private static void Handle(HttpListenerContext ctx)
    {
        try
        {
            string host = ctx.Request.Headers["Host"];
            if (host != "127.0.0.1:" + Port) { Reply(ctx, 403, "text/plain", new byte[0]); return; }
            string path = ctx.Request.Url.AbsolutePath;
            string method = ctx.Request.HttpMethod;

            if (method == "GET" && (path == "/" || path == "/index.html"))
            {
                Reply(ctx, 200, "text/html; charset=utf-8", html);
                return;
            }
            if (path == "/ping")
            {
                lock (Lock) { pinged = true; lastPing = DateTime.UtcNow; }
                Reply(ctx, 200, "text/plain", new byte[0]);
                return;
            }
            if (path.StartsWith("/store/"))
            {
                string key = path.Substring(7);
                if (!Regex.IsMatch(key, "^[a-z_]{1,32}$")) { Reply(ctx, 400, "text/plain", new byte[0]); return; }
                string file = Path.Combine(dataDir, key + ".bin");
                if (method == "GET")
                {
                    byte[] data = null;
                    lock (Lock) { if (File.Exists(file)) data = File.ReadAllBytes(file); }
                    if (data == null) Reply(ctx, 404, "text/plain", new byte[0]);
                    else Reply(ctx, 200, "application/octet-stream", data);
                    return;
                }
                if (method == "PUT")
                {
                    byte[] body;
                    using (MemoryStream ms = new MemoryStream())
                    {
                        ctx.Request.InputStream.CopyTo(ms);
                        body = ms.ToArray();
                    }
                    lock (Lock) { Save(key, file, body); }
                    Reply(ctx, 200, "text/plain", new byte[0]);
                    return;
                }
            }
            Reply(ctx, 404, "text/plain", new byte[0]);
        }
        catch (Exception)
        {
            try { Reply(ctx, 500, "text/plain", new byte[0]); } catch (Exception) { }
        }
    }

    private static void Reply(HttpListenerContext ctx, int code, string type, byte[] data)
    {
        ctx.Response.StatusCode = code;
        ctx.Response.ContentType = type;
        ctx.Response.AddHeader("Cache-Control", "no-store");
        ctx.Response.ContentLength64 = data.Length;
        if (data.Length > 0) ctx.Response.OutputStream.Write(data, 0, data.Length);
        ctx.Response.OutputStream.Close();
    }

    private static void Save(string key, string file, byte[] body)
    {
        if ((key == "db" || key == "sim") && File.Exists(file)) DailyBackup(key, file);
        string tmp = file + ".tmp";
        File.WriteAllBytes(tmp, body);
        if (File.Exists(file)) File.Replace(tmp, file, null);
        else File.Move(tmp, file);
    }

    private static void DailyBackup(string key, string file)
    {
        try
        {
            string prefix = key == "db" ? "shop" : "sim";
            string ext = key == "db" ? ".db" : ".json";
            string name = Path.Combine(backupDir, prefix + "-" + DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ext);
            if (!File.Exists(name)) File.Copy(file, name);
            string[] all = Directory.GetFiles(backupDir, prefix + "-*" + ext);
            Array.Sort(all);
            for (int i = 0; i < all.Length - 30; i++) File.Delete(all[i]);
        }
        catch (Exception) { }
    }
}
