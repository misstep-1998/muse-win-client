using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Windows.Forms;

namespace MuseClient
{
    // Built-in desktop-control agent, ported 1:1 from muse-agent.ps1 (MuseWinAgent).
    // Listens on 127.0.0.1:8765 ONLY. Every request must carry the token stored in
    // agent-token.txt next to Muse.exe (migrated from the old MuseWinAgent folder
    // on first run, so the same token keeps working). Same endpoints and
    // response semantics as the PowerShell version.
    internal sealed class AgentServer
    {
        private const int Port = 8765;

        // Token/log live in the exe's own folder (v1.1.1+), so the whole client
        // is one self-contained folder. MigrateLegacyFiles() below pulls the
        // token over from the old MuseWinAgent folder on first run.
        private static readonly string AgentDir = AppContext.BaseDirectory;
        private static readonly string TokenFile = Path.Combine(AgentDir, "agent-token.txt");
        private static readonly string LogFile = Path.Combine(AgentDir, "agent.log");
        private static readonly string PidFile = Path.Combine(AgentDir, "agent.pid");
        private const string LegacyAgentDir = @"D:\桌面\MuseWinAgent";

        private readonly Control _ui;
        private TcpListener _listener;
        private Thread _thread;
        private volatile bool _stopped;
        private string _token;

        public AgentServer(Control ui)
        {
            _ui = ui;
        }

        // ---------- Win32 interop (same set as muse-agent.ps1) ----------
        private static class MW32
        {
            [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
            [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
            [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
            [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
            [DllImport("user32.dll")] public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
        }

        // ---------- lifecycle ----------
        public void Start()
        {
            try
            {
                Directory.CreateDirectory(AgentDir);
                MigrateLegacyFiles();
                _token = LoadOrCreateToken();
            }
            catch (Exception ex)
            {
                // Without a token we cannot serve safely; log and stay down.
                try { Log("FATAL: token load failed - " + ex.Message); } catch { }
                return;
            }

            _thread = new Thread(ListenLoop) { IsBackground = true, Name = "MuseAgent" };
            _thread.Start();
        }

        public void Stop()
        {
            _stopped = true;
            try { if (_listener != null) _listener.Stop(); } catch { }
        }

        // One-time migration from the pre-1.1.1 layout: if the exe folder has no
        // token yet but the legacy MuseWinAgent folder does, copy it (and the
        // log) over so the SAME token keeps working. Copy only, never move:
        // the legacy folder stays intact until the user cleans it up.
        private static void MigrateLegacyFiles()
        {
            try
            {
                if (string.Equals(AgentDir.TrimEnd('\\'), LegacyAgentDir, StringComparison.OrdinalIgnoreCase)) return;
                string legacyToken = Path.Combine(LegacyAgentDir, "agent-token.txt");
                if (!File.Exists(TokenFile) && File.Exists(legacyToken))
                {
                    File.Copy(legacyToken, TokenFile);
                    string legacyLog = Path.Combine(LegacyAgentDir, "agent.log");
                    if (!File.Exists(LogFile) && File.Exists(legacyLog))
                    {
                        try { File.Copy(legacyLog, LogFile); } catch { }
                    }
                }
            }
            catch { }
        }

        private static string LoadOrCreateToken()
        {
            if (File.Exists(TokenFile))
            {
                return File.ReadAllText(TokenFile).Trim();
            }
            string token = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            File.WriteAllText(TokenFile, token, Encoding.ASCII);
            return token;
        }

        private void ListenLoop()
        {
            // Bind with retries: during cutover the old agent may still hold the
            // port briefly; also makes real-world restarts forgiving.
            DateTime deadline = DateTime.UtcNow.AddSeconds(90);
            while (!_stopped)
            {
                try
                {
                    _listener = new TcpListener(IPAddress.Loopback, Port);
                    _listener.Start();
                    break;
                }
                catch (Exception ex)
                {
                    if (DateTime.UtcNow > deadline)
                    {
                        Log("FATAL: cannot listen on 127.0.0.1:" + Port + " - " + ex.Message);
                        return;
                    }
                    Log("listen retry: " + ex.Message);
                    Thread.Sleep(2000);
                }
            }
            if (_stopped) return;

            try
            {
                File.WriteAllText(PidFile, Process.GetCurrentProcess().Id.ToString(), Encoding.ASCII);
            }
            catch { }

            Log("agent started pid=" + Process.GetCurrentProcess().Id +
                " port=" + Port +
                " session=" + Process.GetCurrentProcess().SessionId +
                " (Muse.exe builtin)");

            while (!_stopped)
            {
                TcpClient client = null;
                try
                {
                    client = _listener.AcceptTcpClient();
                    Handle(client);
                }
                catch (Exception ex)
                {
                    if (_stopped) break;
                    Log("request error: " + ex.Message);
                }
                finally
                {
                    try { if (client != null) client.Close(); } catch { }
                }
            }
        }

        // ---------- logging (same file/format as the PowerShell agent) ----------
        private static readonly object LogLock = new object();

        private static void Log(string msg)
        {
            try
            {
                string line = "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] " + msg;
                lock (LogLock)
                {
                    File.AppendAllText(LogFile, line + Environment.NewLine, Encoding.UTF8);
                }
            }
            catch { }
        }

        // ---------- UI-thread marshaling ----------
        private void EnsureHandle()
        {
            var sw = Stopwatch.StartNew();
            while (!_ui.IsHandleCreated && sw.ElapsedMilliseconds < 10000 && !_stopped)
            {
                Thread.Sleep(50);
            }
        }

        private void OnUi(Action action)
        {
            EnsureHandle();
            if (_ui.InvokeRequired) _ui.Invoke(action);
            else action();
        }

        private T OnUi<T>(Func<T> func)
        {
            EnsureHandle();
            if (_ui.InvokeRequired) return (T)_ui.Invoke(func);
            return func();
        }

        // ---------- HTTP plumbing ----------
        private static void SendBytes(NetworkStream stream, int code, string contentType, byte[] body)
        {
            string reason = "OK";
            if (code == 400) reason = "Bad Request";
            if (code == 403) reason = "Forbidden";
            if (code == 404) reason = "Not Found";
            if (code == 500) reason = "Internal Server Error";
            string head = "HTTP/1.1 " + code + " " + reason + "\r\n" +
                          "Content-Type: " + contentType + "\r\n" +
                          "Content-Length: " + body.Length + "\r\n" +
                          "Connection: close\r\n\r\n";
            byte[] hb = Encoding.ASCII.GetBytes(head);
            stream.Write(hb, 0, hb.Length);
            if (body.Length > 0) stream.Write(body, 0, body.Length);
            stream.Flush();
        }

        private static void SendText(NetworkStream stream, int code, string text)
        {
            SendBytes(stream, code, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(text));
        }

        private static void SendJson(NetworkStream stream, int code, object obj)
        {
            string json = JsonSerializer.Serialize(obj);
            SendBytes(stream, code, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json));
        }

        private static int FindHeaderEnd(byte[] data)
        {
            for (int i = 0; i <= data.Length - 4; i++)
            {
                if (data[i] == 13 && data[i + 1] == 10 && data[i + 2] == 13 && data[i + 3] == 10)
                    return i + 4;
            }
            return -1;
        }

        // ---------- JSON body helpers ----------
        private static int JInt(JsonElement root, string name)
        {
            JsonElement v;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out v))
            {
                int i;
                if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out i)) return i;
                if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out i)) return i;
            }
            return 0;
        }

        private static string JStr(JsonElement root, string name)
        {
            JsonElement v;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out v) &&
                v.ValueKind == JsonValueKind.String)
            {
                return v.GetString();
            }
            return null;
        }

        private static bool JBool(JsonElement root, string name, bool dflt)
        {
            JsonElement v;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out v))
            {
                if (v.ValueKind == JsonValueKind.True) return true;
                if (v.ValueKind == JsonValueKind.False) return false;
            }
            return dflt;
        }

        // ---------- actions ----------
        private static byte[] ScreenshotBytes()
        {
            Rectangle bounds = Screen.PrimaryScreen.Bounds;
            using (var bmp = new Bitmap(bounds.Width, bounds.Height))
            using (var gfx = Graphics.FromImage(bmp))
            {
                gfx.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
                using (var ms = new MemoryStream())
                {
                    bmp.Save(ms, ImageFormat.Png);
                    return ms.ToArray();
                }
            }
        }

        private static void DoClick(int x, int y, string button, bool dbl)
        {
            MW32.SetCursorPos(x, y);
            Thread.Sleep(60);
            uint down = 0x0002, up = 0x0004;
            if (button == "right") { down = 0x0008; up = 0x0010; }
            int times = dbl ? 2 : 1;
            for (int i = 0; i < times; i++)
            {
                MW32.mouse_event(down, 0, 0, 0, UIntPtr.Zero);
                Thread.Sleep(60);
                MW32.mouse_event(up, 0, 0, 0, UIntPtr.Zero);
                Thread.Sleep(90);
            }
        }

        private static string WindowsJson()
        {
            var wins = new List<object>();
            foreach (Process p in Process.GetProcesses())
            {
                try
                {
                    if (p.MainWindowHandle != IntPtr.Zero && !string.IsNullOrEmpty(p.MainWindowTitle))
                    {
                        wins.Add(new
                        {
                            title = p.MainWindowTitle,
                            process = p.ProcessName,
                            handle = p.MainWindowHandle.ToInt64()
                        });
                    }
                }
                catch { }
                finally
                {
                    try { p.Dispose(); } catch { }
                }
            }
            Log("GET /windows -> " + wins.Count + " windows");
            return JsonSerializer.Serialize(wins);
        }

        // ---------- request handling ----------
        private void Handle(TcpClient client)
        {
            NetworkStream stream = client.GetStream();
            stream.ReadTimeout = 20000;
            stream.WriteTimeout = 20000;

            // --- read header ---
            var ms = new MemoryStream();
            var buf = new byte[8192];
            int headerEnd = -1;
            byte[] all = null;
            while (headerEnd < 0)
            {
                int n = stream.Read(buf, 0, buf.Length);
                if (n <= 0) return;
                ms.Write(buf, 0, n);
                if (ms.Length > 131072) return;
                all = ms.ToArray();
                headerEnd = FindHeaderEnd(all);
            }
            string headerText = Encoding.ASCII.GetString(all, 0, headerEnd);
            string[] lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
            string[] reqParts = lines[0].Split(' ');
            string method = reqParts[0];
            string rawTarget = reqParts.Length > 1 ? reqParts[1] : "/";
            string path = rawTarget;
            string query = "";
            int qi = rawTarget.IndexOf('?');
            if (qi >= 0)
            {
                path = rawTarget.Substring(0, qi);
                query = rawTarget.Substring(qi + 1);
            }

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string ln in lines)
            {
                int ci = ln.IndexOf(':');
                if (ci > 0) headers[ln.Substring(0, ci).Trim()] = ln.Substring(ci + 1).Trim();
            }
            int contentLength = 0;
            string clValue;
            if (headers.TryGetValue("Content-Length", out clValue)) int.TryParse(clValue, out contentLength);

            // --- read body ---
            var bodyMs = new MemoryStream();
            if (all.Length > headerEnd) bodyMs.Write(all, headerEnd, all.Length - headerEnd);
            while (bodyMs.Length < contentLength)
            {
                int want = (int)Math.Min(buf.Length, contentLength - bodyMs.Length);
                int n = stream.Read(buf, 0, want);
                if (n <= 0) break;
                bodyMs.Write(buf, 0, n);
            }
            string bodyText = bodyMs.Length > 0 ? Encoding.UTF8.GetString(bodyMs.ToArray()) : "";

            JsonDocument json = null;
            if (bodyText.Length > 0)
            {
                try { json = JsonDocument.Parse(bodyText); } catch { json = null; }
            }

            // --- auth (token via X-Token header or ?token= query) ---
            string given = null;
            string xt;
            if (headers.TryGetValue("X-Token", out xt)) given = xt;
            if (given == null && query.Length > 0)
            {
                foreach (string pair in query.Split('&'))
                {
                    string[] kv = pair.Split(new[] { '=' }, 2);
                    if (kv.Length == 2 && string.Equals(kv[0], "token", StringComparison.OrdinalIgnoreCase))
                    {
                        given = Uri.UnescapeDataString(kv[1]);
                    }
                }
            }
            if (!string.Equals(given, _token, StringComparison.OrdinalIgnoreCase))
            {
                Log(method + " " + path + " -> 403 (bad or missing token)");
                SendText(stream, 403, "forbidden");
                return;
            }
            if (method == "POST" && json == null)
            {
                Log(method + " " + path + " -> 400 (bad json)");
                SendText(stream, 400, "bad json");
                return;
            }

            JsonElement root = json != null ? json.RootElement : default(JsonElement);

            // --- routes ---
            string route = method + " " + path;
            switch (route)
            {
                case "GET /ping":
                    Log("GET /ping -> ok");
                    SendText(stream, 200, "ok");
                    break;

                case "GET /screenshot":
                {
                    byte[] png = OnUi(() => ScreenshotBytes());
                    Log("GET /screenshot -> " + png.Length + " bytes");
                    SendBytes(stream, 200, "image/png", png);
                    break;
                }

                case "GET /windows":
                {
                    string js = WindowsJson();
                    SendBytes(stream, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(js));
                    break;
                }

                case "POST /move":
                {
                    int x = JInt(root, "x"), y = JInt(root, "y");
                    OnUi(() => { MW32.SetCursorPos(x, y); });
                    Log("POST /move x=" + x + " y=" + y);
                    SendJson(stream, 200, new { ok = true });
                    break;
                }

                case "POST /click":
                {
                    int x = JInt(root, "x"), y = JInt(root, "y");
                    string btn = JStr(root, "button");
                    if (string.IsNullOrEmpty(btn)) btn = "left";
                    bool dbl = JBool(root, "double", false);
                    string b = btn; bool d = dbl;
                    OnUi(() => DoClick(x, y, b, d));
                    Log("POST /click x=" + x + " y=" + y + " button=" + btn + " double=" + dbl);
                    SendJson(stream, 200, new { ok = true });
                    break;
                }

                case "POST /type":
                {
                    string text = JStr(root, "text") ?? "";
                    OnUi(() =>
                    {
                        if (text.Length > 0)
                        {
                            Clipboard.SetText(text);
                            Thread.Sleep(80);
                            SendKeys.SendWait("^v");
                        }
                    });
                    Log("POST /type len=" + text.Length);
                    SendJson(stream, 200, new { ok = true });
                    break;
                }

                case "POST /key":
                {
                    string keys = JStr(root, "keys") ?? "";
                    OnUi(() => { if (keys.Length > 0) SendKeys.SendWait(keys); });
                    Log("POST /key keys=" + keys);
                    SendJson(stream, 200, new { ok = true });
                    break;
                }

                case "POST /launch":
                {
                    string p = JStr(root, "path") ?? "";
                    string args = JStr(root, "args");
                    var psi = new ProcessStartInfo
                    {
                        FileName = p,
                        Arguments = args ?? "",
                        UseShellExecute = true
                    };
                    Process.Start(psi);
                    Log("POST /launch path=" + p);
                    SendJson(stream, 200, new { ok = true });
                    break;
                }

                case "POST /focus":
                {
                    string title = JStr(root, "title") ?? "";
                    string focused = OnUi(() =>
                    {
                        Process target = null;
                        string actual = null;
                        foreach (Process p in Process.GetProcesses())
                        {
                            try
                            {
                                if (p.MainWindowHandle != IntPtr.Zero &&
                                    !string.IsNullOrEmpty(p.MainWindowTitle) &&
                                    p.MainWindowTitle.IndexOf(title, StringComparison.OrdinalIgnoreCase) >= 0)
                                {
                                    target = p;
                                    actual = p.MainWindowTitle;
                                    break;
                                }
                            }
                            catch { }
                        }
                        if (target == null) return null;
                        IntPtr h = target.MainWindowHandle;
                        MW32.ShowWindow(h, 9);
                        MW32.keybd_event(0x12, 0, 0, UIntPtr.Zero);
                        MW32.keybd_event(0x12, 0, 2, UIntPtr.Zero);
                        MW32.SetForegroundWindow(h);
                        return actual;
                    });
                    if (focused != null)
                    {
                        Log("POST /focus title=" + title + " -> " + focused);
                        SendJson(stream, 200, new { ok = true, focused = focused });
                    }
                    else
                    {
                        Log("POST /focus title=" + title + " -> not found");
                        SendJson(stream, 404, new { ok = false, error = "window not found" });
                    }
                    break;
                }

                default:
                    Log(method + " " + path + " -> 404");
                    SendText(stream, 404, "not found");
                    break;
            }

            if (json != null) json.Dispose();
        }
    }
}
