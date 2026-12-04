using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Reflection;
using System.Text;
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
    private static Process browser = null;
    private static string folderFile;
    private static string externalFolder = "";
    private static DateTime lastExternal = DateTime.MinValue;
    private static string lastCopyText = "";
    private static string lastError = "";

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
        folderFile = Path.Combine(root, "folder.txt");
        try { if (File.Exists(folderFile)) externalFolder = File.ReadAllText(folderFile).Trim(); } catch (Exception) { externalFolder = ""; }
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
            DateTime prev = DateTime.UtcNow;
            while (true)
            {
                Thread.Sleep(1000);
                DateTime now = DateTime.UtcNow;
                lock (Lock)
                {
                    if ((now - prev).TotalSeconds > 10) { lastPing = now; }
                    prev = now;
                    bool windowOpen = false;
                    try { windowOpen = browser != null && !browser.HasExited; } catch (Exception) { windowOpen = false; }
                    if (!windowOpen)
                    {
                        if (!pinged && (now - begin).TotalSeconds > 90) break;
                        if (pinged && (now - lastPing).TotalSeconds > 150) break;
                    }
                }
            }
            lock (Lock) { ExternalCopy(true); }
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
                "--app=" + url + " --user-data-dir=\"" + profile + "\" --no-first-run --no-default-browser-check --disable-background-mode --start-maximized");
            psi.UseShellExecute = false;
            browser = Process.Start(psi);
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
            if (path == "/info")
            {
                string dbf = Path.Combine(dataDir, "db.bin");
                long size = 0;
                string last = "";
                if (File.Exists(dbf))
                {
                    FileInfo fi = new FileInfo(dbf);
                    size = fi.Length;
                    last = fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                }
                string info = "{\"dir\":\"" + Esc(dataDir) + "\",\"size\":" + size + ",\"last\":\"" + last + "\"}";
                Reply(ctx, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(info));
                return;
            }
            if (path == "/open-folder" && method == "POST")
            {
                try { Process.Start("explorer.exe", "\"" + dataDir + "\""); } catch (Exception) { }
                Reply(ctx, 200, "text/plain", new byte[0]);
                return;
            }
            if (path == "/folder")
            {
                if (method == "PUT")
                {
                    string body;
                    using (StreamReader sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8)) { body = sr.ReadToEnd().Trim(); }
                    lock (Lock)
                    {
                        externalFolder = body;
                        File.WriteAllText(folderFile, body);
                        lastError = "";
                        lastExternal = DateTime.MinValue;
                        ExternalCopy(true);
                    }
                }
                string json;
                lock (Lock)
                {
                    json = "{\"path\":\"" + Esc(externalFolder) + "\",\"last\":\"" + Esc(lastCopyText) + "\",\"error\":\"" + Esc(lastError) + "\"}";
                }
                Reply(ctx, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json));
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
        if (key == "db" || key == "sim") ExternalCopy(false);
    }

    private static string Esc(string v)
    {
        if (v == null) return "";
        return v.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", " ").Replace("\n", " ");
    }

    private static void ExternalCopy(bool force)
    {
        if (string.IsNullOrEmpty(externalFolder)) return;
        if (!force && (DateTime.UtcNow - lastExternal).TotalMinutes < 5) return;
        try
        {
            Directory.CreateDirectory(externalFolder);
            string dbFile = Path.Combine(dataDir, "db.bin");
            if (!File.Exists(dbFile)) return;
            string simFile = Path.Combine(dataDir, "sim.bin");
            string sim = File.Exists(simFile) ? Encoding.UTF8.GetString(File.ReadAllBytes(simFile)) : "null";
            if (sim.Trim().Length == 0) sim = "null";
            string json = "{\"kind\":\"mobile-shop-manager\",\"version\":1,\"saved\":\"" + DateTime.Now.ToString("s", CultureInfo.InvariantCulture)
                + "\",\"db\":\"" + Convert.ToBase64String(File.ReadAllBytes(dbFile)) + "\",\"simraw\":" + sim + "}";
            UTF8Encoding noBom = new UTF8Encoding(false);
            File.WriteAllText(Path.Combine(externalFolder, "MobileShop-latest.smbackup"), json, noBom);
            File.WriteAllText(Path.Combine(externalFolder, "MobileShop-" + DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".smbackup"), json, noBom);
            string[] all = Directory.GetFiles(externalFolder, "MobileShop-2*.smbackup");
            Array.Sort(all);
            for (int i = 0; i < all.Length - 30; i++) File.Delete(all[i]);
            lastExternal = DateTime.UtcNow;
            lastCopyText = DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            lastError = "";
        }
        catch (Exception ex)
        {
            lastError = ex.Message;
            lastExternal = DateTime.UtcNow;
        }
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
