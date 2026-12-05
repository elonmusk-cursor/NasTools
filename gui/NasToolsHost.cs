using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.VisualBasic.FileIO;
using NasTools;

namespace NasToolsGui
{
    internal static class Program
    {
        private const string MutexName = "Local\\NasToolsGuiSingleInstance";
        private const string PipeName = "NasToolsGuiFocusPipe_v1";

        [STAThread]
        private static int Main(string[] args)
        {
            bool createdNew = false;
            Mutex instanceMutex = null;
            try
            {
                instanceMutex = new Mutex(true, MutexName, out createdNew);
                if (!createdNew)
                {
                    SignalExistingInstance();
                    return 0;
                }

                var host = new NasToolsServer();
                host.Run(args);
                return 0;
            }
            catch (Exception ex)
            {
                WriteFatalLog(ex);
                MessageBox.Show(
                    "NasTools encountered an unexpected error:\n\n" + ex.Message + "\n\nDetails saved to NasTools\\logs\\gui-error.log",
                    "NasTools",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                return 1;
            }
            finally
            {
                if (instanceMutex != null && createdNew)
                {
                    try { instanceMutex.ReleaseMutex(); } catch { }
                }
                if (instanceMutex != null)
                {
                    instanceMutex.Dispose();
                }
            }
        }

        private static void SignalExistingInstance()
        {
            try
            {
                using (var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out))
                {
                    client.Connect(2000);
                    byte[] msg = Encoding.UTF8.GetBytes("FOCUS");
                    client.Write(msg, 0, msg.Length);
                    client.Flush();
                }
            }
            catch
            {
                // Best effort; existing host might be shutting down
            }
        }

        internal static void WriteFatalLog(Exception ex)
        {
            try
            {
                string root = NasToolsServer.ResolveNasToolsRoot();
                string logDir = Path.Combine(root, "logs");
                if (!Directory.Exists(logDir)) Directory.CreateDirectory(logDir);
                string logPath = Path.Combine(logDir, "gui-error.log");
                File.AppendAllText(logPath,
                    string.Format("[{0:yyyy-MM-dd HH:mm:ss}] {1}{2}{2}", DateTime.Now, ex.ToString(), Environment.NewLine),
                    Encoding.UTF8);
            }
            catch { }
        }
    }

    internal class SseClient
    {
        public HttpListenerResponse Response;
        public StreamWriter Writer;
        public readonly object SyncRoot = new object();
    }

    internal class GuiJob
    {
        public string Id;
        public string Type; // "duplicate_scan", "catalog_update", "sync_preview", "sync_run"
        public string Title;
        public string Status; // "running", "completed", "cancelled", "failed"
        public DateTime CreatedUtc;
        public DateTime? CompletedUtc;
        public ProgressInfo Progress;
        public double SpeedMBps;
        public string ErrorMessage;
        public Dictionary<string, object> Summary;
        public DuplicateScanResult DuplicateResult;
        public CzkawkaScanResult CzkawkaResult;
        public DuplicateFolderScanResult DuplicateFolderResult;
        public List<IncomingCheckItem> PreviewItems;
        public CancellationTokenSource Cts;
        public readonly object SyncRoot = new object();
    }

    internal class NasToolsServer
    {
        private const string PipeName = "NasToolsGuiFocusPipe_v1";
        private readonly string _nasRoot;
        private readonly string _webRoot;
        private readonly string _indexesDir;
        private readonly string _reportsDir;
        private readonly string _logsDir;

        private HttpListener _listener;
        private string _baseUrl;
        private string _boundHost;
        private int _port;
        private readonly string _sessionSecret;
        private readonly object _tokenLock = new object();
        private readonly HashSet<string> _validLaunchTokens = new HashSet<string>(StringComparer.Ordinal);

        private readonly List<SseClient> _sseClients = new List<SseClient>();
        private readonly object _sseLock = new object();
        private DateTime _startupUtc;
        private DateTime _lastClientActivityUtc;
        private bool _everHadClient = false;
        private volatile bool _shuttingDown = false;

        private readonly Dictionary<string, GuiJob> _jobs = new Dictionary<string, GuiJob>(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _jobOrder = new List<string>();
        private readonly object _jobsLock = new object();

        public NasToolsServer()
        {
            _nasRoot = ResolveNasToolsRoot();
            _webRoot = Path.Combine(_nasRoot, "gui", "web");
            _indexesDir = Path.Combine(_nasRoot, "indexes");
            _reportsDir = Path.Combine(_nasRoot, "reports");
            _logsDir = Path.Combine(_nasRoot, "logs");

            if (!Directory.Exists(_indexesDir)) Directory.CreateDirectory(_indexesDir);
            if (!Directory.Exists(_reportsDir)) Directory.CreateDirectory(_reportsDir);
            if (!Directory.Exists(_logsDir)) Directory.CreateDirectory(_logsDir);

            _sessionSecret = GenerateSecretHex(32);
            _startupUtc = DateTime.UtcNow;
            _lastClientActivityUtc = DateTime.UtcNow;
        }

        public static string ResolveNasToolsRoot()
        {
            string asmLoc = typeof(NasToolsServer).Assembly.Location;
            string exeDir = !string.IsNullOrEmpty(asmLoc) ? Path.GetDirectoryName(asmLoc) : AppDomain.CurrentDomain.BaseDirectory;
            DirectoryInfo dir = new DirectoryInfo(exeDir);
            for (int i = 0; i < 4 && dir != null; i++)
            {
                if (File.Exists(Path.Combine(dir.FullName, "lib", "FastIndexer.cs")) &&
                    Directory.Exists(Path.Combine(dir.FullName, "gui", "web")))
                {
                    return dir.FullName;
                }
                dir = dir.Parent;
            }
            return exeDir.TrimEnd('\\');
        }

        private static string GenerateSecretHex(int byteCount)
        {
            byte[] bytes = new byte[byteCount];
            using (var rng = new RNGCryptoServiceProvider())
            {
                rng.GetBytes(bytes);
            }
            var sb = new StringBuilder(byteCount * 2);
            for (int i = 0; i < bytes.Length; i++) sb.Append(bytes[i].ToString("x2"));
            return sb.ToString();
        }

        private string IssueLaunchToken()
        {
            string tok = GenerateSecretHex(24);
            lock (_tokenLock)
            {
                _validLaunchTokens.Add(tok);
            }
            return tok;
        }

        private bool ConsumeLaunchToken(string tok)
        {
            if (string.IsNullOrEmpty(tok)) return false;
            lock (_tokenLock)
            {
                return _validLaunchTokens.Remove(tok);
            }
        }

        public void Run(string[] args)
        {
            StartListener();
            StartPipeListener();
            StartWatchdog();

            bool noBrowser = false;
            if (args != null)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    if (string.Equals(args[i], "--no-browser", StringComparison.OrdinalIgnoreCase))
                        noBrowser = true;
                }
            }

            if (!noBrowser)
            {
                LaunchEdgeOrFallback();
            }

            while (!_shuttingDown)
            {
                HttpListenerContext ctx = null;
                try
                {
                    ctx = _listener.GetContext();
                }
                catch (HttpListenerException)
                {
                    if (_shuttingDown) break;
                    continue;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                HttpListenerContext captured = ctx;
                ThreadPool.QueueUserWorkItem(delegate(object state)
                {
                    HandleRequest(captured);
                });
            }
        }

        private void StartListener()
        {
            int attempts = 0;
            while (attempts < 5)
            {
                attempts++;
                int port = GetFreePort();
                string[] hosts = new[] { "127.0.0.1", "localhost" };
                for (int h = 0; h < hosts.Length; h++)
                {
                    string host = hosts[h];
                    string prefix = string.Format("http://{0}:{1}/", host, port);
                    var listener = new HttpListener();
                    listener.Prefixes.Add(prefix);
                    try
                    {
                        listener.Start();
                        _listener = listener;
                        _port = port;
                        _boundHost = host;
                        _baseUrl = prefix.TrimEnd('/');
                        return;
                    }
                    catch
                    {
                        try { listener.Close(); } catch { }
                    }
                }
            }
            throw new InvalidOperationException("Unable to bind local HTTP listener on 127.0.0.1 or localhost.");
        }

        private static int GetFreePort()
        {
            var tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            int port = ((IPEndPoint)tcp.LocalEndpoint).Port;
            tcp.Stop();
            return port;
        }

        private void StartPipeListener()
        {
            var t = new Thread(delegate()
            {
                while (!_shuttingDown)
                {
                    try
                    {
                        using (var server = new NamedPipeServerStream(PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.None))
                        {
                            server.WaitForConnection();
                            byte[] buf = new byte[64];
                            int read = server.Read(buf, 0, buf.Length);
                            string msg = Encoding.UTF8.GetString(buf, 0, read).Trim();
                            if (msg == "FOCUS" && !_shuttingDown)
                            {
                                FocusOrReopenEdge();
                            }
                        }
                    }
                    catch
                    {
                        if (_shuttingDown) break;
                        Thread.Sleep(250);
                    }
                }
            });
            t.IsBackground = true;
            t.Start();
        }

        private void StartWatchdog()
        {
            var t = new Thread(delegate()
            {
                while (!_shuttingDown)
                {
                    Thread.Sleep(2000);

                    // Ping SSE clients cleanly
                    List<SseClient> snapshot;
                    lock (_sseLock)
                    {
                        snapshot = new List<SseClient>(_sseClients);
                    }

                    for (int i = 0; i < snapshot.Count; i++)
                    {
                        if (!TryWriteSseRaw(snapshot[i], ": keepalive\n\n"))
                        {
                            RemoveSseClient(snapshot[i]);
                        }
                    }

                    int clientCount;
                    DateTime lastActivity;
                    bool hadClient;
                    lock (_sseLock)
                    {
                        clientCount = _sseClients.Count;
                        lastActivity = _lastClientActivityUtc;
                        hadClient = _everHadClient;
                    }

                    if (clientCount > 0)
                    {
                        lock (_sseLock) { _lastClientActivityUtc = DateTime.UtcNow; }
                        continue;
                    }

                    double idleSecs = (DateTime.UtcNow - lastActivity).TotalSeconds;
                    double startupSecs = (DateTime.UtcNow - _startupUtc).TotalSeconds;
                    double threshold = hadClient ? 15.0 : 45.0;

                    if ((hadClient ? idleSecs : startupSecs) >= threshold && !HasActiveJobs())
                    {
                        _shuttingDown = true;
                        try { _listener.Stop(); } catch { }
                        try { _listener.Close(); } catch { }
                        break;
                    }
                }
            });
            t.IsBackground = true;
            t.Start();
        }

        private void LaunchEdgeOrFallback()
        {
            string token = IssueLaunchToken();
            string url = _baseUrl + "/?token=" + token;
            string edgePath = FindEdgeExecutable();

            if (!string.IsNullOrEmpty(edgePath))
            {
                string profileDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "NasTools",
                    "EdgeProfile");
                if (!Directory.Exists(profileDir)) Directory.CreateDirectory(profileDir);

                string edgeArgs = string.Format(
                    "--app=\"{0}\" --user-data-dir=\"{1}\" --window-size=1200,820 --no-first-run --disable-features=msEdgeSidebarV2",
                    url,
                    profileDir);

                Process.Start(new ProcessStartInfo
                {
                    FileName = edgePath,
                    Arguments = edgeArgs,
                    UseShellExecute = false
                });
            }
            else
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = url,
                    UseShellExecute = true
                });
            }
        }

        private static string FindEdgeExecutable()
        {
            string[] candidates = new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft", "Edge", "Application", "msedge.exe")
            };
            for (int i = 0; i < candidates.Length; i++)
            {
                if (File.Exists(candidates[i])) return candidates[i];
            }
            return null;
        }

        private void FocusOrReopenEdge()
        {
            IntPtr found = FindNasToolsWindow();
            if (found != IntPtr.Zero)
            {
                if (IsIconic(found)) ShowWindow(found, SW_RESTORE);
                else ShowWindow(found, SW_SHOW);
                SetForegroundWindow(found);
            }
            else
            {
                LaunchEdgeOrFallback();
            }
        }

        private static IntPtr FindNasToolsWindow()
        {
            IntPtr match = IntPtr.Zero;
            EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
            {
                if (!IsWindowVisible(hWnd)) return true;
                int len = GetWindowTextLength(hWnd);
                if (len <= 0) return true;
                var sb = new StringBuilder(len + 1);
                GetWindowText(hWnd, sb, sb.Capacity);
                string title = sb.ToString();
                if (title.StartsWith("NasTools", StringComparison.OrdinalIgnoreCase))
                {
                    match = hWnd;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            return match;
        }

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        private const int SW_SHOW = 5;
        private const int SW_RESTORE = 9;

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
        [DllImport("user32.dll")]
        private static extern int GetWindowTextLength(IntPtr hWnd);
        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        private bool IsHostAndOriginValid(HttpListenerRequest req)
        {
            string host = req.Headers["Host"];
            string expected1 = "127.0.0.1:" + _port;
            string expected2 = "localhost:" + _port;
            if (!string.Equals(host, expected1, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(host, expected2, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string origin = req.Headers["Origin"];
            if (!string.IsNullOrEmpty(origin))
            {
                string o1 = "http://127.0.0.1:" + _port;
                string o2 = "http://localhost:" + _port;
                if (!string.Equals(origin, o1, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(origin, o2, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
            return true;
        }

        private bool HasValidSessionCookie(HttpListenerRequest req)
        {
            Cookie cookie = req.Cookies["nastools_sid"];
            return cookie != null && string.Equals(cookie.Value, _sessionSecret, StringComparison.Ordinal);
        }

        private void HandleRequest(HttpListenerContext ctx)
        {
            HttpListenerRequest req = ctx.Request;
            HttpListenerResponse resp = ctx.Response;
            bool keepResponseOpen = false;

            try
            {
                if (!IsHostAndOriginValid(req))
                {
                    WriteJsonError(resp, 403, "Forbidden host or origin.");
                    return;
                }

                string path = req.Url.AbsolutePath;

                // Token -> HttpOnly cookie exchange on root
                if (path == "/" && req.HttpMethod == "GET")
                {
                    string tok = req.QueryString["token"];
                    if (!string.IsNullOrEmpty(tok))
                    {
                        if (!ConsumeLaunchToken(tok))
                        {
                            WriteJsonError(resp, 403, "Invalid or expired launch token.");
                            return;
                        }
                        resp.Headers.Add("Set-Cookie", "nastools_sid=" + _sessionSecret + "; HttpOnly; SameSite=Strict; Path=/");
                        resp.StatusCode = 302;
                        resp.Headers.Add("Location", "/");
                        resp.Close();
                        return;
                    }
                }

                // Static web assets (require session cookie on HTML or all? Require cookie on API/SSE; allow index.html with valid cookie or serve auth error)
                if (path == "/" || path == "/index.html" || path == "/styles.css" || path == "/app.js")
                {
                    if (!HasValidSessionCookie(req))
                    {
                        WriteText(resp, 403, "text/plain", "Unauthorized session. Launch NasTools via NasTools-GUI.cmd.");
                        return;
                    }
                    string fileName = (path == "/") ? "index.html" : path.TrimStart('/');
                    ServeStaticFile(resp, fileName);
                    return;
                }

                // Require valid session cookie for all API & SSE endpoints
                if (!HasValidSessionCookie(req))
                {
                    WriteJsonError(resp, 401, "Session missing or expired.");
                    return;
                }

                lock (_sseLock) { _lastClientActivityUtc = DateTime.UtcNow; }

                if (path == "/api/events" && req.HttpMethod == "GET")
                {
                    HandleSse(resp);
                    keepResponseOpen = true;
                    return;
                }

                if (path == "/api/system/status" && req.HttpMethod == "GET")
                {
                    WriteJson(resp, 200, GetSystemStatus());
                    return;
                }

                if (path == "/api/system/pick-folder" && req.HttpMethod == "POST")
                {
                    var body = ReadJsonBody(req);
                    string initial = GetDictString(body, "initialPath", "D:\\");
                    string title = GetDictString(body, "title", "Choose a folder");
                    string picked = FolderPicker.PickFolder(initial, title);
                    var res = new Dictionary<string, object>();
                    res["cancelled"] = string.IsNullOrEmpty(picked);
                    res["path"] = picked ?? "";
                    WriteJson(resp, 200, res);
                    return;
                }

                if (path == "/api/system/validate-path" && req.HttpMethod == "POST")
                {
                    var body = ReadJsonBody(req);
                    string inputPath = GetDictString(body, "path", "");
                    WriteJson(resp, 200, ValidatePathInfo(inputPath));
                    return;
                }

                if (path == "/api/system/open-folder" && req.HttpMethod == "POST")
                {
                    var body = ReadJsonBody(req);
                    string target = GetDictString(body, "path", "");
                    OpenInExplorer(target);
                    var res = new Dictionary<string, object>();
                    res["ok"] = true;
                    WriteJson(resp, 200, res);
                    return;
                }

                if (path == "/api/system/open-report" && req.HttpMethod == "POST")
                {
                    var body = ReadJsonBody(req);
                    string target = GetDictString(body, "path", "");
                    OpenHtmlReport(target);
                    var res = new Dictionary<string, object>();
                    res["ok"] = true;
                    WriteJson(resp, 200, res);
                    return;
                }

                if (path == "/api/fs/list" && req.HttpMethod == "GET")
                {
                    string fsPath = req.QueryString["path"] ?? "";
                    string catalogId = req.QueryString["catalogId"] ?? "";
                    string subPath = req.QueryString["subPath"] ?? "";
                    WriteJson(resp, 200, ListDirectoryOrCatalog(fsPath, catalogId, subPath));
                    return;
                }

                if (path == "/api/fs/transfer" && req.HttpMethod == "POST")
                {
                    var body = ReadJsonBody(req);
                    string action = GetDictString(body, "action", "copy");
                    string[] items = GetDictStringArray(body, "items");
                    string targetDir = GetDictString(body, "targetDir", "");
                    string conflictPolicy = GetDictString(body, "conflictPolicy", "Rename");
                    bool deletePermanently = GetDictBool(body, "deletePermanently", false);
                    GuiJob job = StartTransferJob(action, items, targetDir, conflictPolicy, deletePermanently);
                    WriteJson(resp, 200, SerializeJobSummary(job));
                    return;
                }

                if (path == "/api/fs/recycle" && req.HttpMethod == "POST")
                {
                    var body = ReadJsonBody(req);
                    string[] paths = GetDictStringArray(body, "paths");
                    string jobId = GetDictString(body, "jobId", "");
                    WriteJson(resp, 200, RecyclePathsAndPrune(paths, jobId));
                    return;
                }

                if (path == "/api/catalog/list" && req.HttpMethod == "GET")
                {
                    WriteJson(resp, 200, GetCatalogList());
                    return;
                }

                if (path == "/api/catalog/update" && req.HttpMethod == "POST")
                {
                    var body = ReadJsonBody(req);
                    string targetPath = GetDictString(body, "targetPath", "");
                    bool metadataOnly = GetDictBool(body, "metadataOnly", false);
                    int maxThreads = GetDictInt(body, "maxThreads", 4);
                    string[] excludeDirs = GetDictStringArray(body, "excludeDirs");
                    GuiJob job = StartCatalogUpdateJob(targetPath, metadataOnly, maxThreads, excludeDirs);
                    WriteJson(resp, 200, SerializeJobSummary(job));
                    return;
                }

                if (path == "/api/duplicates/scan" && req.HttpMethod == "POST")
                {
                    var body = ReadJsonBody(req);
                    string[] paths = GetDictStringArray(body, "paths");
                    string[] excludeDirs = GetDictStringArray(body, "excludeDirs");
                    bool includeEmpty = GetDictBool(body, "includeEmptyFiles", false);
                    int maxThreads = GetDictInt(body, "maxThreads", 4);
                    string scanMode = GetDictString(body, "scanMode", "sha256");
                    int imageMaxDiff = GetDictInt(body, "imageMaxDiff", 5);
                    int imageHashSize = GetDictInt(body, "imageHashSize", 16);
                    string musicMethod = GetDictString(body, "musicMethod", "TAGS");

                    GuiJob job;
                    if (string.Equals(scanMode, "sha256", StringComparison.OrdinalIgnoreCase))
                        job = StartDuplicateScanJob(paths, excludeDirs, includeEmpty, maxThreads);
                    else if (string.Equals(scanMode, "duplicate_folders", StringComparison.OrdinalIgnoreCase))
                        job = StartDuplicateFolderScanJob(paths, excludeDirs, maxThreads);
                    else
                        job = StartCzkawkaScanJob(scanMode, paths, excludeDirs, maxThreads, imageMaxDiff, imageHashSize, musicMethod);
                    WriteJson(resp, 200, SerializeJobSummary(job));
                    return;
                }

                if (path == "/api/duplicates/reports" && req.HttpMethod == "GET")
                {
                    WriteJson(resp, 200, GetPastReports());
                    return;
                }

                if (path == "/api/sync/preview" && req.HttpMethod == "POST")
                {
                    var body = ReadJsonBody(req);
                    string sourcePath = GetDictString(body, "sourcePath", "");
                    string targetPath = GetDictString(body, "targetPath", "");
                    string catalogId = GetDictString(body, "catalogId", "");
                    string[] excludeDirs = GetDictStringArray(body, "excludeDirs");
                    GuiJob job = StartSyncPreviewJob(sourcePath, targetPath, catalogId, excludeDirs);
                    WriteJson(resp, 200, SerializeJobSummary(job));
                    return;
                }

                if (path == "/api/sync/run" && req.HttpMethod == "POST")
                {
                    var body = ReadJsonBody(req);
                    string sourcePath = GetDictString(body, "sourcePath", "");
                    string targetPath = GetDictString(body, "targetPath", "");
                    string targetSubDir = GetDictString(body, "targetSubDir", "");
                    string conflictPolicy = GetDictString(body, "conflictPolicy", "Rename");
                    bool moveMode = GetDictBool(body, "moveMode", false);
                    bool deletePermanently = GetDictBool(body, "deletePermanently", false);
                    bool fastMetadataInit = GetDictBool(body, "fastMetadataInit", true);
                    string[] excludeDirs = GetDictStringArray(body, "excludeDirs");
                    GuiJob job = StartSyncRunJob(sourcePath, targetPath, targetSubDir, conflictPolicy, moveMode, deletePermanently, fastMetadataInit, excludeDirs);
                    WriteJson(resp, 200, SerializeJobSummary(job));
                    return;
                }

                if (path == "/api/sharing/setup" && req.HttpMethod == "POST")
                {
                    var body = ReadJsonBody(req);
                    WriteJson(resp, 200, RunSharingSetup(body));
                    return;
                }

                if (path == "/api/jobs" && req.HttpMethod == "GET")
                {
                    WriteJson(resp, 200, GetAllJobsSummary());
                    return;
                }

                if (path.StartsWith("/api/jobs/", StringComparison.OrdinalIgnoreCase))
                {
                    string rest = path.Substring("/api/jobs/".Length);
                    string[] parts = rest.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 1 && req.HttpMethod == "GET")
                    {
                        GuiJob job = GetJob(parts[0]);
                        if (job == null) { WriteJsonError(resp, 404, "Job not found."); return; }
                        WriteJson(resp, 200, SerializeJobSummary(job));
                        return;
                    }
                    if (parts.Length == 2 && parts[1] == "results" && req.HttpMethod == "GET")
                    {
                        GuiJob job = GetJob(parts[0]);
                        if (job == null) { WriteJsonError(resp, 404, "Job not found."); return; }
                        int page = ParseIntOrDefault(req.QueryString["page"], 1);
                        int pageSize = ParseIntOrDefault(req.QueryString["pageSize"], 100);
                        string q = req.QueryString["q"] ?? "";
                        string status = req.QueryString["status"] ?? "";
                        string sort = req.QueryString["sort"] ?? "";
                        WriteJson(resp, 200, QueryJobResults(job, page, pageSize, q, status, sort));
                        return;
                    }
                    if (parts.Length == 2 && parts[1] == "auto-select" && req.HttpMethod == "GET")
                    {
                        GuiJob job = GetJob(parts[0]);
                        if (job == null) { WriteJsonError(resp, 404, "Job not found."); return; }
                        string strategy = req.QueryString["strategy"] ?? "oldest";
                        WriteJson(resp, 200, ComputeAutoSelectExtras(job, strategy));
                        return;
                    }
                    if (parts.Length == 2 && parts[1] == "cancel" && req.HttpMethod == "POST")
                    {
                        GuiJob job = GetJob(parts[0]);
                        if (job == null) { WriteJsonError(resp, 404, "Job not found."); return; }
                        if (job.Cts != null)
                        {
                            try { job.Cts.Cancel(); } catch { }
                        }
                        var res = new Dictionary<string, object>();
                        res["ok"] = true;
                        res["id"] = job.Id;
                        WriteJson(resp, 200, res);
                        return;
                    }
                }

                WriteJsonError(resp, 404, "Not found.");
            }
            catch (Exception ex)
            {
                Program.WriteFatalLog(ex);
                if (!keepResponseOpen)
                {
                    try { WriteJsonError(resp, 500, ex.Message); } catch { }
                }
            }
        }

        private void ServeStaticFile(HttpListenerResponse resp, string fileName)
        {
            string fullPath = Path.Combine(_webRoot, fileName);
            if (!File.Exists(fullPath))
            {
                WriteText(resp, 404, "text/plain", "Missing static asset: " + fileName);
                return;
            }
            string contentType = "application/octet-stream";
            if (fileName.EndsWith(".html", StringComparison.OrdinalIgnoreCase)) contentType = "text/html; charset=utf-8";
            else if (fileName.EndsWith(".css", StringComparison.OrdinalIgnoreCase)) contentType = "text/css; charset=utf-8";
            else if (fileName.EndsWith(".js", StringComparison.OrdinalIgnoreCase)) contentType = "application/javascript; charset=utf-8";

            byte[] bytes = File.ReadAllBytes(fullPath);
            resp.StatusCode = 200;
            resp.ContentType = contentType;
            resp.Headers.Add("Cache-Control", "no-store");
            resp.ContentLength64 = bytes.Length;
            resp.OutputStream.Write(bytes, 0, bytes.Length);
            resp.Close();
        }

        private void HandleSse(HttpListenerResponse resp)
        {
            resp.StatusCode = 200;
            resp.ContentType = "text/event-stream; charset=utf-8";
            resp.Headers.Add("Cache-Control", "no-cache");
            resp.SendChunked = true;

            var writer = new StreamWriter(resp.OutputStream, new UTF8Encoding(false));
            var client = new SseClient { Response = resp, Writer = writer };

            lock (_sseLock)
            {
                _sseClients.Add(client);
                _everHadClient = true;
                _lastClientActivityUtc = DateTime.UtcNow;
            }

            if (!TryWriteSseRaw(client, ": connected\n\n"))
            {
                RemoveSseClient(client);
            }
        }

        private bool TryWriteSseRaw(SseClient client, string payload)
        {
            lock (client.SyncRoot)
            {
                try
                {
                    client.Writer.Write(payload);
                    client.Writer.Flush();
                    return true;
                }
                catch
                {
                    return false;
                }
            }
        }

        private void RemoveSseClient(SseClient client)
        {
            lock (_sseLock)
            {
                _sseClients.Remove(client);
                _lastClientActivityUtc = DateTime.UtcNow;
            }
            try { client.Response.Close(); } catch { }
        }

        private void BroadcastEvent(string eventName, object data)
        {
            var ser = new JavaScriptSerializer();
            ser.MaxJsonLength = int.MaxValue;
            string json = ser.Serialize(data);
            string payload = "event: " + eventName + "\ndata: " + json + "\n\n";

            List<SseClient> snapshot;
            lock (_sseLock)
            {
                snapshot = new List<SseClient>(_sseClients);
            }
            for (int i = 0; i < snapshot.Count; i++)
            {
                if (!TryWriteSseRaw(snapshot[i], payload))
                {
                    RemoveSseClient(snapshot[i]);
                }
            }
        }

        private bool HasActiveJobs()
        {
            lock (_jobsLock)
            {
                foreach (var kv in _jobs)
                {
                    if (kv.Value.Status == "running") return true;
                }
                return false;
            }
        }

        private GuiJob CreateJob(string type, string title)
        {
            var job = new GuiJob
            {
                Id = Guid.NewGuid().ToString("N").Substring(0, 12),
                Type = type,
                Title = title,
                Status = "running",
                CreatedUtc = DateTime.UtcNow,
                Progress = new ProgressInfo { Stage = "Starting", Percent = 0, Message = "Starting..." },
                Summary = new Dictionary<string, object>(),
                Cts = new CancellationTokenSource()
            };
            lock (_jobsLock)
            {
                _jobs[job.Id] = job;
                _jobOrder.Insert(0, job.Id);
            }
            return job;
        }

        private GuiJob GetJob(string id)
        {
            lock (_jobsLock)
            {
                GuiJob job;
                _jobs.TryGetValue(id, out job);
                return job;
            }
        }

        private List<Dictionary<string, object>> GetAllJobsSummary()
        {
            var list = new List<Dictionary<string, object>>();
            lock (_jobsLock)
            {
                for (int i = 0; i < _jobOrder.Count && i < 20; i++)
                {
                    GuiJob job;
                    if (_jobs.TryGetValue(_jobOrder[i], out job))
                    {
                        list.Add(SerializeJobSummary(job));
                    }
                }
            }
            return list;
        }

        private Dictionary<string, object> SerializeJobSummary(GuiJob job)
        {
            lock (job.SyncRoot)
            {
                var d = new Dictionary<string, object>();
                d["id"] = job.Id;
                d["type"] = job.Type;
                d["title"] = job.Title;
                d["status"] = job.Status;
                d["createdUtc"] = job.CreatedUtc.ToString("o");
                d["completedUtc"] = job.CompletedUtc.HasValue ? job.CompletedUtc.Value.ToString("o") : null;
                d["speedMBps"] = Math.Round(job.SpeedMBps, 2);
                d["errorMessage"] = job.ErrorMessage;
                d["progress"] = job.Progress;
                d["summary"] = job.Summary;
                return d;
            }
        }

        private void UpdateJobProgress(GuiJob job, ProgressInfo info, double speedMBps)
        {
            lock (job.SyncRoot)
            {
                job.Progress = info;
                if (speedMBps >= 0) job.SpeedMBps = speedMBps;
            }
            BroadcastEvent("job_progress", SerializeJobSummary(job));
        }

        // ---------------- System & Drives Inspection ----------------

        private Dictionary<string, object> GetSystemStatus()
        {
            var d = new Dictionary<string, object>();
            d["computerName"] = Environment.MachineName;
            d["userName"] = WindowsIdentity.GetCurrent().Name;
            d["lanmanStatus"] = GetLanmanServerStatus();

            var lanIps = new List<string>();
            var tailscaleIps = new List<string>();
            GetIpAddresses(lanIps, tailscaleIps);
            d["lanIps"] = lanIps;
            d["tailscaleIps"] = tailscaleIps;
            d["smbShares"] = GetActiveSmbShares();
            d["drives"] = GetDrivesWithCatalogInfo();

            string defaultStaging = "D:\\NAS_Staging";
            var stg = new Dictionary<string, object>();
            stg["path"] = defaultStaging;
            stg["exists"] = Directory.Exists(defaultStaging);
            d["defaultStaging"] = stg;

            string czkPath = CzkawkaBridge.FindCzkawkaCli(_nasRoot);
            string ffPath = CzkawkaBridge.FindFfmpeg(_nasRoot);
            d["czkawkaAvailable"] = !string.IsNullOrEmpty(czkPath);
            d["czkawkaPath"] = czkPath ?? "";
            d["ffmpegAvailable"] = !string.IsNullOrEmpty(ffPath);

            d["jobs"] = GetAllJobsSummary();
            return d;
        }

        private static string GetLanmanServerStatus()
        {
            try
            {
                using (var searcher = new ManagementObjectSearcher("SELECT State FROM Win32_Service WHERE Name='LanmanServer'"))
                {
                    foreach (ManagementObject obj in searcher.Get())
                    {
                        return Convert.ToString(obj["State"]);
                    }
                }
            }
            catch { }
            return "Unknown";
        }

        private static void GetIpAddresses(List<string> lanIps, List<string> tailscaleIps)
        {
            try
            {
                var nics = NetworkInterface.GetAllNetworkInterfaces();
                for (int i = 0; i < nics.Length; i++)
                {
                    NetworkInterface nic = nics[i];
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                    bool isTailscaleAdapter = nic.Name.IndexOf("Tailscale", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                              nic.Description.IndexOf("Tailscale", StringComparison.OrdinalIgnoreCase) >= 0;

                    var props = nic.GetIPProperties();
                    for (int j = 0; j < props.UnicastAddresses.Count; j++)
                    {
                        IPAddress ip = props.UnicastAddresses[j].Address;
                        if (ip.AddressFamily != AddressFamily.InterNetwork) continue;
                        string s = ip.ToString();
                        if (s.StartsWith("169.254.", StringComparison.Ordinal)) continue;
                        if (s == "127.0.0.1") continue;

                        if (isTailscaleAdapter || IsCgnatTailscaleIp(ip))
                        {
                            if (!tailscaleIps.Contains(s)) tailscaleIps.Add(s);
                        }
                        else
                        {
                            if (!lanIps.Contains(s)) lanIps.Add(s);
                        }
                    }
                }
            }
            catch { }
        }

        private static bool IsCgnatTailscaleIp(IPAddress ip)
        {
            byte[] b = ip.GetAddressBytes();
            return b.Length == 4 && b[0] == 100 && b[1] >= 64 && b[1] <= 127;
        }

        private static List<Dictionary<string, object>> GetActiveSmbShares()
        {
            var list = new List<Dictionary<string, object>>();
            try
            {
                using (var searcher = new ManagementObjectSearcher("SELECT Name, Path, Description, Type FROM Win32_Share WHERE Type = 0"))
                {
                    foreach (ManagementObject obj in searcher.Get())
                    {
                        string name = Convert.ToString(obj["Name"]);
                        if (string.IsNullOrEmpty(name) || name.EndsWith("$")) continue;
                        var item = new Dictionary<string, object>();
                        item["name"] = name;
                        item["path"] = Convert.ToString(obj["Path"]);
                        item["description"] = Convert.ToString(obj["Description"]);
                        list.Add(item);
                    }
                }
            }
            catch { }
            return list;
        }

        private class DriveMeta
        {
            public string DeviceId;
            public string DriveLetter;
            public string RootPath;
            public string VolumeLabel;
            public string SerialNumber;
            public string FileSystem;
            public int DriveType;
            public long Size;
            public long FreeSpace;
            public string SafeId;
            public string LocalIndexPath;
            public string DriveIndexPath;
        }

        private DriveMeta BuildDriveMeta(string targetPath)
        {
            string full = Path.GetFullPath(targetPath);
            string root = Path.GetPathRoot(full);
            string letter = root.TrimEnd('\\', ':');
            string volLabel = "";
            string serial = "";
            string fs = "";
            int dtype = 0;
            long size = 0;
            long free = 0;

            try
            {
                using (var searcher = new ManagementObjectSearcher(string.Format(
                    "SELECT DeviceID, VolumeName, VolumeSerialNumber, FileSystem, DriveType, Size, FreeSpace FROM Win32_LogicalDisk WHERE DeviceID='{0}:'",
                    letter)))
                {
                    foreach (ManagementObject obj in searcher.Get())
                    {
                        volLabel = SanitizeId(Convert.ToString(obj["VolumeName"]));
                        serial = Convert.ToString(obj["VolumeSerialNumber"]) ?? "";
                        fs = Convert.ToString(obj["FileSystem"]) ?? "";
                        if (obj["DriveType"] != null) dtype = Convert.ToInt32(obj["DriveType"]);
                        if (obj["Size"] != null) size = Convert.ToInt64(obj["Size"]);
                        if (obj["FreeSpace"] != null) free = Convert.ToInt64(obj["FreeSpace"]);
                        break;
                    }
                }
            }
            catch { }

            string safeId;
            if (!string.IsNullOrEmpty(serial))
            {
                safeId = !string.IsNullOrEmpty(volLabel)
                    ? (volLabel + "_" + serial)
                    : ("Drive_" + letter + "_" + serial);
            }
            else
            {
                safeId = "Path_" + SanitizeId(full).Trim('_');
            }

            return new DriveMeta
            {
                DeviceId = letter + ":",
                DriveLetter = letter,
                RootPath = full,
                VolumeLabel = volLabel,
                SerialNumber = serial,
                FileSystem = fs,
                DriveType = dtype,
                Size = size,
                FreeSpace = free,
                SafeId = safeId,
                LocalIndexPath = Path.Combine(_indexesDir, safeId + ".master.csv"),
                DriveIndexPath = Path.Combine(full, ".NasMasterIndex", "nas_master_index.csv")
            };
        }

        private static string SanitizeId(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            var sb = new StringBuilder(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-')
                    sb.Append(c);
                else
                    sb.Append('_');
            }
            return sb.ToString();
        }

        private string ResolveBestIndexPath(string targetPath)
        {
            DriveMeta m = BuildDriveMeta(targetPath);
            bool hasLocal = File.Exists(m.LocalIndexPath);
            bool hasDrive = File.Exists(m.DriveIndexPath);
            if (hasLocal && hasDrive)
            {
                DateTime lt = File.GetLastWriteTimeUtc(m.LocalIndexPath);
                DateTime dt = File.GetLastWriteTimeUtc(m.DriveIndexPath);
                return (dt > lt) ? m.DriveIndexPath : m.LocalIndexPath;
            }
            if (hasDrive) return m.DriveIndexPath;
            return m.LocalIndexPath;
        }

        private List<Dictionary<string, object>> GetDrivesWithCatalogInfo()
        {
            var list = new List<Dictionary<string, object>>();
            try
            {
                using (var searcher = new ManagementObjectSearcher(
                    "SELECT DeviceID, VolumeName, VolumeSerialNumber, FileSystem, DriveType, Size, FreeSpace FROM Win32_LogicalDisk"))
                {
                    foreach (ManagementObject obj in searcher.Get())
                    {
                        string devId = Convert.ToString(obj["DeviceID"]);
                        if (string.IsNullOrEmpty(devId)) continue;
                        int dtype = obj["DriveType"] != null ? Convert.ToInt32(obj["DriveType"]) : 0;
                        if (dtype != 2 && dtype != 3) continue; // Removable (2) or Fixed (3)

                        string root = devId + "\\";
                        if (!Directory.Exists(root)) continue;

                        long size = obj["Size"] != null ? Convert.ToInt64(obj["Size"]) : 0;
                        long free = obj["FreeSpace"] != null ? Convert.ToInt64(obj["FreeSpace"]) : 0;
                        if (size <= 0) continue;

                        string rawLabel = Convert.ToString(obj["VolumeName"]) ?? "";
                        DriveMeta meta = BuildDriveMeta(root);
                        string bestIdx = ResolveBestIndexPath(root);

                        var item = new Dictionary<string, object>();
                        item["driveLetter"] = meta.DriveLetter;
                        item["rootPath"] = root;
                        item["volumeLabel"] = string.IsNullOrEmpty(rawLabel) ? ("Local Disk (" + devId + ")") : rawLabel;
                        item["fileSystem"] = meta.FileSystem;
                        item["driveType"] = dtype == 2 ? "Removable" : "Fixed";
                        item["isSystemDrive"] = string.Equals(meta.DriveLetter, "C", StringComparison.OrdinalIgnoreCase);
                        item["isLikelyExternal"] = string.Equals(meta.FileSystem, "exFAT", StringComparison.OrdinalIgnoreCase) || dtype == 2;
                        item["totalBytes"] = size;
                        item["freeBytes"] = free;
                        item["usedBytes"] = Math.Max(0, size - free);
                        item["safeId"] = meta.SafeId;

                        if (File.Exists(bestIdx))
                        {
                            var stats = ReadIndexStatsQuick(bestIdx);
                            item["hasCatalog"] = true;
                            item["catalogStats"] = stats;
                        }
                        else
                        {
                            item["hasCatalog"] = false;
                            item["catalogStats"] = null;
                        }
                        list.Add(item);
                    }
                }
            }
            catch { }
            return list;
        }

        private static Dictionary<string, object> ReadIndexStatsQuick(string indexPath)
        {
            long totalFiles = 0;
            long hashedFiles = 0;
            long totalBytes = 0;

            using (var fs = new FileStream(indexPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var sr = new StreamReader(fs, Encoding.UTF8))
            {
                sr.ReadLine(); // header
                string line;
                while ((line = sr.ReadLine()) != null)
                {
                    if (line.Length == 0) continue;
                    // Parse last 3 comma fields from end (Size,Ticks,Sha256) safely without allocating full CSV parser
                    int c3 = line.LastIndexOf(',');
                    if (c3 < 0) continue;
                    int c2 = line.LastIndexOf(',', c3 - 1);
                    if (c2 < 0) continue;
                    int c1 = line.LastIndexOf(',', c2 - 1);
                    if (c1 < 0) continue;

                    long sz;
                    if (long.TryParse(line.Substring(c1 + 1, c2 - c1 - 1), out sz))
                    {
                        totalBytes += sz;
                    }
                    totalFiles++;
                    if (c3 < line.Length - 1)
                    {
                        hashedFiles++;
                    }
                }
            }

            string mode = "MetadataOnly";
            if (totalFiles > 0 && hashedFiles == totalFiles) mode = "Full";
            else if (hashedFiles > 0) mode = "Hybrid";

            var d = new Dictionary<string, object>();
            d["indexPath"] = indexPath;
            d["totalFiles"] = totalFiles;
            d["hashedFiles"] = hashedFiles;
            d["totalBytes"] = totalBytes;
            d["mode"] = mode;
            d["lastUpdatedUtc"] = File.GetLastWriteTimeUtc(indexPath).ToString("o");
            return d;
        }

        private List<Dictionary<string, object>> GetCatalogList()
        {
            var results = new List<Dictionary<string, object>>();
            var drives = GetDrivesWithCatalogInfo();
            var seenIndexFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < drives.Count; i++)
            {
                var drv = drives[i];
                bool hasCat = (bool)drv["hasCatalog"];
                string safeId = Convert.ToString(drv["safeId"]);
                string localPath = Path.Combine(_indexesDir, safeId + ".master.csv");
                if (File.Exists(localPath)) seenIndexFiles.Add(Path.GetFileName(localPath));

                var row = new Dictionary<string, object>();
                row["name"] = drv["volumeLabel"];
                row["driveLetter"] = drv["driveLetter"];
                row["targetPath"] = drv["rootPath"];
                row["safeId"] = safeId;
                row["serialNumber"] = ExtractSerialFromSafeId(safeId);
                row["fileSystem"] = drv["fileSystem"];
                row["isMounted"] = true;
                row["hasCatalog"] = hasCat;
                row["stats"] = drv["catalogStats"];
                results.Add(row);
            }

            // Also include offline / unplugged drive catalogs saved in indexes\
            if (Directory.Exists(_indexesDir))
            {
                string[] files = Directory.GetFiles(_indexesDir, "*.master.csv");
                for (int i = 0; i < files.Length; i++)
                {
                    string fn = Path.GetFileName(files[i]);
                    if (seenIndexFiles.Contains(fn)) continue;
                    string safeId = fn.Substring(0, fn.Length - ".master.csv".Length);
                    var row = new Dictionary<string, object>();
                    row["name"] = safeId + " (Offline)";
                    row["driveLetter"] = null;
                    row["targetPath"] = null;
                    row["safeId"] = safeId;
                    row["serialNumber"] = ExtractSerialFromSafeId(safeId);
                    row["fileSystem"] = "";
                    row["isMounted"] = false;
                    row["hasCatalog"] = true;
                    row["stats"] = ReadIndexStatsQuick(files[i]);
                    results.Add(row);
                }
            }

            return results;
        }

        private static string ExtractSerialFromSafeId(string safeId)
        {
            if (string.IsNullOrEmpty(safeId)) return "";
            int idx = safeId.LastIndexOf('_');
            return (idx >= 0 && idx < safeId.Length - 1) ? safeId.Substring(idx + 1) : safeId;
        }

        private Dictionary<string, object> ListDirectoryOrCatalog(string rawPath, string catalogId, string subPath)
        {
            if (!string.IsNullOrWhiteSpace(catalogId))
            {
                return ListOfflineCatalogFolder(catalogId.Trim(), subPath ?? "");
            }

            var d = new Dictionary<string, object>();
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                d["exists"] = false;
                d["offline"] = false;
                d["path"] = "";
                d["parentPath"] = null;
                d["items"] = new List<object>();
                return d;
            }

            string full = Path.GetFullPath(rawPath.Trim());
            if (!Directory.Exists(full))
            {
                // Fallback: if drive root has a saved catalog in indexes\, indicate offline availability
                d["exists"] = false;
                d["offline"] = false;
                d["path"] = full;
                d["parentPath"] = null;
                d["items"] = new List<object>();
                d["error"] = "Path not found or drive disconnected.";
                return d;
            }

            string root = Path.GetPathRoot(full);
            string parentPath = null;
            if (!string.Equals(full.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                DirectoryInfo par = Directory.GetParent(full);
                if (par != null) parentPath = par.FullName;
            }

            var dirs = new List<Dictionary<string, object>>();
            var files = new List<Dictionary<string, object>>();
            long totalBytes = 0;
            bool truncated = false;
            const int maxItems = 2500;

            try
            {
                var di = new DirectoryInfo(full);
                foreach (FileSystemInfo fsi in di.EnumerateFileSystemInfos())
                {
                    if (dirs.Count + files.Count >= maxItems)
                    {
                        truncated = true;
                        break;
                    }
                    if ((fsi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    string name = fsi.Name;
                    if (string.Equals(name, "$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(name, "System Volume Information", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var dirInfo = fsi as DirectoryInfo;
                    if (dirInfo != null)
                    {
                        var row = new Dictionary<string, object>();
                        row["name"] = name;
                        row["fullPath"] = dirInfo.FullName;
                        row["isDir"] = true;
                        row["size"] = 0L;
                        row["modified"] = dirInfo.LastWriteTime.ToString("yyyy-MM-dd HH:mm");
                        row["modifiedTicks"] = dirInfo.LastWriteTimeUtc.Ticks;
                        row["status"] = "";
                        dirs.Add(row);
                    }
                    else
                    {
                        var fileInfo = fsi as FileInfo;
                        if (fileInfo != null)
                        {
                            totalBytes += fileInfo.Length;
                            var row = new Dictionary<string, object>();
                            row["name"] = name;
                            row["fullPath"] = fileInfo.FullName;
                            row["isDir"] = false;
                            row["size"] = fileInfo.Length;
                            row["modified"] = fileInfo.LastWriteTime.ToString("yyyy-MM-dd HH:mm");
                            row["modifiedTicks"] = fileInfo.LastWriteTimeUtc.Ticks;
                            row["status"] = "";
                            files.Add(row);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                d["error"] = ex.Message;
            }

            dirs.Sort(delegate(Dictionary<string, object> a, Dictionary<string, object> b)
            {
                return string.Compare(Convert.ToString(a["name"]), Convert.ToString(b["name"]), StringComparison.OrdinalIgnoreCase);
            });
            files.Sort(delegate(Dictionary<string, object> a, Dictionary<string, object> b)
            {
                return string.Compare(Convert.ToString(a["name"]), Convert.ToString(b["name"]), StringComparison.OrdinalIgnoreCase);
            });

            var items = new List<Dictionary<string, object>>(dirs.Count + files.Count);
            items.AddRange(dirs);
            items.AddRange(files);

            d["exists"] = true;
            d["offline"] = false;
            d["path"] = full;
            d["parentPath"] = parentPath;
            d["dirCount"] = dirs.Count;
            d["fileCount"] = files.Count;
            d["totalBytes"] = totalBytes;
            d["truncated"] = truncated;
            d["items"] = items;
            return d;
        }

        private Dictionary<string, object> ListOfflineCatalogFolder(string safeId, string rawSubPath)
        {
            string idxFile = Path.Combine(_indexesDir, SanitizeId(safeId) + ".master.csv");
            var d = new Dictionary<string, object>();
            if (!File.Exists(idxFile))
            {
                d["exists"] = false;
                d["offline"] = true;
                d["error"] = "Catalog file not found.";
                d["items"] = new List<object>();
                return d;
            }

            string cleanSub = (rawSubPath ?? "").Replace('/', '\\').Trim('\\');
            string prefix = string.IsNullOrEmpty(cleanSub) ? "" : (cleanSub + "\\");
            string parentSub = null;
            if (!string.IsNullOrEmpty(cleanSub))
            {
                int lastSlash = cleanSub.LastIndexOf('\\');
                parentSub = lastSlash > 0 ? cleanSub.Substring(0, lastSlash) : "";
            }

            var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var dirs = new List<Dictionary<string, object>>();
            var files = new List<Dictionary<string, object>>();
            long totalBytes = 0;
            bool truncated = false;
            const int maxItems = 2500;

            List<IndexEntry> entries = FastEngine.LoadMasterIndex(idxFile);
            for (int i = 0; i < entries.Count; i++)
            {
                if (dirs.Count + files.Count >= maxItems)
                {
                    truncated = true;
                    break;
                }
                IndexEntry e = entries[i];
                string rel = (e.RelativePath ?? "").Replace('/', '\\').TrimStart('\\');
                if (!string.IsNullOrEmpty(prefix))
                {
                    if (!rel.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    rel = rel.Substring(prefix.Length);
                }
                if (string.IsNullOrEmpty(rel)) continue;

                int slash = rel.IndexOf('\\');
                if (slash >= 0)
                {
                    string dirName = rel.Substring(0, slash);
                    if (seenDirs.Add(dirName))
                    {
                        var row = new Dictionary<string, object>();
                        row["name"] = dirName;
                        row["fullPath"] = string.IsNullOrEmpty(cleanSub) ? dirName : (cleanSub + "\\" + dirName);
                        row["isDir"] = true;
                        row["size"] = 0L;
                        row["modified"] = "";
                        row["modifiedTicks"] = 0L;
                        row["status"] = "OFFLINE";
                        dirs.Add(row);
                    }
                }
                else
                {
                    totalBytes += e.Size;
                    var row = new Dictionary<string, object>();
                    row["name"] = rel;
                    row["fullPath"] = string.IsNullOrEmpty(cleanSub) ? rel : (cleanSub + "\\" + rel);
                    row["isDir"] = false;
                    row["size"] = e.Size;
                    row["modified"] = e.LastWriteUtcTicks > 0
                        ? DateTime.FromFileTimeUtc(e.LastWriteUtcTicks).ToLocalTime().ToString("yyyy-MM-dd HH:mm")
                        : "";
                    row["modifiedTicks"] = e.LastWriteUtcTicks;
                    row["status"] = string.IsNullOrEmpty(e.Sha256) ? "META" : "OFFLINE";
                    files.Add(row);
                }
            }

            dirs.Sort(delegate(Dictionary<string, object> a, Dictionary<string, object> b)
            {
                return string.Compare(Convert.ToString(a["name"]), Convert.ToString(b["name"]), StringComparison.OrdinalIgnoreCase);
            });
            files.Sort(delegate(Dictionary<string, object> a, Dictionary<string, object> b)
            {
                return string.Compare(Convert.ToString(a["name"]), Convert.ToString(b["name"]), StringComparison.OrdinalIgnoreCase);
            });

            var items = new List<Dictionary<string, object>>(dirs.Count + files.Count);
            items.AddRange(dirs);
            items.AddRange(files);

            d["exists"] = true;
            d["offline"] = true;
            d["catalogId"] = safeId;
            d["path"] = cleanSub;
            d["parentPath"] = parentSub;
            d["dirCount"] = dirs.Count;
            d["fileCount"] = files.Count;
            d["totalBytes"] = totalBytes;
            d["truncated"] = truncated;
            d["items"] = items;
            return d;
        }

        private static Dictionary<string, object> ValidatePathInfo(string inputPath)
        {
            var d = new Dictionary<string, object>();
            if (string.IsNullOrWhiteSpace(inputPath))
            {
                d["exists"] = false;
                d["error"] = "Path is empty.";
                return d;
            }
            try
            {
                string full = Path.GetFullPath(inputPath.Trim());
                bool exists = Directory.Exists(full);
                d["path"] = full;
                d["exists"] = exists;
                d["isDir"] = exists;
                if (exists)
                {
                    string root = Path.GetPathRoot(full);
                    var di = new DriveInfo(root);
                    d["driveLetter"] = root.TrimEnd('\\', ':');
                    d["freeBytes"] = di.AvailableFreeSpace;
                    d["totalBytes"] = di.TotalSize;
                    d["fileSystem"] = di.DriveFormat;
                }
            }
            catch (Exception ex)
            {
                d["exists"] = false;
                d["error"] = ex.Message;
            }
            return d;
        }

        private static void OpenInExplorer(string target)
        {
            if (string.IsNullOrWhiteSpace(target)) return;
            if (File.Exists(target))
            {
                Process.Start("explorer.exe", "/select,\"" + target + "\"");
            }
            else if (Directory.Exists(target))
            {
                Process.Start("explorer.exe", "\"" + target + "\"");
            }
        }

        private void OpenHtmlReport(string target)
        {
            if (string.IsNullOrWhiteSpace(target)) return;
            string full = Path.GetFullPath(target);
            if (!full.StartsWith(_reportsDir, StringComparison.OrdinalIgnoreCase)) return;
            if (!full.EndsWith(".html", StringComparison.OrdinalIgnoreCase)) return;
            if (File.Exists(full))
            {
                Process.Start(new ProcessStartInfo { FileName = full, UseShellExecute = true });
            }
        }

        // ---------------- Jobs Execution ----------------

        private static string[] MergeDefaultExcludes(string[] userExcludes)
        {
            var defaults = new[]
            {
                "Windows", "Windows.old", "Windows.old(1)", "Windows10Upgrade",
                "WindowsApps", "Program Files", "Program Files (x86)", "WpSystem",
                "WUDownloadCache", "PerfLogs", ".git", "node_modules",
                ".Spotlight-V100", ".fseventsd", ".Trashes", ".TemporaryItems"
            };
            if (userExcludes == null || userExcludes.Length == 0) return defaults;
            var set = new HashSet<string>(defaults, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < userExcludes.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(userExcludes[i])) set.Add(userExcludes[i].Trim());
            }
            return set.ToArray();
        }

        private GuiJob StartCatalogUpdateJob(string targetPath, bool metadataOnly, int maxThreads, string[] excludeDirs)
        {
            if (string.IsNullOrWhiteSpace(targetPath) || !Directory.Exists(targetPath))
                throw new ArgumentException("Target drive or folder does not exist.");

            string fullTarget = Path.GetFullPath(targetPath);
            GuiJob job = CreateJob("catalog_update", "Drive Catalog: " + fullTarget);
            string[] mergedExcludes = MergeDefaultExcludes(excludeDirs);

            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                try
                {
                    DriveMeta meta = BuildDriveMeta(fullTarget);
                    if (!File.Exists(meta.DriveIndexPath) && File.Exists(meta.LocalIndexPath))
                    {
                        string idxDir = Path.GetDirectoryName(meta.DriveIndexPath);
                        if (!Directory.Exists(idxDir)) Directory.CreateDirectory(idxDir);
                        File.Copy(meta.LocalIndexPath, meta.DriveIndexPath, true);
                    }

                    var sw = Stopwatch.StartNew();
                    IndexUpdateResult res = FastEngine.BuildOrUpdateMasterIndex(
                        fullTarget,
                        meta.DriveIndexPath,
                        mergedExcludes,
                        Math.Max(1, maxThreads),
                        !metadataOnly,
                        job.Cts.Token,
                        delegate(ProgressInfo p)
                        {
                            double mbps = (sw.Elapsed.TotalSeconds > 0.2 && p.ProcessedBytes > 0)
                                ? (p.ProcessedBytes / (1024.0 * 1024.0)) / sw.Elapsed.TotalSeconds
                                : 0;
                            UpdateJobProgress(job, p, mbps);
                        });
                    sw.Stop();

                    File.Copy(meta.DriveIndexPath, meta.LocalIndexPath, true);
                    try
                    {
                        string dir = Path.GetDirectoryName(meta.DriveIndexPath);
                        var di = new DirectoryInfo(dir);
                        di.Attributes = di.Attributes | FileAttributes.Hidden;
                    }
                    catch { }

                    lock (job.SyncRoot)
                    {
                        job.Status = "completed";
                        job.CompletedUtc = DateTime.UtcNow;
                        job.Summary["totalFiles"] = res.TotalFiles;
                        job.Summary["reusedFromIndex"] = res.ReusedFromIndex;
                        job.Summary["newlyHashed"] = res.NewlyHashed;
                        job.Summary["removedMissing"] = res.RemovedMissing;
                        job.Summary["errors"] = res.Errors;
                        job.Summary["totalBytes"] = res.TotalBytes;
                        job.Summary["metadataOnly"] = metadataOnly;
                        job.Summary["durationSec"] = Math.Round(sw.Elapsed.TotalSeconds, 2);
                    }
                    BroadcastEvent("job_completed", SerializeJobSummary(job));
                }
                catch (OperationCanceledException)
                {
                    lock (job.SyncRoot)
                    {
                        job.Status = "cancelled";
                        job.CompletedUtc = DateTime.UtcNow;
                        job.Progress.Stage = "Cancelled";
                        job.Progress.Message = "Catalog update cancelled safely.";
                    }
                    BroadcastEvent("job_cancelled", SerializeJobSummary(job));
                }
                catch (Exception ex)
                {
                    lock (job.SyncRoot)
                    {
                        job.Status = "failed";
                        job.CompletedUtc = DateTime.UtcNow;
                        job.ErrorMessage = ex.Message;
                    }
                    BroadcastEvent("job_failed", SerializeJobSummary(job));
                }
            });

            return job;
        }

        private GuiJob StartDuplicateScanJob(string[] paths, string[] excludeDirs, bool includeEmpty, int maxThreads)
        {
            if (paths == null || paths.Length == 0)
                throw new ArgumentException("Select at least one drive or folder to scan.");

            var resolved = new List<string>();
            for (int i = 0; i < paths.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(paths[i]) && Directory.Exists(paths[i]))
                    resolved.Add(Path.GetFullPath(paths[i]));
            }
            if (resolved.Count == 0)
                throw new ArgumentException("None of the selected paths exist.");

            GuiJob job = CreateJob("duplicate_scan", "Duplicate Scan: " + string.Join(", ", resolved));
            string[] mergedExcludes = MergeDefaultExcludes(excludeDirs);

            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                try
                {
                    var sw = Stopwatch.StartNew();
                    DuplicateScanResult res = FastEngine.FindDuplicates(
                        resolved.ToArray(),
                        mergedExcludes,
                        includeEmpty,
                        Math.Max(1, maxThreads),
                        job.Cts.Token,
                        delegate(ProgressInfo p)
                        {
                            double mbps = (sw.Elapsed.TotalSeconds > 0.2 && p.ProcessedBytes > 0)
                                ? (p.ProcessedBytes / (1024.0 * 1024.0)) / sw.Elapsed.TotalSeconds
                                : 0;
                            UpdateJobProgress(job, p, mbps);
                        });
                    sw.Stop();

                    string csvPath, htmlPath;
                    SaveDuplicateReports(resolved.ToArray(), res, sw.Elapsed.TotalSeconds, out csvPath, out htmlPath);

                    lock (job.SyncRoot)
                    {
                        job.DuplicateResult = res;
                        job.Status = "completed";
                        job.CompletedUtc = DateTime.UtcNow;
                        job.Summary["totalFilesScanned"] = res.TotalFilesScanned;
                        job.Summary["totalBytesScanned"] = res.TotalBytesScanned;
                        job.Summary["emptyFilesSkipped"] = res.EmptyFilesSkipped;
                        job.Summary["accessErrors"] = res.AccessErrors;
                        job.Summary["groupCount"] = res.Groups.Count;
                        job.Summary["totalDuplicateFiles"] = res.TotalDuplicateFiles;
                        job.Summary["totalWastedBytes"] = res.TotalWastedBytes;
                        job.Summary["durationSec"] = Math.Round(sw.Elapsed.TotalSeconds, 2);
                        job.Summary["csvReportPath"] = csvPath;
                        job.Summary["htmlReportPath"] = htmlPath;
                    }
                    BroadcastEvent("job_completed", SerializeJobSummary(job));
                }
                catch (OperationCanceledException)
                {
                    lock (job.SyncRoot)
                    {
                        job.Status = "cancelled";
                        job.CompletedUtc = DateTime.UtcNow;
                        job.Progress.Stage = "Cancelled";
                        job.Progress.Message = "Duplicate scan cancelled.";
                    }
                    BroadcastEvent("job_cancelled", SerializeJobSummary(job));
                }
                catch (Exception ex)
                {
                    lock (job.SyncRoot)
                    {
                        job.Status = "failed";
                        job.CompletedUtc = DateTime.UtcNow;
                        job.ErrorMessage = ex.Message;
                    }
                    BroadcastEvent("job_failed", SerializeJobSummary(job));
                }
            });

            return job;
        }

        private GuiJob StartCzkawkaScanJob(
            string scanMode,
            string[] paths,
            string[] excludeDirs,
            int maxThreads,
            int imageMaxDiff,
            int imageHashSize,
            string musicMethod)
        {
            if (paths == null || paths.Length == 0)
                throw new ArgumentException("Select at least one drive or folder to scan.");

            string czkExe = CzkawkaBridge.FindCzkawkaCli(_nasRoot);
            if (string.IsNullOrEmpty(czkExe))
                throw new InvalidOperationException("Czkawka CLI (windows_czkawka_cli.exe) is not installed. Run: winget install qarmin.czkawka.cli");

            if (scanMode == "similar_videos" && string.IsNullOrEmpty(CzkawkaBridge.FindFfmpeg(_nasRoot)))
                throw new InvalidOperationException("Similar Videos requires ffmpeg. Install it via: winget install Gyan.FFmpeg");

            var resolved = new List<string>();
            for (int i = 0; i < paths.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(paths[i]) && Directory.Exists(paths[i]))
                    resolved.Add(Path.GetFullPath(paths[i]));
            }
            if (resolved.Count == 0)
                throw new ArgumentException("None of the selected paths exist.");

            GuiJob job = CreateJob("duplicate_scan", "Czkawka (" + scanMode + "): " + string.Join(", ", resolved));
            string[] mergedExcludes = MergeDefaultExcludes(excludeDirs);

            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                try
                {
                    var sw = Stopwatch.StartNew();
                    CzkawkaScanResult res = CzkawkaBridge.RunScan(
                        czkExe,
                        scanMode,
                        resolved.ToArray(),
                        mergedExcludes,
                        maxThreads,
                        imageMaxDiff,
                        imageHashSize,
                        musicMethod,
                        job.Cts.Token,
                        delegate(ProgressInfo p) { UpdateJobProgress(job, p, 0); });
                    sw.Stop();

                    string csvPath, htmlPath;
                    SaveCzkawkaReports(resolved.ToArray(), res, sw.Elapsed.TotalSeconds, out csvPath, out htmlPath);

                    lock (job.SyncRoot)
                    {
                        job.CzkawkaResult = res;
                        job.Status = "completed";
                        job.CompletedUtc = DateTime.UtcNow;
                        job.Summary["scanMode"] = scanMode;
                        job.Summary["totalFilesScanned"] = res.Groups.Count > 0 ? res.TotalItemsFound + res.Groups.Count : 0;
                        job.Summary["groupCount"] = res.Groups.Count;
                        job.Summary["totalDuplicateFiles"] = res.TotalItemsFound;
                        job.Summary["totalWastedBytes"] = res.TotalWastedBytes;
                        job.Summary["durationSec"] = Math.Round(sw.Elapsed.TotalSeconds, 2);
                        job.Summary["csvReportPath"] = csvPath;
                        job.Summary["htmlReportPath"] = htmlPath;
                        job.Progress = new ProgressInfo
                        {
                            Stage = "Completed",
                            Percent = 100,
                            Message = string.Format("Found {0:N0} groups / items via Czkawka", res.Groups.Count)
                        };
                    }
                    BroadcastEvent("job_completed", SerializeJobSummary(job));
                }
                catch (OperationCanceledException)
                {
                    lock (job.SyncRoot)
                    {
                        job.Status = "cancelled";
                        job.CompletedUtc = DateTime.UtcNow;
                        job.Progress.Stage = "Cancelled";
                        job.Progress.Message = "Czkawka scan cancelled.";
                    }
                    BroadcastEvent("job_cancelled", SerializeJobSummary(job));
                }
                catch (Exception ex)
                {
                    lock (job.SyncRoot)
                    {
                        job.Status = "failed";
                        job.CompletedUtc = DateTime.UtcNow;
                        job.ErrorMessage = ex.Message;
                    }
                    BroadcastEvent("job_failed", SerializeJobSummary(job));
                }
            });

            return job;
        }

        private GuiJob StartDuplicateFolderScanJob(string[] paths, string[] excludeDirs, int maxThreads)
        {
            if (paths == null || paths.Length == 0)
                throw new ArgumentException("Select at least one drive or folder to scan.");

            var resolved = new List<string>();
            for (int i = 0; i < paths.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(paths[i]) && Directory.Exists(paths[i]))
                    resolved.Add(Path.GetFullPath(paths[i]));
            }
            if (resolved.Count == 0)
                throw new ArgumentException("None of the selected paths exist.");

            GuiJob job = CreateJob("duplicate_scan", "Duplicate Folders: " + string.Join(", ", resolved));
            string[] mergedExcludes = MergeDefaultExcludes(excludeDirs);

            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                try
                {
                    var sw = Stopwatch.StartNew();
                    DuplicateFolderScanResult res = FastEngine.FindDuplicateFolders(
                        resolved.ToArray(),
                        mergedExcludes,
                        Math.Max(1, maxThreads),
                        job.Cts.Token,
                        delegate(ProgressInfo p) { UpdateJobProgress(job, p, 0); });
                    sw.Stop();

                    lock (job.SyncRoot)
                    {
                        job.DuplicateFolderResult = res;
                        job.Status = "completed";
                        job.CompletedUtc = DateTime.UtcNow;
                        job.Summary["scanMode"] = "duplicate_folders";
                        job.Summary["totalFilesScanned"] = res.TotalFilesScanned;
                        job.Summary["groupCount"] = res.Groups.Count;
                        job.Summary["totalDuplicateFiles"] = res.TotalExtraFolders;
                        job.Summary["totalWastedBytes"] = res.TotalWastedBytes;
                        job.Summary["durationSec"] = Math.Round(sw.Elapsed.TotalSeconds, 2);
                    }
                    BroadcastEvent("job_completed", SerializeJobSummary(job));
                }
                catch (OperationCanceledException)
                {
                    lock (job.SyncRoot)
                    {
                        job.Status = "cancelled";
                        job.CompletedUtc = DateTime.UtcNow;
                        job.Progress.Stage = "Cancelled";
                        job.Progress.Message = "Folder scan cancelled.";
                    }
                    BroadcastEvent("job_cancelled", SerializeJobSummary(job));
                }
                catch (Exception ex)
                {
                    lock (job.SyncRoot)
                    {
                        job.Status = "failed";
                        job.CompletedUtc = DateTime.UtcNow;
                        job.ErrorMessage = ex.Message;
                    }
                    BroadcastEvent("job_failed", SerializeJobSummary(job));
                }
            });

            return job;
        }

        private GuiJob StartTransferJob(string action, string[] items, string targetDir, string conflictPolicy, bool deletePermanently)
        {
            if (items == null || items.Length == 0)
                throw new ArgumentException("Select at least one file or folder.");
            if (string.IsNullOrWhiteSpace(targetDir) || !Directory.Exists(targetDir))
                throw new ArgumentException("Target folder does not exist.");

            bool moveMode = string.Equals(action, "move", StringComparison.OrdinalIgnoreCase);
            string fullTargetDir = Path.GetFullPath(targetDir);
            string targetRoot = Path.GetPathRoot(fullTargetDir);
            DriveMeta targetMeta = BuildDriveMeta(targetRoot);
            bool targetHasCatalog = File.Exists(targetMeta.DriveIndexPath) || File.Exists(targetMeta.LocalIndexPath);

            GuiJob job = CreateJob("fs_transfer", (moveMode ? "Move " : "Copy ") + items.Length + " item(s) -> " + fullTargetDir);

            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                var sw = Stopwatch.StartNew();
                var copiedEntries = new List<IndexEntry>();
                var movedFilesToRecycle = new List<Tuple<string, string, string>>();
                var movedDirsToRemove = new List<string>();
                long copiedCount = 0;
                long copiedBytes = 0;
                long skipped = 0;
                long errors = 0;

                try
                {
                    var workItems = new List<Tuple<string, string>>();
                    long totalBytes = 0;

                    for (int i = 0; i < items.Length; i++)
                    {
                        job.Cts.Token.ThrowIfCancellationRequested();
                        string itemPath = items[i];
                        if (string.IsNullOrWhiteSpace(itemPath)) continue;
                        string fullSrc = Path.GetFullPath(itemPath);

                        if (File.Exists(fullSrc))
                        {
                            string destFile = Path.Combine(fullTargetDir, Path.GetFileName(fullSrc));
                            workItems.Add(Tuple.Create(fullSrc, destFile));
                            totalBytes += new FileInfo(fullSrc).Length;
                        }
                        else if (Directory.Exists(fullSrc))
                        {
                            if (fullTargetDir.Equals(fullSrc, StringComparison.OrdinalIgnoreCase) ||
                                fullTargetDir.StartsWith(fullSrc.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                            {
                                throw new InvalidOperationException("Cannot copy or move a folder into itself: " + fullSrc);
                            }

                            string folderName = Path.GetFileName(fullSrc.TrimEnd('\\'));
                            string destFolderBase = Path.Combine(fullTargetDir, folderName);
                            if (!Directory.Exists(destFolderBase)) Directory.CreateDirectory(destFolderBase);

                            long accErr;
                            List<string> errMsgs;
                            var subFiles = FastEngine.WalkFiles(new[] { fullSrc }, null, null, out accErr, out errMsgs, job.Cts.Token, null);
                            for (int f = 0; f < subFiles.Count; f++)
                            {
                                string destFile = Path.Combine(destFolderBase, subFiles[f].RelativePath);
                                workItems.Add(Tuple.Create(subFiles[f].FullPath, destFile));
                                totalBytes += subFiles[f].Size;
                            }
                            if (moveMode) movedDirsToRemove.Add(fullSrc);
                        }
                    }

                    string targetRootTrim = targetRoot.TrimEnd('\\');
                    for (int i = 0; i < workItems.Count; i++)
                    {
                        job.Cts.Token.ThrowIfCancellationRequested();
                        string srcFile = workItems[i].Item1;
                        string destFile = workItems[i].Item2;

                        if (string.Equals(srcFile, destFile, StringComparison.OrdinalIgnoreCase))
                        {
                            skipped++;
                            continue;
                        }
                        if (FastEngine.IsFileLockedOrInUse(srcFile))
                        {
                            skipped++;
                            continue;
                        }

                        bool overwrite = false;
                        if (File.Exists(destFile))
                        {
                            if (string.Equals(conflictPolicy, "Skip", StringComparison.OrdinalIgnoreCase))
                            {
                                skipped++;
                                continue;
                            }
                            if (string.Equals(conflictPolicy, "Overwrite", StringComparison.OrdinalIgnoreCase))
                            {
                                overwrite = true;
                            }
                            else
                            {
                                string dir = Path.GetDirectoryName(destFile);
                                string name = Path.GetFileNameWithoutExtension(destFile);
                                string ext = Path.GetExtension(destFile);
                                int n = 2;
                                do
                                {
                                    destFile = Path.Combine(dir, string.Format("{0} ({1}){2}", name, n, ext));
                                    n++;
                                } while (File.Exists(destFile));
                            }
                        }

                        try
                        {
                            string relInTarget = destFile.Length > targetRootTrim.Length
                                ? destFile.Substring(targetRootTrim.Length).TrimStart('\\')
                                : Path.GetFileName(destFile);
                            long baseBytes = copiedBytes;
                            IndexEntry entry = FastEngine.CopyAndHashFileSafe(
                                srcFile,
                                destFile,
                                relInTarget,
                                overwrite,
                                job.Cts.Token,
                                delegate(long fc, long ft)
                                {
                                    long cur = baseBytes + fc;
                                    double pct = totalBytes > 0 ? (95.0 * cur / totalBytes) : 95.0;
                                    double mbps = sw.Elapsed.TotalSeconds > 0.2 ? (cur / (1024.0 * 1024.0)) / sw.Elapsed.TotalSeconds : 0;
                                    UpdateJobProgress(job, new ProgressInfo
                                    {
                                        Stage = moveMode ? "Moving" : "Copying",
                                        Percent = Math.Min(95.0, pct),
                                        ProcessedItems = i + 1,
                                        TotalItems = workItems.Count,
                                        ProcessedBytes = cur,
                                        TotalBytes = totalBytes,
                                        CurrentPath = srcFile,
                                        Message = string.Format("{0} {1:N0}/{2:N0}: {3}", moveMode ? "Moving" : "Copying", i + 1, workItems.Count, Path.GetFileName(srcFile))
                                    }, mbps);
                                });
                            copiedEntries.Add(entry);
                            copiedBytes += entry.Size;
                            copiedCount++;
                            if (moveMode) movedFilesToRecycle.Add(Tuple.Create(srcFile, destFile, entry.Sha256));
                        }
                        catch (OperationCanceledException) { throw; }
                        catch { errors++; }
                    }

                    if (targetHasCatalog && copiedEntries.Count > 0)
                    {
                        string activeTargetIdx = File.Exists(targetMeta.DriveIndexPath) ? targetMeta.DriveIndexPath : targetMeta.LocalIndexPath;
                        FastEngine.UpsertMasterIndexEntries(activeTargetIdx, copiedEntries);
                        if (File.Exists(targetMeta.DriveIndexPath)) File.Copy(targetMeta.DriveIndexPath, targetMeta.LocalIndexPath, true);
                    }

                    if (moveMode)
                    {
                        for (int i = 0; i < movedFilesToRecycle.Count; i++)
                        {
                            job.Cts.Token.ThrowIfCancellationRequested();
                            var rec = movedFilesToRecycle[i];
                            try
                            {
                                string destHash = FastEngine.ComputeSha256(rec.Item2, job.Cts.Token);
                                if (string.Equals(destHash, rec.Item3, StringComparison.OrdinalIgnoreCase))
                                {
                                    if (deletePermanently) File.Delete(rec.Item1);
                                    else FileSystem.DeleteFile(rec.Item1, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                                }
                            }
                            catch (OperationCanceledException) { throw; }
                            catch { }
                        }
                        for (int d = 0; d < movedDirsToRemove.Count; d++)
                        {
                            try
                            {
                                if (Directory.Exists(movedDirsToRemove[d]) &&
                                    Directory.GetFileSystemEntries(movedDirsToRemove[d]).Length == 0)
                                {
                                    Directory.Delete(movedDirsToRemove[d], false);
                                }
                            }
                            catch { }
                        }
                        PruneCatalogEntriesForFullPaths(movedFilesToRecycle.Select(x => x.Item1));
                    }

                    sw.Stop();
                    lock (job.SyncRoot)
                    {
                        job.Status = "completed";
                        job.CompletedUtc = DateTime.UtcNow;
                        job.Summary["copiedCount"] = copiedCount;
                        job.Summary["copiedBytes"] = copiedBytes;
                        job.Summary["skipped"] = skipped;
                        job.Summary["errors"] = errors;
                        job.Summary["durationSec"] = Math.Round(sw.Elapsed.TotalSeconds, 2);
                        job.Progress = new ProgressInfo
                        {
                            Stage = "Completed",
                            Percent = 100,
                            Message = string.Format("{0} {1:N0} file(s) ({2} errors)", moveMode ? "Moved" : "Copied", copiedCount, errors)
                        };
                    }
                    BroadcastEvent("job_completed", SerializeJobSummary(job));
                }
                catch (OperationCanceledException)
                {
                    if (targetHasCatalog && copiedEntries.Count > 0)
                    {
                        try
                        {
                            string activeTargetIdx = File.Exists(targetMeta.DriveIndexPath) ? targetMeta.DriveIndexPath : targetMeta.LocalIndexPath;
                            FastEngine.UpsertMasterIndexEntries(activeTargetIdx, copiedEntries);
                        }
                        catch { }
                    }
                    lock (job.SyncRoot)
                    {
                        job.Status = "cancelled";
                        job.CompletedUtc = DateTime.UtcNow;
                        job.Progress.Stage = "Cancelled";
                        job.Progress.Message = "Transfer cancelled.";
                    }
                    BroadcastEvent("job_cancelled", SerializeJobSummary(job));
                }
                catch (Exception ex)
                {
                    lock (job.SyncRoot)
                    {
                        job.Status = "failed";
                        job.CompletedUtc = DateTime.UtcNow;
                        job.ErrorMessage = ex.Message;
                    }
                    BroadcastEvent("job_failed", SerializeJobSummary(job));
                }
            });

            return job;
        }

        private Dictionary<string, object> RecyclePathsAndPrune(string[] paths, string jobId)
        {
            if (paths == null || paths.Length == 0)
                throw new ArgumentException("No paths provided.");

            int recycledCount = 0;
            int failedCount = 0;
            var recycledList = new List<string>();
            var errors = new List<string>();

            for (int i = 0; i < paths.Length; i++)
            {
                string raw = paths[i];
                if (string.IsNullOrWhiteSpace(raw)) continue;
                try
                {
                    string full = Path.GetFullPath(raw.Trim());
                    if (File.Exists(full))
                    {
                        FileSystem.DeleteFile(full, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                        recycledCount++;
                        recycledList.Add(full);
                    }
                    else if (Directory.Exists(full))
                    {
                        FileSystem.DeleteDirectory(full, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                        recycledCount++;
                        recycledList.Add(full);
                    }
                }
                catch (Exception ex)
                {
                    failedCount++;
                    if (errors.Count < 20) errors.Add(raw + ": " + ex.Message);
                }
            }

            if (recycledList.Count > 0)
            {
                PruneCatalogEntriesForFullPaths(recycledList);
            }

            if (!string.IsNullOrWhiteSpace(jobId) && recycledList.Count > 0)
            {
                GuiJob job = GetJob(jobId);
                if (job != null)
                {
                    PruneJobDuplicateResults(job, new HashSet<string>(recycledList, StringComparer.OrdinalIgnoreCase));
                }
            }

            var res = new Dictionary<string, object>();
            res["recycledCount"] = recycledCount;
            res["failedCount"] = failedCount;
            res["errors"] = errors;
            return res;
        }

        private void PruneCatalogEntriesForFullPaths(IEnumerable<string> fullPaths)
        {
            var byRoot = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var fp in fullPaths)
            {
                if (string.IsNullOrWhiteSpace(fp)) continue;
                try
                {
                    string full = Path.GetFullPath(fp);
                    string root = Path.GetPathRoot(full);
                    string rel = full.Substring(root.TrimEnd('\\').Length).TrimStart('\\');
                    List<string> list;
                    if (!byRoot.TryGetValue(root, out list))
                    {
                        list = new List<string>();
                        byRoot[root] = list;
                    }
                    list.Add(rel);
                }
                catch { }
            }

            foreach (var kv in byRoot)
            {
                try
                {
                    DriveMeta meta = BuildDriveMeta(kv.Key);
                    if (File.Exists(meta.DriveIndexPath)) FastEngine.RemoveMasterIndexPaths(meta.DriveIndexPath, kv.Value);
                    if (File.Exists(meta.LocalIndexPath)) FastEngine.RemoveMasterIndexPaths(meta.LocalIndexPath, kv.Value);
                }
                catch { }
            }
        }

        private static void PruneJobDuplicateResults(GuiJob job, HashSet<string> removedPaths)
        {
            lock (job.SyncRoot)
            {
                if (job.DuplicateResult != null)
                {
                    var kept = new List<DuplicateGroup>();
                    for (int g = 0; g < job.DuplicateResult.Groups.Count; g++)
                    {
                        var grp = job.DuplicateResult.Groups[g];
                        grp.Files = grp.Files.Where(f => !removedPaths.Contains(f.FullPath)).ToList();
                        if (grp.Files.Count >= 2)
                        {
                            grp.FileCount = grp.Files.Count;
                            grp.WastedBytes = grp.SizeBytes * (grp.FileCount - 1);
                            kept.Add(grp);
                        }
                    }
                    job.DuplicateResult.Groups = kept;
                }
                if (job.CzkawkaResult != null)
                {
                    bool singleItemMode = (job.CzkawkaResult.Mode == "broken_files" || job.CzkawkaResult.Mode == "empty_folders");
                    int minKeep = singleItemMode ? 1 : 2;
                    var kept = new List<CzkawkaGroup>();
                    for (int g = 0; g < job.CzkawkaResult.Groups.Count; g++)
                    {
                        var grp = job.CzkawkaResult.Groups[g];
                        grp.Files = grp.Files.Where(f => !removedPaths.Contains(f.FullPath)).ToList();
                        if (grp.Files.Count >= minKeep)
                        {
                            grp.FileCount = grp.Files.Count;
                            kept.Add(grp);
                        }
                    }
                    job.CzkawkaResult.Groups = kept;
                }
                if (job.DuplicateFolderResult != null)
                {
                    var kept = new List<DuplicateFolderGroup>();
                    for (int g = 0; g < job.DuplicateFolderResult.Groups.Count; g++)
                    {
                        var grp = job.DuplicateFolderResult.Groups[g];
                        grp.Folders = grp.Folders.Where(f => !removedPaths.Contains(f.FolderPath)).ToList();
                        if (grp.Folders.Count >= 2)
                        {
                            grp.CopyCount = grp.Folders.Count;
                            grp.WastedBytes = grp.SizeBytes * (grp.CopyCount - 1);
                            kept.Add(grp);
                        }
                    }
                    job.DuplicateFolderResult.Groups = kept;
                }
            }
        }

        private static Dictionary<string, object> ComputeAutoSelectExtras(GuiJob job, string strategy)
        {
            var selected = new List<string>();
            long totalBytes = 0;

            lock (job.SyncRoot)
            {
                if (job.DuplicateResult != null)
                {
                    for (int g = 0; g < job.DuplicateResult.Groups.Count; g++)
                    {
                        var grp = job.DuplicateResult.Groups[g];
                        if (grp.Files.Count < 2) continue;
                        var ordered = OrderFilesToKeepOne(grp.Files.Select(f => Tuple.Create(f.FullPath, f.LastWriteUtcTicks, f.Size)).ToList(), strategy);
                        for (int i = 1; i < ordered.Count; i++)
                        {
                            selected.Add(ordered[i].Item1);
                            totalBytes += ordered[i].Item3;
                        }
                    }
                }
                else if (job.CzkawkaResult != null)
                {
                    bool singleItem = (job.CzkawkaResult.Mode == "broken_files" || job.CzkawkaResult.Mode == "empty_folders");
                    for (int g = 0; g < job.CzkawkaResult.Groups.Count; g++)
                    {
                        var grp = job.CzkawkaResult.Groups[g];
                        if (singleItem)
                        {
                            for (int i = 0; i < grp.Files.Count; i++)
                            {
                                selected.Add(grp.Files[i].FullPath);
                                totalBytes += grp.Files[i].SizeBytes;
                            }
                            continue;
                        }
                        if (grp.Files.Count < 2) continue;
                        var items = grp.Files.Select(f => Tuple.Create(f.FullPath, ParseDateTicks(f.LastModified), f.SizeBytes)).ToList();
                        var ordered = OrderFilesToKeepOne(items, strategy);
                        for (int i = 1; i < ordered.Count; i++)
                        {
                            selected.Add(ordered[i].Item1);
                            totalBytes += ordered[i].Item3;
                        }
                    }
                }
                else if (job.DuplicateFolderResult != null)
                {
                    for (int g = 0; g < job.DuplicateFolderResult.Groups.Count; g++)
                    {
                        var grp = job.DuplicateFolderResult.Groups[g];
                        if (grp.Folders.Count < 2) continue;
                        var items = grp.Folders.Select(f => Tuple.Create(f.FolderPath, ParseDateTicks(f.LastModified), f.TotalBytes)).ToList();
                        var ordered = OrderFilesToKeepOne(items, strategy);
                        for (int i = 1; i < ordered.Count; i++)
                        {
                            selected.Add(ordered[i].Item1);
                            totalBytes += ordered[i].Item3;
                        }
                    }
                }
            }

            var d = new Dictionary<string, object>();
            d["paths"] = selected;
            d["count"] = selected.Count;
            d["totalBytes"] = totalBytes;
            return d;
        }

        private static List<Tuple<string, long, long>> OrderFilesToKeepOne(List<Tuple<string, long, long>> items, string strategy)
        {
            if (string.Equals(strategy, "newest", StringComparison.OrdinalIgnoreCase))
                return items.OrderByDescending(x => x.Item2).ThenBy(x => x.Item1.Length).ToList();
            if (string.Equals(strategy, "shortest", StringComparison.OrdinalIgnoreCase))
                return items.OrderBy(x => x.Item1.Length).ThenBy(x => x.Item1, StringComparer.OrdinalIgnoreCase).ToList();
            return items.OrderBy(x => x.Item2).ThenBy(x => x.Item1.Length).ToList();
        }

        private static long ParseDateTicks(string dtStr)
        {
            DateTime dt;
            return DateTime.TryParse(dtStr, out dt) ? dt.Ticks : 0L;
        }

        private GuiJob StartSyncPreviewJob(string sourcePath, string targetPath, string catalogId, string[] excludeDirs)
        {
            if (string.IsNullOrWhiteSpace(sourcePath) || !Directory.Exists(sourcePath))
                throw new ArgumentException("Source folder does not exist.");

            string fullSource = Path.GetFullPath(sourcePath);
            string indexPath = "";
            string fullTarget = "";
            string targetLabel = "";

            if (!string.IsNullOrWhiteSpace(catalogId))
            {
                indexPath = Path.Combine(_indexesDir, SanitizeId(catalogId.Trim()) + ".master.csv");
                targetLabel = "[" + catalogId.Trim() + "]";
            }
            else
            {
                if (string.IsNullOrWhiteSpace(targetPath))
                    throw new ArgumentException("Target SSD drive or folder is required.");
                fullTarget = Path.GetFullPath(targetPath);
                indexPath = ResolveBestIndexPath(fullTarget);
                targetLabel = fullTarget;
            }

            if (!File.Exists(indexPath))
                throw new InvalidOperationException("No Drive Catalog exists yet for " + targetLabel + ". Create one in Drive Catalogs first.");

            GuiJob job = CreateJob("sync_preview", "Preview: " + fullSource + " -> " + targetLabel);
            string[] mergedExcludes = MergeDefaultExcludes(excludeDirs);

            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                try
                {
                    var sw = Stopwatch.StartNew();
                    string lazyRoot = (!string.IsNullOrEmpty(fullTarget) && Directory.Exists(fullTarget)) ? fullTarget : null;
                    List<IncomingCheckItem> items = FastEngine.CheckIncomingAgainstIndex(
                        fullSource,
                        indexPath,
                        mergedExcludes,
                        lazyRoot,
                        lazyRoot != null,
                        job.Cts.Token,
                        delegate(ProgressInfo p)
                        {
                            UpdateJobProgress(job, p, 0);
                        });
                    sw.Stop();

                    // Mirror local cache if updated lazily on drive index
                    if (!string.IsNullOrEmpty(fullTarget))
                    {
                        DriveMeta meta = BuildDriveMeta(fullTarget);
                        if (lazyRoot != null && File.Exists(meta.DriveIndexPath))
                        {
                            try { File.Copy(meta.DriveIndexPath, meta.LocalIndexPath, true); } catch { }
                        }
                    }

                    long newCount = 0, newBytes = 0, dupDest = 0, dupBatch = 0, inUse = 0, needsCheck = 0, errCount = 0, savedBytes = 0;
                    for (int i = 0; i < items.Count; i++)
                    {
                        IncomingCheckItem it = items[i];
                        if (it.Status == "New") { newCount++; newBytes += it.Size; }
                        else if (it.Status == "DuplicateOnDestination") { dupDest++; savedBytes += it.Size; }
                        else if (it.Status == "DuplicateInBatch") { dupBatch++; savedBytes += it.Size; }
                        else if (it.Status == "InUse") { inUse++; }
                        else if (it.Status == "NeedsTargetCheck") { needsCheck++; }
                        else { errCount++; }
                    }

                    lock (job.SyncRoot)
                    {
                        job.PreviewItems = items;
                        job.Status = "completed";
                        job.CompletedUtc = DateTime.UtcNow;
                        job.Summary["totalIncoming"] = items.Count;
                        job.Summary["newCount"] = newCount;
                        job.Summary["newBytes"] = newBytes;
                        job.Summary["dupDestCount"] = dupDest;
                        job.Summary["dupBatchCount"] = dupBatch;
                        job.Summary["inUseCount"] = inUse;
                        job.Summary["needsTargetCheckCount"] = needsCheck;
                        job.Summary["errorCount"] = errCount;
                        job.Summary["savedBytes"] = savedBytes;
                        job.Summary["durationSec"] = Math.Round(sw.Elapsed.TotalSeconds, 2);
                        job.Summary["indexPath"] = indexPath;
                    }
                    BroadcastEvent("job_completed", SerializeJobSummary(job));
                }
                catch (OperationCanceledException)
                {
                    lock (job.SyncRoot)
                    {
                        job.Status = "cancelled";
                        job.CompletedUtc = DateTime.UtcNow;
                        job.Progress.Stage = "Cancelled";
                        job.Progress.Message = "Preview cancelled.";
                    }
                    BroadcastEvent("job_cancelled", SerializeJobSummary(job));
                }
                catch (Exception ex)
                {
                    lock (job.SyncRoot)
                    {
                        job.Status = "failed";
                        job.CompletedUtc = DateTime.UtcNow;
                        job.ErrorMessage = ex.Message;
                    }
                    BroadcastEvent("job_failed", SerializeJobSummary(job));
                }
            });

            return job;
        }

        private GuiJob StartSyncRunJob(
            string sourcePath,
            string targetPath,
            string targetSubDir,
            string conflictPolicy,
            bool moveMode,
            bool deletePermanently,
            bool fastMetadataInit,
            string[] excludeDirs)
        {
            if (string.IsNullOrWhiteSpace(sourcePath) || !Directory.Exists(sourcePath))
                throw new ArgumentException("Source folder does not exist.");
            if (string.IsNullOrWhiteSpace(targetPath) || !Directory.Exists(targetPath))
                throw new ArgumentException("Target SSD drive is not mounted or does not exist.");

            string fullSource = Path.GetFullPath(sourcePath);
            string fullTarget = Path.GetFullPath(targetPath);
            string[] mergedExcludes = MergeDefaultExcludes(excludeDirs);

            GuiJob job = CreateJob("sync_run", (moveMode ? "Move to SSD: " : "Copy to SSD: ") + fullTarget);

            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                var copiedRecords = new List<Tuple<IndexEntry, string, string>>(); // (entry, srcFull, destFull)
                DriveMeta meta = BuildDriveMeta(fullTarget);
                bool cancelled = false;
                var sw = Stopwatch.StartNew();

                try
                {
                    if (!File.Exists(meta.DriveIndexPath) && File.Exists(meta.LocalIndexPath))
                    {
                        string d = Path.GetDirectoryName(meta.DriveIndexPath);
                        if (!Directory.Exists(d)) Directory.CreateDirectory(d);
                        File.Copy(meta.LocalIndexPath, meta.DriveIndexPath, true);
                    }

                    if (!File.Exists(meta.DriveIndexPath))
                    {
                        UpdateJobProgress(job, new ProgressInfo
                        {
                            Stage = "Building initial Drive Catalog",
                            Percent = 5,
                            Message = fastMetadataInit ? "Creating fast Drive Catalog..." : "Creating full Drive Catalog..."
                        }, 0);

                        FastEngine.BuildOrUpdateMasterIndex(
                            fullTarget,
                            meta.DriveIndexPath,
                            mergedExcludes,
                            4,
                            !fastMetadataInit,
                            job.Cts.Token,
                            delegate(ProgressInfo p) { UpdateJobProgress(job, p, 0); });

                        File.Copy(meta.DriveIndexPath, meta.LocalIndexPath, true);
                    }

                    string activeIndex = ResolveBestIndexPath(fullTarget);
                    List<IncomingCheckItem> items = FastEngine.CheckIncomingAgainstIndex(
                        fullSource,
                        activeIndex,
                        mergedExcludes,
                        fullTarget,
                        true,
                        job.Cts.Token,
                        delegate(ProgressInfo p) { UpdateJobProgress(job, p, 0); });

                    var newItems = new List<IncomingCheckItem>();
                    long totalBytesToCopy = 0;
                    long dupSkipped = 0;
                    long inUseSkipped = 0;
                    for (int i = 0; i < items.Count; i++)
                    {
                        if (items[i].Status == "New")
                        {
                            newItems.Add(items[i]);
                            totalBytesToCopy += items[i].Size;
                        }
                        else if (items[i].Status == "DuplicateOnDestination" || items[i].Status == "DuplicateInBatch")
                        {
                            dupSkipped++;
                        }
                        else if (items[i].Status == "InUse")
                        {
                            inUseSkipped++;
                        }
                    }

                    long copiedBytes = 0;
                    long copiedCount = 0;
                    long conflictSkipped = 0;
                    long copyErrors = 0;
                    string cleanSubDir = (targetSubDir ?? "").Trim('\\', '/');

                    for (int i = 0; i < newItems.Count; i++)
                    {
                        job.Cts.Token.ThrowIfCancellationRequested();
                        IncomingCheckItem item = newItems[i];

                        if (FastEngine.IsFileLockedOrInUse(item.SourceFullPath))
                        {
                            inUseSkipped++;
                            continue;
                        }

                        string relInDest = string.IsNullOrEmpty(cleanSubDir)
                            ? item.SourceRelativePath
                            : Path.Combine(cleanSubDir, item.SourceRelativePath);
                        string destFull = Path.Combine(fullTarget, relInDest);
                        bool overwrite = false;

                        if (File.Exists(destFull))
                        {
                            if (string.Equals(conflictPolicy, "Skip", StringComparison.OrdinalIgnoreCase))
                            {
                                conflictSkipped++;
                                continue;
                            }
                            if (string.Equals(conflictPolicy, "Overwrite", StringComparison.OrdinalIgnoreCase))
                            {
                                overwrite = true;
                            }
                            else
                            {
                                string dir = Path.GetDirectoryName(destFull);
                                string name = Path.GetFileNameWithoutExtension(destFull);
                                string ext = Path.GetExtension(destFull);
                                int n = 2;
                                do
                                {
                                    destFull = Path.Combine(dir, string.Format("{0} ({1}){2}", name, n, ext));
                                    n++;
                                } while (File.Exists(destFull));
                                relInDest = destFull.Substring(fullTarget.TrimEnd('\\').Length).TrimStart('\\');
                            }
                        }

                        try
                        {
                            long fileBaseBytes = copiedBytes;
                            IndexEntry entry = FastEngine.CopyAndHashFileSafe(
                                item.SourceFullPath,
                                destFull,
                                relInDest,
                                overwrite,
                                job.Cts.Token,
                                delegate(long fileCopied, long fileTotal)
                                {
                                    long curAll = fileBaseBytes + fileCopied;
                                    double pct = totalBytesToCopy > 0 ? (100.0 * curAll / totalBytesToCopy) : 100.0;
                                    double mbps = sw.Elapsed.TotalSeconds > 0.2 ? (curAll / (1024.0 * 1024.0)) / sw.Elapsed.TotalSeconds : 0;
                                    UpdateJobProgress(job, new ProgressInfo
                                    {
                                        Stage = "Copying new files",
                                        Percent = Math.Min(95.0, pct),
                                        ProcessedItems = i + 1,
                                        TotalItems = newItems.Count,
                                        ProcessedBytes = curAll,
                                        TotalBytes = totalBytesToCopy,
                                        CurrentPath = item.SourceRelativePath,
                                        Message = string.Format("Copying {0:N0} of {1:N0}: {2}", i + 1, newItems.Count, item.SourceRelativePath)
                                    }, mbps);
                                });

                            copiedBytes += entry.Size;
                            copiedCount++;
                            copiedRecords.Add(Tuple.Create(entry, item.SourceFullPath, destFull));
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch
                        {
                            copyErrors++;
                        }
                    }

                    // 1) Atomically commit Master Index entries BEFORE any source removal
                    if (copiedRecords.Count > 0)
                    {
                        var entries = new List<IndexEntry>(copiedRecords.Count);
                        for (int i = 0; i < copiedRecords.Count; i++) entries.Add(copiedRecords[i].Item1);
                        FastEngine.UpsertMasterIndexEntries(meta.DriveIndexPath, entries);
                        File.Copy(meta.DriveIndexPath, meta.LocalIndexPath, true);
                        try
                        {
                            var di = new DirectoryInfo(Path.GetDirectoryName(meta.DriveIndexPath));
                            di.Attributes = di.Attributes | FileAttributes.Hidden;
                        }
                        catch { }
                    }

                    // 2) Only in Move mode, verify destination SHA-256 & remove source AFTER index commit
                    long movedDeleted = 0;
                    if (moveMode && copiedRecords.Count > 0)
                    {
                        UpdateJobProgress(job, new ProgressInfo
                        {
                            Stage = "Cleaning up Inbox",
                            Percent = 97,
                            ProcessedItems = 0,
                            TotalItems = copiedRecords.Count,
                            Message = deletePermanently ? "Removing verified files permanently..." : "Moving verified files to Recycle Bin..."
                        }, 0);

                        for (int i = 0; i < copiedRecords.Count; i++)
                        {
                            job.Cts.Token.ThrowIfCancellationRequested();
                            var rec = copiedRecords[i];
                            try
                            {
                                string destHash = FastEngine.ComputeSha256(rec.Item3, job.Cts.Token);
                                if (string.Equals(destHash, rec.Item1.Sha256, StringComparison.OrdinalIgnoreCase))
                                {
                                    if (deletePermanently)
                                    {
                                        File.Delete(rec.Item2);
                                    }
                                    else
                                    {
                                        FileSystem.DeleteFile(
                                            rec.Item2,
                                            UIOption.OnlyErrorDialogs,
                                            RecycleOption.SendToRecycleBin);
                                    }
                                    movedDeleted++;
                                }
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch { }
                        }
                    }

                    sw.Stop();
                    lock (job.SyncRoot)
                    {
                        job.Status = "completed";
                        job.CompletedUtc = DateTime.UtcNow;
                        job.Summary["copiedCount"] = copiedCount;
                        job.Summary["copiedBytes"] = copiedBytes;
                        job.Summary["dupSkippedCount"] = dupSkipped;
                        job.Summary["inUseSkippedCount"] = inUseSkipped;
                        job.Summary["conflictSkippedCount"] = conflictSkipped;
                        job.Summary["copyErrors"] = copyErrors;
                        job.Summary["movedRemovedCount"] = movedDeleted;
                        job.Summary["durationSec"] = Math.Round(sw.Elapsed.TotalSeconds, 2);
                        job.Progress = new ProgressInfo
                        {
                            Stage = "Completed",
                            Percent = 100,
                            ProcessedItems = copiedCount,
                            TotalItems = newItems.Count,
                            ProcessedBytes = copiedBytes,
                            TotalBytes = totalBytesToCopy,
                            Message = string.Format("Copied {0:N0} files; skipped {1:N0} duplicates", copiedCount, dupSkipped)
                        };
                    }
                    BroadcastEvent("job_completed", SerializeJobSummary(job));
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                    // Flush completed copies atomically into Master Index on cancel
                    if (copiedRecords.Count > 0)
                    {
                        try
                        {
                            var entries = new List<IndexEntry>(copiedRecords.Count);
                            for (int i = 0; i < copiedRecords.Count; i++) entries.Add(copiedRecords[i].Item1);
                            FastEngine.UpsertMasterIndexEntries(meta.DriveIndexPath, entries);
                            File.Copy(meta.DriveIndexPath, meta.LocalIndexPath, true);
                        }
                        catch { }
                    }

                    lock (job.SyncRoot)
                    {
                        job.Status = "cancelled";
                        job.CompletedUtc = DateTime.UtcNow;
                        job.Summary["copiedBeforeCancel"] = copiedRecords.Count;
                        job.Progress.Stage = "Cancelled";
                        job.Progress.Message = string.Format("Cancelled safely. {0:N0} completed files saved to Drive Catalog.", copiedRecords.Count);
                    }
                    BroadcastEvent("job_cancelled", SerializeJobSummary(job));
                }
                catch (Exception ex)
                {
                    if (!cancelled && copiedRecords.Count > 0)
                    {
                        try
                        {
                            var entries = new List<IndexEntry>(copiedRecords.Count);
                            for (int i = 0; i < copiedRecords.Count; i++) entries.Add(copiedRecords[i].Item1);
                            FastEngine.UpsertMasterIndexEntries(meta.DriveIndexPath, entries);
                            File.Copy(meta.DriveIndexPath, meta.LocalIndexPath, true);
                        }
                        catch { }
                    }

                    lock (job.SyncRoot)
                    {
                        job.Status = "failed";
                        job.CompletedUtc = DateTime.UtcNow;
                        job.ErrorMessage = ex.Message;
                    }
                    BroadcastEvent("job_failed", SerializeJobSummary(job));
                }
            });

            return job;
        }

        // ---------------- Pagination & Reporting ----------------

        private static Dictionary<string, object> QueryJobResults(GuiJob job, int page, int pageSize, string q, string status, string sort)
        {
            if (page < 1) page = 1;
            if (pageSize < 1) pageSize = 100;
            if (pageSize > 500) pageSize = 500;
            string needle = (q ?? "").Trim();

            var res = new Dictionary<string, object>();

            if (job.Type == "duplicate_scan" && job.DuplicateResult != null)
            {
                IEnumerable<DuplicateGroup> query = job.DuplicateResult.Groups;
                if (!string.IsNullOrEmpty(needle))
                {
                    query = query.Where(delegate(DuplicateGroup g)
                    {
                        if (g.Sha256 != null && g.Sha256.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                        for (int i = 0; i < g.Files.Count; i++)
                        {
                            if (g.Files[i].FullPath.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                        }
                        return false;
                    });
                }

                if (string.Equals(sort, "copies", StringComparison.OrdinalIgnoreCase))
                    query = query.OrderByDescending(g => g.FileCount).ThenByDescending(g => g.WastedBytes);
                else if (string.Equals(sort, "size", StringComparison.OrdinalIgnoreCase))
                    query = query.OrderByDescending(g => g.SizeBytes);
                else
                    query = query.OrderByDescending(g => g.WastedBytes);

                var filtered = query.ToList();
                int total = filtered.Count;
                var pageItems = filtered.Skip((page - 1) * pageSize).Take(pageSize).Select(delegate(DuplicateGroup g)
                {
                    var gd = new Dictionary<string, object>();
                    gd["groupId"] = g.GroupId;
                    gd["sizeBytes"] = g.SizeBytes;
                    gd["sha256"] = g.Sha256;
                    gd["fileCount"] = g.FileCount;
                    gd["wastedBytes"] = g.WastedBytes;
                    var flist = new List<Dictionary<string, object>>(g.Files.Count);
                    for (int i = 0; i < g.Files.Count; i++)
                    {
                        var f = g.Files[i];
                        var fd = new Dictionary<string, object>();
                        fd["fullPath"] = f.FullPath;
                        fd["lastModified"] = DateTime.FromFileTimeUtc(f.LastWriteUtcTicks).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
                        flist.Add(fd);
                    }
                    gd["files"] = flist;
                    return gd;
                }).ToList();

                res["total"] = total;
                res["page"] = page;
                res["pageSize"] = pageSize;
                res["totalPages"] = Math.Max(1, (int)Math.Ceiling((double)total / pageSize));
                res["items"] = pageItems;
                return res;
            }

            if (job.Type == "duplicate_scan" && job.CzkawkaResult != null)
            {
                IEnumerable<CzkawkaGroup> query = job.CzkawkaResult.Groups;
                if (!string.IsNullOrEmpty(needle))
                {
                    query = query.Where(delegate(CzkawkaGroup g)
                    {
                        if (g.HashOrKey != null && g.HashOrKey.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                        for (int i = 0; i < g.Files.Count; i++)
                        {
                            var f = g.Files[i];
                            if ((f.FullPath != null && f.FullPath.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0) ||
                                (f.Details != null && f.Details.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0))
                                return true;
                        }
                        return false;
                    });
                }

                if (string.Equals(sort, "copies", StringComparison.OrdinalIgnoreCase))
                    query = query.OrderByDescending(g => g.FileCount).ThenByDescending(g => g.WastedBytes);
                else if (string.Equals(sort, "size", StringComparison.OrdinalIgnoreCase))
                    query = query.OrderByDescending(g => g.SizeBytes);
                else
                    query = query.OrderByDescending(g => g.WastedBytes).ThenByDescending(g => g.SizeBytes);

                var filtered = query.ToList();
                int total = filtered.Count;
                var pageItems = filtered.Skip((page - 1) * pageSize).Take(pageSize).Select(delegate(CzkawkaGroup g)
                {
                    var gd = new Dictionary<string, object>();
                    gd["groupId"] = g.GroupId;
                    gd["sizeBytes"] = g.SizeBytes;
                    gd["sha256"] = g.HashOrKey;
                    gd["badge"] = g.Badge;
                    gd["fileCount"] = g.FileCount;
                    gd["wastedBytes"] = g.WastedBytes;
                    var flist = new List<Dictionary<string, object>>(g.Files.Count);
                    for (int i = 0; i < g.Files.Count; i++)
                    {
                        var f = g.Files[i];
                        var fd = new Dictionary<string, object>();
                        fd["fullPath"] = f.FullPath;
                        fd["lastModified"] = f.LastModified;
                        fd["details"] = f.Details;
                        fd["sizeBytes"] = f.SizeBytes;
                        flist.Add(fd);
                    }
                    gd["files"] = flist;
                    return gd;
                }).ToList();

                res["total"] = total;
                res["page"] = page;
                res["pageSize"] = pageSize;
                res["totalPages"] = Math.Max(1, (int)Math.Ceiling((double)total / pageSize));
                res["items"] = pageItems;
                return res;
            }

            if (job.Type == "duplicate_scan" && job.DuplicateFolderResult != null)
            {
                IEnumerable<DuplicateFolderGroup> query = job.DuplicateFolderResult.Groups;
                if (!string.IsNullOrEmpty(needle))
                {
                    query = query.Where(delegate(DuplicateFolderGroup g)
                    {
                        for (int i = 0; i < g.Folders.Count; i++)
                        {
                            if (g.Folders[i].FolderPath.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                        }
                        return false;
                    });
                }

                if (string.Equals(sort, "copies", StringComparison.OrdinalIgnoreCase))
                    query = query.OrderByDescending(g => g.CopyCount).ThenByDescending(g => g.WastedBytes);
                else if (string.Equals(sort, "size", StringComparison.OrdinalIgnoreCase))
                    query = query.OrderByDescending(g => g.SizeBytes);
                else
                    query = query.OrderByDescending(g => g.WastedBytes);

                var filtered = query.ToList();
                int total = filtered.Count;
                var pageItems = filtered.Skip((page - 1) * pageSize).Take(pageSize).Select(delegate(DuplicateFolderGroup g)
                {
                    var gd = new Dictionary<string, object>();
                    gd["groupId"] = g.GroupId;
                    gd["sizeBytes"] = g.SizeBytes;
                    gd["sha256"] = g.FolderSignature;
                    gd["badge"] = "Dup Folder";
                    gd["isDir"] = true;
                    gd["fileCount"] = g.CopyCount;
                    gd["wastedBytes"] = g.WastedBytes;
                    var flist = new List<Dictionary<string, object>>(g.Folders.Count);
                    for (int i = 0; i < g.Folders.Count; i++)
                    {
                        var f = g.Folders[i];
                        var fd = new Dictionary<string, object>();
                        fd["fullPath"] = f.FolderPath;
                        fd["lastModified"] = f.LastModified;
                        fd["details"] = string.Format("{0:N0} files inside", f.FileCount);
                        fd["sizeBytes"] = f.TotalBytes;
                        flist.Add(fd);
                    }
                    gd["files"] = flist;
                    return gd;
                }).ToList();

                res["total"] = total;
                res["page"] = page;
                res["pageSize"] = pageSize;
                res["totalPages"] = Math.Max(1, (int)Math.Ceiling((double)total / pageSize));
                res["items"] = pageItems;
                return res;
            }

            if (job.Type == "sync_preview" && job.PreviewItems != null)
            {
                IEnumerable<IncomingCheckItem> query = job.PreviewItems;
                if (!string.IsNullOrEmpty(status) && !string.Equals(status, "All", StringComparison.OrdinalIgnoreCase))
                {
                    query = query.Where(it => string.Equals(it.Status, status, StringComparison.OrdinalIgnoreCase));
                }
                if (!string.IsNullOrEmpty(needle))
                {
                    query = query.Where(it =>
                        (it.SourceRelativePath != null && it.SourceRelativePath.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0) ||
                        (it.ExistingMatchPath != null && it.ExistingMatchPath.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0));
                }

                if (string.Equals(sort, "size", StringComparison.OrdinalIgnoreCase))
                    query = query.OrderByDescending(it => it.Size);
                else if (string.Equals(sort, "status", StringComparison.OrdinalIgnoreCase))
                    query = query.OrderBy(it => it.Status).ThenBy(it => it.SourceRelativePath, StringComparer.OrdinalIgnoreCase);
                else
                    query = query.OrderBy(it => it.SourceRelativePath, StringComparer.OrdinalIgnoreCase);

                var filtered = query.ToList();
                int total = filtered.Count;
                var pageItems = filtered.Skip((page - 1) * pageSize).Take(pageSize).ToList();

                res["total"] = total;
                res["page"] = page;
                res["pageSize"] = pageSize;
                res["totalPages"] = Math.Max(1, (int)Math.Ceiling((double)total / pageSize));
                res["items"] = pageItems;
                return res;
            }

            if (job.Type == "duplicate_scan" && job.CzkawkaResult != null)
            {
                IEnumerable<CzkawkaGroup> query = job.CzkawkaResult.Groups;
                if (!string.IsNullOrEmpty(needle))
                {
                    query = query.Where(delegate(CzkawkaGroup g)
                    {
                        if (g.HashOrKey != null && g.HashOrKey.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                        for (int i = 0; i < g.Files.Count; i++)
                        {
                            var f = g.Files[i];
                            if ((f.FullPath != null && f.FullPath.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0) ||
                                (f.Details != null && f.Details.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0))
                                return true;
                        }
                        return false;
                    });
                }

                if (string.Equals(sort, "copies", StringComparison.OrdinalIgnoreCase))
                    query = query.OrderByDescending(g => g.FileCount).ThenByDescending(g => g.WastedBytes);
                else if (string.Equals(sort, "size", StringComparison.OrdinalIgnoreCase))
                    query = query.OrderByDescending(g => g.SizeBytes);
                else
                    query = query.OrderByDescending(g => g.WastedBytes).ThenByDescending(g => g.SizeBytes);

                var filtered = query.ToList();
                int total = filtered.Count;
                var pageItems = filtered.Skip((page - 1) * pageSize).Take(pageSize).Select(delegate(CzkawkaGroup g)
                {
                    var gd = new Dictionary<string, object>();
                    gd["groupId"] = g.GroupId;
                    gd["sizeBytes"] = g.SizeBytes;
                    gd["sha256"] = g.HashOrKey;
                    gd["badge"] = g.Badge;
                    gd["fileCount"] = g.FileCount;
                    gd["wastedBytes"] = g.WastedBytes;
                    var flist = new List<Dictionary<string, object>>(g.Files.Count);
                    for (int i = 0; i < g.Files.Count; i++)
                    {
                        var f = g.Files[i];
                        var fd = new Dictionary<string, object>();
                        fd["fullPath"] = f.FullPath;
                        fd["lastModified"] = f.LastModified;
                        fd["details"] = f.Details;
                        fd["sizeBytes"] = f.SizeBytes;
                        flist.Add(fd);
                    }
                    gd["files"] = flist;
                    return gd;
                }).ToList();

                res["total"] = total;
                res["page"] = page;
                res["pageSize"] = pageSize;
                res["totalPages"] = Math.Max(1, (int)Math.Ceiling((double)total / pageSize));
                res["items"] = pageItems;
                return res;
            }

            res["total"] = 0;
            res["page"] = 1;
            res["pageSize"] = pageSize;
            res["totalPages"] = 1;
            res["items"] = new List<object>();
            return res;
        }

        private void SaveDuplicateReports(string[] roots, DuplicateScanResult result, double durationSec, out string csvPath, out string htmlPath)
        {
            string ts = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            csvPath = Path.Combine(_reportsDir, "duplicates_" + ts + ".csv");
            htmlPath = Path.Combine(_reportsDir, "duplicates_" + ts + ".html");

            using (var sw = new StreamWriter(csvPath, false, new UTF8Encoding(true)))
            {
                sw.WriteLine("GroupId,CopyIndex,FileCount,SizeBytes,WastedBytes,Sha256,FullPath,LastModified");
                for (int g = 0; g < result.Groups.Count; g++)
                {
                    DuplicateGroup grp = result.Groups[g];
                    for (int f = 0; f < grp.Files.Count; f++)
                    {
                        ScannedFile sf = grp.Files[f];
                        string dt = DateTime.FromFileTimeUtc(sf.LastWriteUtcTicks).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
                        sw.WriteLine(string.Format("{0},{1},{2},{3},{4},{5},\"{6}\",\"{7}\"",
                            grp.GroupId, f + 1, grp.FileCount, grp.SizeBytes, grp.WastedBytes,
                            grp.Sha256, sf.FullPath.Replace("\"", "\"\""), dt));
                    }
                }
            }

            var sb = new StringBuilder();
            sb.AppendLine("<!DOCTYPE html><html lang='en'><head><meta charset='utf-8'><title>Duplicate Scan Report</title>");
            sb.AppendLine("<style>body{font-family:Segoe UI,Arial,sans-serif;margin:24px;background:#0f172a;color:#e2e8f0}h1{color:#38bdf8}.grp{background:#1e293b;border:1px solid #334155;border-radius:8px;margin-bottom:12px;padding:12px}li{font-family:Consolas,monospace;font-size:13px}</style></head><body>");
            sb.AppendLine("<h1>Duplicate File Scan Report (Read-Only)</h1>");
            sb.AppendLine(string.Format("<p>Targets: {0} | Scanned: {1:N0} files | Duplicate Groups: {2:N0} | Duration: {3:N2}s</p>",
                WebUtility.HtmlEncode(string.Join(", ", roots)), result.TotalFilesScanned, result.Groups.Count, durationSec));
            for (int g = 0; g < result.Groups.Count && g < 2000; g++)
            {
                DuplicateGroup grp = result.Groups[g];
                sb.AppendLine(string.Format("<div class='grp'><strong>Group #{0}</strong> ({1} copies, {2:N0} bytes each)<ul>",
                    grp.GroupId, grp.FileCount, grp.SizeBytes));
                for (int f = 0; f < grp.Files.Count; f++)
                {
                    sb.AppendLine("<li>" + WebUtility.HtmlEncode(grp.Files[f].FullPath) + "</li>");
                }
                sb.AppendLine("</ul></div>");
            }
            sb.AppendLine("</body></html>");
            File.WriteAllText(htmlPath, sb.ToString(), new UTF8Encoding(true));
        }

        private void SaveCzkawkaReports(string[] roots, CzkawkaScanResult result, double durationSec, out string csvPath, out string htmlPath)
        {
            string ts = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            csvPath = Path.Combine(_reportsDir, "duplicates_czkawka_" + result.Mode + "_" + ts + ".csv");
            htmlPath = Path.Combine(_reportsDir, "duplicates_czkawka_" + result.Mode + "_" + ts + ".html");

            using (var sw = new StreamWriter(csvPath, false, new UTF8Encoding(true)))
            {
                sw.WriteLine("GroupId,Mode,FileCount,SizeBytes,WastedBytes,FullPath,LastModified,Details");
                for (int g = 0; g < result.Groups.Count; g++)
                {
                    CzkawkaGroup grp = result.Groups[g];
                    for (int f = 0; f < grp.Files.Count; f++)
                    {
                        CzkawkaFileItem cf = grp.Files[f];
                        sw.WriteLine(string.Format("{0},{1},{2},{3},{4},\"{5}\",\"{6}\",\"{7}\"",
                            grp.GroupId, result.Mode, grp.FileCount, cf.SizeBytes, grp.WastedBytes,
                            (cf.FullPath ?? "").Replace("\"", "\"\""),
                            (cf.LastModified ?? "").Replace("\"", "\"\""),
                            (cf.Details ?? "").Replace("\"", "\"\"")));
                    }
                }
            }

            var sb = new StringBuilder();
            sb.AppendLine("<!DOCTYPE html><html lang='en'><head><meta charset='utf-8'><title>Czkawka Scan Report</title>");
            sb.AppendLine("<style>body{font-family:Segoe UI,Arial,sans-serif;margin:24px;background:#0f172a;color:#e2e8f0}h1{color:#38bdf8}.grp{background:#1e293b;border:1px solid #334155;border-radius:8px;margin-bottom:12px;padding:12px}li{font-family:Consolas,monospace;font-size:13px}.det{color:#94a3b8;font-size:12px;margin-left:8px}</style></head><body>");
            sb.AppendLine("<h1>Czkawka Scan Report (" + WebUtility.HtmlEncode(result.Mode) + ", Read-Only)</h1>");
            sb.AppendLine(string.Format("<p>Targets: {0} | Groups/Items: {1:N0} | Duration: {2:N2}s</p>",
                WebUtility.HtmlEncode(string.Join(", ", roots)), result.Groups.Count, durationSec));
            for (int g = 0; g < result.Groups.Count && g < 2000; g++)
            {
                CzkawkaGroup grp = result.Groups[g];
                sb.AppendLine(string.Format("<div class='grp'><strong>Group #{0}</strong> ({1}, {2} items)<ul>",
                    grp.GroupId, WebUtility.HtmlEncode(grp.Badge), grp.FileCount));
                for (int f = 0; f < grp.Files.Count; f++)
                {
                    var cf = grp.Files[f];
                    sb.AppendLine("<li>" + WebUtility.HtmlEncode(cf.FullPath) +
                        (string.IsNullOrEmpty(cf.Details) ? "" : ("<span class='det'>(" + WebUtility.HtmlEncode(cf.Details) + ")</span>")) +
                        "</li>");
                }
                sb.AppendLine("</ul></div>");
            }
            sb.AppendLine("</body></html>");
            File.WriteAllText(htmlPath, sb.ToString(), new UTF8Encoding(true));
        }

        private List<Dictionary<string, object>> GetPastReports()
        {
            var list = new List<Dictionary<string, object>>();
            if (!Directory.Exists(_reportsDir)) return list;
            var files = new DirectoryInfo(_reportsDir).GetFiles("duplicates_*.html")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Take(20)
                .ToList();

            for (int i = 0; i < files.Count; i++)
            {
                var f = files[i];
                var d = new Dictionary<string, object>();
                d["name"] = f.Name;
                d["htmlPath"] = f.FullName;
                string csv = Path.ChangeExtension(f.FullName, ".csv");
                d["csvPath"] = File.Exists(csv) ? csv : null;
                d["sizeBytes"] = f.Length;
                d["createdUtc"] = f.LastWriteTimeUtc.ToString("o");
                list.Add(d);
            }
            return list;
        }

        // ---------------- Elevated Sharing Setup ----------------

        private Dictionary<string, object> RunSharingSetup(Dictionary<string, object> body)
        {
            string mode = GetDictString(body, "mode", "StagingOnly");
            string stagingPath = GetDictString(body, "stagingPath", "D:\\NAS_Staging");
            string stagingShareName = GetDictString(body, "stagingShareName", "NAS_Inbox");
            string ssdDriveLetter = GetDictString(body, "ssdDriveLetter", "");
            string ssdShareName = GetDictString(body, "ssdShareName", "ExternalSSD");
            string createNasUser = GetDictString(body, "createNasUser", "");
            string password = GetDictString(body, "password", "");

            string scriptPath = Path.Combine(_nasRoot, "Setup-NAS.ps1");
            if (!File.Exists(scriptPath))
                throw new FileNotFoundException("Setup-NAS.ps1 not found.", scriptPath);

            string tempDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "NasTools");
            if (!Directory.Exists(tempDir)) Directory.CreateDirectory(tempDir);

            string pwdFile = null;
            string logFile = Path.Combine(tempDir, "setup_log_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".txt");

            try
            {
                var argParts = new List<string>();
                argParts.Add("-NoProfile");
                argParts.Add("-ExecutionPolicy Bypass");
                argParts.Add(string.Format("-File \"{0}\"", scriptPath));
                argParts.Add(string.Format("-Mode {0}", SanitizeToken(mode)));
                argParts.Add(string.Format("-StagingPath \"{0}\"", stagingPath.Replace("\"", "")));
                argParts.Add(string.Format("-StagingShareName \"{0}\"", SanitizeToken(stagingShareName)));

                if (!string.IsNullOrWhiteSpace(ssdDriveLetter))
                {
                    argParts.Add(string.Format("-SsdDriveLetter {0}", SanitizeToken(ssdDriveLetter)));
                    argParts.Add(string.Format("-SsdShareName \"{0}\"", SanitizeToken(ssdShareName)));
                }

                if (!string.IsNullOrWhiteSpace(createNasUser))
                {
                    argParts.Add(string.Format("-CreateNasUser \"{0}\"", SanitizeToken(createNasUser)));
                    if (!string.IsNullOrEmpty(password))
                    {
                        pwdFile = Path.Combine(tempDir, "pwd_" + Guid.NewGuid().ToString("N") + ".dpapi");
                        byte[] plainBytes = Encoding.UTF8.GetBytes(password);
                        byte[] protectedBytes = ProtectedData.Protect(plainBytes, null, DataProtectionScope.CurrentUser);
                        Array.Clear(plainBytes, 0, plainBytes.Length);
                        File.WriteAllText(pwdFile, Convert.ToBase64String(protectedBytes), Encoding.UTF8);

                        // Lock ACL on temp password file to current user only
                        try
                        {
                            var sec = File.GetAccessControl(pwdFile);
                            sec.SetAccessRuleProtection(true, false);
                            var me = WindowsIdentity.GetCurrent().User;
                            sec.AddAccessRule(new FileSystemAccessRule(me, FileSystemRights.FullControl, AccessControlType.Allow));
                            File.SetAccessControl(pwdFile, sec);
                        }
                        catch { }

                        argParts.Add(string.Format("-PasswordFilePath \"{0}\"", pwdFile));
                    }
                }

                argParts.Add(string.Format("-ResultLogPath \"{0}\"", logFile));
                argParts.Add("-NoPause");

                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = string.Join(" ", argParts),
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                Process proc;
                try
                {
                    proc = Process.Start(psi);
                }
                catch (Win32Exception wex)
                {
                    if (wex.NativeErrorCode == 1223) // ERROR_CANCELLED (user declined UAC)
                    {
                        var cancelled = new Dictionary<string, object>();
                        cancelled["ok"] = false;
                        cancelled["cancelled"] = true;
                        cancelled["message"] = "Administrator permission prompt (UAC) was cancelled. No changes were made.";
                        cancelled["logs"] = new string[0];
                        return cancelled;
                    }
                    throw;
                }

                proc.WaitForExit();
                string[] logs = File.Exists(logFile) ? File.ReadAllLines(logFile, Encoding.UTF8) : new string[0];

                var res = new Dictionary<string, object>();
                res["ok"] = (proc.ExitCode == 0);
                res["cancelled"] = false;
                res["exitCode"] = proc.ExitCode;
                res["logs"] = logs;
                res["message"] = proc.ExitCode == 0
                    ? "Windows Wi-Fi Sharing (NAS) configured successfully."
                    : "Setup exited with an error. Check the step log below.";
                return res;
            }
            finally
            {
                if (!string.IsNullOrEmpty(pwdFile) && File.Exists(pwdFile))
                {
                    try { File.Delete(pwdFile); } catch { }
                }
                if (File.Exists(logFile))
                {
                    try { File.Delete(logFile); } catch { }
                }
            }
        }

        private static string SanitizeToken(string val)
        {
            if (string.IsNullOrEmpty(val)) return "";
            var sb = new StringBuilder(val.Length);
            for (int i = 0; i < val.Length; i++)
            {
                char c = val[i];
                if (char.IsLetterOrDigit(c) || c == '_' || c == '-') sb.Append(c);
            }
            return sb.ToString();
        }

        // ---------------- JSON / HTTP Helpers ----------------

        private static Dictionary<string, object> ReadJsonBody(HttpListenerRequest req)
        {
            if (!req.HasEntityBody) return new Dictionary<string, object>();
            using (var sr = new StreamReader(req.InputStream, Encoding.UTF8))
            {
                string raw = sr.ReadToEnd();
                if (string.IsNullOrWhiteSpace(raw)) return new Dictionary<string, object>();
                var ser = new JavaScriptSerializer();
                var obj = ser.DeserializeObject(raw) as Dictionary<string, object>;
                return obj ?? new Dictionary<string, object>();
            }
        }

        private static string GetDictString(Dictionary<string, object> d, string key, string def)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null) return Convert.ToString(v);
            return def;
        }

        private static bool GetDictBool(Dictionary<string, object> d, string key, bool def)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null) return Convert.ToBoolean(v);
            return def;
        }

        private static int GetDictInt(Dictionary<string, object> d, string key, int def)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null) return Convert.ToInt32(v);
            return def;
        }

        private static string[] GetDictStringArray(Dictionary<string, object> d, string key)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return new string[0];
            var arr = v as object[];
            if (arr != null)
            {
                var list = new List<string>(arr.Length);
                for (int i = 0; i < arr.Length; i++)
                {
                    if (arr[i] != null) list.Add(Convert.ToString(arr[i]));
                }
                return list.ToArray();
            }
            var str = v as string;
            if (!string.IsNullOrWhiteSpace(str))
            {
                return str.Split(new[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            }
            return new string[0];
        }

        private static int ParseIntOrDefault(string raw, int def)
        {
            int v;
            return int.TryParse(raw, out v) ? v : def;
        }

        private static void WriteJson(HttpListenerResponse resp, int statusCode, object payload)
        {
            var ser = new JavaScriptSerializer();
            ser.MaxJsonLength = int.MaxValue;
            string json = ser.Serialize(payload);
            WriteText(resp, statusCode, "application/json; charset=utf-8", json);
        }

        private static void WriteJsonError(HttpListenerResponse resp, int statusCode, string message)
        {
            var d = new Dictionary<string, object>();
            d["error"] = message;
            WriteJson(resp, statusCode, d);
        }

        private static void WriteText(HttpListenerResponse resp, int statusCode, string contentType, string body)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(body ?? "");
            resp.StatusCode = statusCode;
            resp.ContentType = contentType;
            resp.Headers.Add("Cache-Control", "no-store");
            resp.ContentLength64 = bytes.Length;
            resp.OutputStream.Write(bytes, 0, bytes.Length);
            resp.Close();
        }
    }
}
