using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;
using Windows.Devices.Input;
using Windows.Storage;
using Windows.Storage.AccessCache;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI.Core;
using Windows.UI.Input;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;

namespace YgoRogueXbox
{
    public sealed partial class MainPage : Page
    {
        // Official web zip from the game's GitHub Releases page.
        const string ZipUrl = "https://github.com/Thronior/ygo-rogue-duelist/releases/download/v0.2.64/web-0.2.64.zip";
        const string VirtualHost = "ygo.example";
        const int FileCheckTimeoutMs = 6 * 60 * 1000;
        const int DownloadTimeoutMs = 15 * 60 * 1000;
        const int UnpackTimeoutMs = 10 * 60 * 1000;
        const int WebViewInitTimeoutMs = 60000;
        const int NavigationTimeoutMs = 90000;
        const int GameBootTimeoutMs = 8 * 60 * 1000;
        const int BootIdleTimeoutMs = 3 * 60 * 1000;
        const int BootScriptTimeoutMs = 8000;

        static readonly HttpClient Http = CreateHttp();

        string inject = "";
        StorageFolder gameRoot;
        string mappedPath = "";
        DispatcherTimer bootTimer;
        DispatcherTimer watchdog;
        DateTime bootStartedUtc;
        DateTime watchdogDeadlineUtc;
        DateTime lastBootProgressUtc;
        string watchdogPhase = "";
        string lastBootStep = "";
        string lastBootUrl = "";
        string lastNavStatus = "";
        string lastScriptError = "";
        string lastReadyState = "";
        string lastLoadingStatus = "";
        string lastLoadingCount = "";
        string lastJsError = "";
        bool lastStillLoading;
        bool lastBlank;
        int bootGeneration;
        bool bootTickBusy;
        bool navigationDone;
        bool bootProbeOk;
        bool webReady;
        bool resourceHooked;
        bool busy;
        bool bootRetried;
        bool recovering;
        bool nativeMouse;
        bool mouseHooked;
        bool drivingMouse;
        bool mouseProbeStarted;
        bool injectMouse;
        double mouseX = 960;
        double mouseY = 540;
        int mouseButtons;
        DateTime lastMouseSendUtc;
        DateTime lastAbsoluteMouseUtc;

        public MainPage()
        {
            InitializeComponent();
            try { RequiresPointer = Windows.UI.Xaml.Controls.RequiresPointer.Never; } catch { }
            ElementSoundPlayer.State = ElementSoundPlayerState.Off;
            ApplicationView.GetForCurrentView().SetDesiredBoundsMode(ApplicationViewBoundsMode.UseCoreWindow);
            SystemNavigationManager.GetForCurrentView().BackRequested += (s, e) => e.Handled = true;
            KeyDown += Page_KeyDown;
            HookMouse();

            bootTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            bootTimer.Tick += BootTimer_Tick;
            watchdog = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            watchdog.Tick += Watchdog_Tick;

            Loaded += async (s, e) =>
            {
                try
                {
                    var f = await StorageFile.GetFileFromApplicationUriAsync(new Uri("ms-appx:///Assets/inject.js"));
                    inject = await FileIO.ReadTextAsync(f);
                }
                catch (Exception ex)
                {
                    ShowError("Could not load the controller helper: " + ex.Message);
                    return;
                }
                await Start();
            };
        }

        static HttpClient CreateHttp()
        {
            var http = new HttpClient();
            http.Timeout = Timeout.InfiniteTimeSpan;
            http.DefaultRequestHeaders.UserAgent.ParseAdd("YgoRogueXbox/1.0");
            return http;
        }

        // ---------- finding / starting the game ----------

        async Task Start()
        {
            if (busy) return;
            busy = true;
            StopBootWatch();
            ShowBusy("Checking game files...");
            try
            {
                var root = await WithTimeout(EnsureGameFiles(), FileCheckTimeoutMs + DownloadTimeoutMs + UnpackTimeoutMs, "Preparing the game files timed out.");
                if (root == null)
                {
                    ShowError("The game files could not be prepared. Press Retry.");
                    return;
                }
                VerifyMappedFiles(root);
                await LaunchGame(root);
            }
            catch (Exception ex)
            {
                ShowError(ex.Message + MappedPathSuffix());
            }
            finally
            {
                busy = false;
            }
        }

        async Task LaunchGame(StorageFolder root)
        {
            gameRoot = root;
            // WebView2 on Xbox does not finish starting, or finish loading, while
            // the control is collapsed or fully covered. Keep it visible and only
            // show a status strip until the game UI is actually on screen.
            ShowBoot("Starting browser engine...");
            lastBootStep = "EnsureCoreWebView2Async";
            Web.Visibility = Visibility.Visible;
            await EnsureWebView();
            lastBootStep = "SetVirtualHostNameToFolderMapping";
            MapGameFolder(root);
            // Give the virtual-host mapping a moment to settle before the first
            // module import. A first-launch race showed up as a mobile.js fetch error.
            await Task.Delay(200);

            ShowBoot("Loading game...");
            navigationDone = false;
            bootProbeOk = false;
            lastBootStep = "Navigate index.html";
            lastBootUrl = "https://" + VirtualHost + "/index.html";
            lastNavStatus = "";
            lastScriptError = "";
            lastReadyState = "";
            lastLoadingStatus = "";
            lastLoadingCount = "";
            lastJsError = "";
            lastStillLoading = false;
            lastBlank = false;
            bootGeneration++;
            bootStartedUtc = DateTime.UtcNow;
            lastBootProgressUtc = bootStartedUtc;
            ArmWatchdog(NavigationTimeoutMs, "Loading game");
            bootTimer.Start();
            Web.CoreWebView2.Navigate("https://" + VirtualHost + "/index.html");
        }

        async Task EnsureWebView()
        {
            if (webReady && Web.CoreWebView2 != null) return;

            Web.Visibility = Visibility.Visible;
            var init = Web.EnsureCoreWebView2Async().AsTask();
            var finished = await Task.WhenAny(init, Task.Delay(WebViewInitTimeoutMs));
            if (finished != init)
                throw new TimeoutException("WebView2 did not start in time. Sub-step: EnsureCoreWebView2Async.");
            await init;

            var core = Web.CoreWebView2;
            if (core == null)
                throw new InvalidOperationException("WebView2 is not available on this device.");

            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            try { core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal; } catch { }
            core.NavigationCompleted += Core_NavigationCompleted;
            core.ProcessFailed += Core_ProcessFailed;
            core.NewWindowRequested += (s, e) => e.Handled = true;
            core.WebMessageReceived += Core_WebMessageReceived;
            if (!resourceHooked)
            {
                // Mapping serves images, JSON, and CSS in the WebView2 process.
                // The game fetches ~2,171 card images during boot; answering those
                // fetches on the UI thread stalls Xbox One. Only script and wasm
                // requests need a host MIME type and CORS headers.
                core.AddWebResourceRequestedFilter(
                    "https://" + VirtualHost + "/*",
                    CoreWebView2WebResourceContext.Script);
                core.AddWebResourceRequestedFilter(
                    "https://" + VirtualHost + "/*.js*",
                    CoreWebView2WebResourceContext.Fetch);
                core.AddWebResourceRequestedFilter(
                    "https://" + VirtualHost + "/*.mjs*",
                    CoreWebView2WebResourceContext.Fetch);
                core.AddWebResourceRequestedFilter(
                    "https://" + VirtualHost + "/*.wasm*",
                    CoreWebView2WebResourceContext.Fetch);
                core.WebResourceRequested += Core_WebResourceRequested;
                resourceHooked = true;
            }
            if (!string.IsNullOrEmpty(inject))
                await core.AddScriptToExecuteOnDocumentCreatedAsync(inject);
            webReady = true;
        }

        void MapGameFolder(StorageFolder root)
        {
            if (string.IsNullOrEmpty(root.Path))
                throw new InvalidOperationException("The game folder has no filesystem path, so it cannot be served to the browser.");
            mappedPath = root.Path;
            try { Web.CoreWebView2.ClearVirtualHostNameToFolderMapping(VirtualHost); } catch { }
            // Resolve files in the WebView2 process. Serving every card image on the
            // UI thread made the renderer stall and later report unresponsive.
            Web.CoreWebView2.SetVirtualHostNameToFolderMapping(
                VirtualHost, mappedPath, CoreWebView2HostResourceAccessKind.Allow);
        }

        async void Core_WebResourceRequested(CoreWebView2 sender, CoreWebView2WebResourceRequestedEventArgs args)
        {
            var deferral = args.GetDeferral();
            try
            {
                await ServeMappedFile(sender, args);
            }
            catch (Exception ex)
            {
                args.Response = sender.Environment.CreateWebResourceResponse(
                    null, 500, "Internal Server Error",
                    "Content-Type: text/plain\r\nAccess-Control-Allow-Origin: *");
                System.Diagnostics.Debug.WriteLine("Serve failed: " + ex.Message);
            }
            finally
            {
                deferral.Complete();
            }
        }

        async Task ServeMappedFile(CoreWebView2 sender, CoreWebView2WebResourceRequestedEventArgs args)
        {
            var uri = new Uri(args.Request.Uri);
            if (!string.Equals(uri.Host, VirtualHost, StringComparison.OrdinalIgnoreCase))
                return;

            if (string.Equals(args.Request.Method, "OPTIONS", StringComparison.OrdinalIgnoreCase))
            {
                args.Response = sender.Environment.CreateWebResourceResponse(
                    null, 200, "OK", CorsHeaders("text/plain"));
                return;
            }

            var rel = Uri.UnescapeDataString(uri.AbsolutePath ?? "").TrimStart('/');
            if (string.IsNullOrEmpty(rel)) rel = "index.html";
            rel = rel.Replace('/', '\\');
            if (rel.IndexOf("..", StringComparison.Ordinal) >= 0 || string.IsNullOrEmpty(mappedPath))
            {
                args.Response = sender.Environment.CreateWebResourceResponse(
                    null, 403, "Forbidden", CorsHeaders("text/plain"));
                return;
            }

            // Leave images, JSON, zip, and CSS to the virtual-host mapping.
            if (!NeedsHostMime(rel))
                return;

            var full = Path.Combine(mappedPath, rel);
            if (!File.Exists(full))
            {
                args.Response = sender.Environment.CreateWebResourceResponse(
                    null, 404, "Not Found", CorsHeaders("text/plain"));
                return;
            }

            var bytes = await Task.Run(() => File.ReadAllBytes(full));
            var copy = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(copy.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
                await writer.FlushAsync();
                writer.DetachStream();
            }
            copy.Seek(0);
            args.Response = sender.Environment.CreateWebResourceResponse(
                copy, 200, "OK", CorsHeaders(MimeFor(full)));
        }

        static bool NeedsHostMime(string path)
        {
            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".js":
                case ".mjs":
                case ".wasm":
                    return true;
                default:
                    return false;
            }
        }

        static string CorsHeaders(string mime)
        {
            return "Content-Type: " + mime + "\r\n" +
                   "Access-Control-Allow-Origin: *\r\n" +
                   "Access-Control-Allow-Methods: GET, OPTIONS\r\n" +
                   "Cache-Control: no-cache";
        }

        static string MimeFor(string path)
        {
            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".html": case ".htm": return "text/html; charset=utf-8";
                case ".js": case ".mjs": return "text/javascript; charset=utf-8";
                case ".css": return "text/css; charset=utf-8";
                case ".json": return "application/json; charset=utf-8";
                case ".wasm": return "application/wasm";
                case ".png": return "image/png";
                case ".jpg": case ".jpeg": return "image/jpeg";
                default: return "application/octet-stream";
            }
        }

        void VerifyMappedFiles(StorageFolder root)
        {
            if (string.IsNullOrEmpty(root.Path))
                throw new InvalidOperationException("The game folder has no filesystem path.");
            mappedPath = root.Path;
            if (!MappedFilesPresent(root))
                throw new FileNotFoundException("Required game files are missing at the mapped path.", mappedPath);
        }

        static bool MappedFilesPresent(StorageFolder root)
        {
            if (root == null || string.IsNullOrEmpty(root.Path)) return false;
            string[] needed = { "index.html", "web-boot.js", "mobile.js", "pwa.js", "mobile.css" };
            foreach (var name in needed)
            {
                if (!File.Exists(Path.Combine(root.Path, name))) return false;
            }
            return true;
        }

        string MappedPathSuffix()
        {
            if (string.IsNullOrEmpty(mappedPath)) return "";
            bool mobile = File.Exists(Path.Combine(mappedPath, "mobile.js"));
            return " Mapped path: " + mappedPath +
                   " mobile.js " + (mobile ? "present" : "MISSING") + ".";
        }

        async void Core_NavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            lastNavStatus = e.WebErrorStatus.ToString();
            try { lastBootUrl = sender.Source ?? lastBootUrl; } catch { }
            if (!e.IsSuccess)
            {
                StopBootWatch();
                ShowError("The game page failed to load. Sub-step: NavigationCompleted. WebErrorStatus: " +
                          e.WebErrorStatus + ". URL: " + lastBootUrl + "." + MappedPathSuffix() + " Press Retry.");
                return;
            }
            navigationDone = true;
            lastBootStep = "NavigationCompleted";
            lastBootProgressUtc = DateTime.UtcNow;
            ArmWatchdog(BootIdleTimeoutMs, "Starting the game");
            ShowBoot("Starting the game...");
            try { await Web.CoreWebView2.ExecuteScriptAsync(inject); } catch (Exception ex) { lastScriptError = ex.Message; }
            nativeMouse = false;
            mouseProbeStarted = false;
            injectMouse = false;
            Web.Focus(FocusState.Keyboard);
        }

        async void Core_ProcessFailed(CoreWebView2 sender, CoreWebView2ProcessFailedEventArgs e)
        {
            // Xbox WebView2 reports RenderProcessUnresponsive while the renderer is
            // only busy. Leave the game on screen and let it recover.
            if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
                return;

            if (e.ProcessFailedKind != CoreWebView2ProcessFailedKind.RenderProcessExited &&
                e.ProcessFailedKind != CoreWebView2ProcessFailedKind.BrowserProcessExited)
                return;

            if (recovering) return;
            recovering = true;
            try
            {
                await RecoverBrowser();
            }
            catch (Exception ex)
            {
                ShowError("The game could not restart. " + ex.Message + " Press Retry.");
            }
            finally
            {
                recovering = false;
            }
        }

        async Task RecoverBrowser()
        {
            // Cover the restart so a blank WebView page cannot sit on screen.
            ShowBoot("Restarting the game...");
            Web.Visibility = Visibility.Visible;
            CoreWebView2 core = null;
            try { core = Web.CoreWebView2; } catch { core = null; }
            if (core == null || gameRoot == null)
            {
                webReady = false;
                resourceHooked = false;
                await EnsureWebView();
                if (gameRoot != null) MapGameFolder(gameRoot);
                core = Web.CoreWebView2;
            }
            if (core == null)
                throw new InvalidOperationException("WebView2 did not restart.");
            bootGeneration++;
            bootStartedUtc = DateTime.UtcNow;
            lastBootProgressUtc = bootStartedUtc;
            navigationDone = false;
            bootProbeOk = false;
            lastBootStep = "Reload after browser restart";
            ArmWatchdog(NavigationTimeoutMs, "Loading game");
            bootTimer.Start();
            core.Reload();
        }

        async void Watchdog_Tick(object sender, object e)
        {
            if (DateTime.UtcNow < watchdogDeadlineUtc) return;

            var elapsed = DateTime.UtcNow - bootStartedUtc;
            var idle = DateTime.UtcNow - lastBootProgressUtc;
            // Xbox One can spend several minutes reading card art and starting
            // Pyodide. Keep waiting while the game is still reporting progress,
            // up to the hard boot cap.
            if (navigationDone && elapsed.TotalMilliseconds < GameBootTimeoutMs)
            {
                // Card-art counts change often, but Pyodide can sit on one status
                // line for minutes on Xbox One. Keep waiting while the game still
                // shows its loading screen, up to the hard boot cap.
                if (lastStillLoading)
                {
                    watchdogDeadlineUtc = DateTime.UtcNow.AddSeconds(15);
                    return;
                }
                if (!bootProbeOk && idle.TotalMilliseconds < BootIdleTimeoutMs)
                {
                    watchdogDeadlineUtc = DateTime.UtcNow.AddSeconds(15);
                    return;
                }
            }

            watchdog.Stop();
            var detail = await CollectBootDiagnostics();
            StopBootWatch();
            ShowError(watchdogPhase + " timed out. " + detail + MappedPathSuffix() + " Press Retry.");
        }

        void ArmWatchdog(int ms, string phase)
        {
            watchdogPhase = phase;
            watchdogDeadlineUtc = DateTime.UtcNow.AddMilliseconds(ms);
            watchdog.Start();
        }

        void NoteBootProgress(string step)
        {
            lastBootStep = step;
            lastBootProgressUtc = DateTime.UtcNow;
            if (watchdog.IsEnabled)
                watchdogDeadlineUtc = DateTime.UtcNow.AddMilliseconds(
                    navigationDone ? BootIdleTimeoutMs : NavigationTimeoutMs);
        }

        async void BootTimer_Tick(object sender, object e)
        {
            if (bootTickBusy || Web.CoreWebView2 == null) return;
            bootTickBusy = true;
            int gen = bootGeneration;
            try
            {
                var raw = await ExecuteBootScript(BootProbeScript());
                if (gen != bootGeneration) return;
                if (raw == null)
                {
                    lastScriptError = "boot check script timed out";
                    lastBootStep = "ExecuteScriptAsync boot check";
                    return;
                }

                var json = UnwrapScriptString(raw);
                bootProbeOk = true;
                lastScriptError = "";
                bool stillLoading = json.IndexOf("\"loading\":true", StringComparison.OrdinalIgnoreCase) >= 0;
                bool blank = json.IndexOf("\"blank\":true", StringComparison.OrdinalIgnoreCase) >= 0;
                bool ready = json.IndexOf("\"ready\":true", StringComparison.OrdinalIgnoreCase) >= 0;
                lastStillLoading = stillLoading;
                lastBlank = blank;
                lastReadyState = ReadJsonField(json, "readyState");
                lastLoadingStatus = ReadJsonField(json, "status");
                lastLoadingCount = ReadJsonField(json, "count");
                lastJsError = ReadJsonField(json, "jsError");
                var href = ReadJsonField(json, "href");
                if (!string.IsNullOrEmpty(href)) lastBootUrl = href;

                // A blank document is not a finished boot. The old check treated a
                // missing .loading node as success and left the white page on screen.
                // Ready means the game replaced its loading screen with the menu,
                // the preload choice, or another real screen. A blank page is not ready.
                if (!blank && (ready || (!stillLoading && navigationDone)))
                {
                    StopBootWatch();
                    HideBoot();
                    Web.Visibility = Visibility.Visible;
                    Web.Focus(FocusState.Keyboard);
                    return;
                }
                if (stillLoading)
                {
                    var live = lastLoadingStatus;
                    var step = string.IsNullOrEmpty(live) ? "Starting the game" : live;
                    if (!string.IsNullOrEmpty(lastLoadingCount)) step += " " + lastLoadingCount;
                    if (step != lastBootStep) NoteBootProgress(step);
                    if (!string.IsNullOrEmpty(live)) ShowBoot(live);
                }
                else if (blank)
                {
                    lastBootStep = "blank document";
                }

                var status = lastLoadingStatus;
                if (status.IndexOf("Could not finish loading", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    (!string.IsNullOrEmpty(lastJsError) && stillLoading &&
                     lastJsError.IndexOf("Failed to fetch", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    StopBootWatch();
                    if (!bootRetried)
                    {
                        bootRetried = true;
                        ShowBusy("Retrying game start...");
                        await Start();
                        return;
                    }
                    ShowError((string.IsNullOrEmpty(status) ? lastJsError : status) +
                              MappedPathSuffix() + " Press Retry.");
                    return;
                }

                var elapsed = DateTime.UtcNow - bootStartedUtc;
                var idle = DateTime.UtcNow - lastBootProgressUtc;
                if (elapsed.TotalMilliseconds >= GameBootTimeoutMs ||
                    (navigationDone && idle.TotalMilliseconds >= BootIdleTimeoutMs && bootProbeOk && !stillLoading))
                {
                    StopBootWatch();
                    var reason = blank
                        ? "The game page stayed blank."
                        : "The game stayed on \"Checking game files\" for too long.";
                    ShowError(reason + " " + FormatBootDiagnostics() + MappedPathSuffix() + " Press Retry.");
                }
            }
            catch (Exception ex)
            {
                lastScriptError = ex.Message;
                lastBootStep = "ExecuteScriptAsync boot check";
                if ((DateTime.UtcNow - bootStartedUtc).TotalMilliseconds >= GameBootTimeoutMs)
                {
                    StopBootWatch();
                    ShowError("The game did not finish starting. " + FormatBootDiagnostics() +
                              MappedPathSuffix() + " Press Retry.");
                }
            }
            finally
            {
                bootTickBusy = false;
            }
        }

        static string BootProbeScript()
        {
            return "(function(){var loading=document.querySelector('.loading');" +
                   "var ready=!!document.querySelector('.title,.menu-card,.startup-choice');" +
                   "var text=(document.body&&document.body.innerText||'').replace(/\\s+/g,' ').trim();" +
                   "var blank=!loading&&!ready&&text.length<8;" +
                   "var count=document.querySelector('#loading-count');" +
                   "var status=document.querySelector('#loading-status');" +
                   "var boot=window.__ygoXboxBoot||{};" +
                   "return JSON.stringify({loading:!!loading,ready:ready,blank:blank," +
                   "count:count?count.textContent:'',status:status?status.textContent:''," +
                   "readyState:document.readyState||'',href:String(location.href||'')," +
                   "jsError:boot.error||''});})()";
        }

        async Task<string> ExecuteBootScript(string script)
        {
            if (Web.CoreWebView2 == null) return null;
            var run = Web.CoreWebView2.ExecuteScriptAsync(script).AsTask();
            var finished = await Task.WhenAny(run, Task.Delay(BootScriptTimeoutMs));
            if (finished != run) return null;
            return await run;
        }

        async Task<string> CollectBootDiagnostics()
        {
            try
            {
                var raw = await ExecuteBootScript(BootProbeScript());
                if (raw != null)
                {
                    var json = UnwrapScriptString(raw);
                    lastStillLoading = json.IndexOf("\"loading\":true", StringComparison.OrdinalIgnoreCase) >= 0;
                    lastBlank = json.IndexOf("\"blank\":true", StringComparison.OrdinalIgnoreCase) >= 0;
                    lastReadyState = ReadJsonField(json, "readyState");
                    lastLoadingStatus = ReadJsonField(json, "status");
                    lastLoadingCount = ReadJsonField(json, "count");
                    lastJsError = ReadJsonField(json, "jsError");
                    var href = ReadJsonField(json, "href");
                    if (!string.IsNullOrEmpty(href)) lastBootUrl = href;
                    bootProbeOk = true;
                    lastScriptError = "";
                }
                else if (string.IsNullOrEmpty(lastScriptError))
                {
                    lastScriptError = "boot check script timed out";
                }
            }
            catch (Exception ex)
            {
                lastScriptError = ex.Message;
            }
            try
            {
                if (Web.CoreWebView2 != null && !string.IsNullOrEmpty(Web.CoreWebView2.Source))
                    lastBootUrl = Web.CoreWebView2.Source;
            }
            catch { }
            return FormatBootDiagnostics();
        }

        string FormatBootDiagnostics()
        {
            var parts = new List<string>();
            parts.Add("Sub-step: " + (string.IsNullOrEmpty(lastBootStep) ? watchdogPhase : lastBootStep) + ".");
            if (!string.IsNullOrEmpty(lastBootUrl)) parts.Add("URL: " + lastBootUrl + ".");
            if (!string.IsNullOrEmpty(lastNavStatus)) parts.Add("WebErrorStatus: " + lastNavStatus + ".");
            if (!string.IsNullOrEmpty(lastReadyState)) parts.Add("readyState: " + lastReadyState + ".");
            parts.Add("navigationDone: " + (navigationDone ? "yes" : "no") + ".");
            parts.Add("loading: " + (lastStillLoading ? "yes" : "no") + ".");
            if (lastBlank) parts.Add("blank: yes.");
            if (!string.IsNullOrEmpty(lastLoadingStatus)) parts.Add("status: " + lastLoadingStatus + ".");
            if (!string.IsNullOrEmpty(lastLoadingCount)) parts.Add("count: " + lastLoadingCount + ".");
            parts.Add("JS: " + (string.IsNullOrEmpty(lastJsError) ? "none" : lastJsError) + ".");
            if (!string.IsNullOrEmpty(lastScriptError)) parts.Add("script: " + lastScriptError + ".");
            return string.Join(" ", parts);
        }

        void StopBootWatch()
        {
            bootTimer.Stop();
            watchdog.Stop();
            bootGeneration++;
        }

        static string UnwrapScriptString(string raw)
        {
            if (string.IsNullOrEmpty(raw) || raw == "null") return "";
            if (raw.Length >= 2 && raw[0] == '"')
            {
                raw = raw.Substring(1, raw.Length - 2);
                raw = raw.Replace("\\\"", "\"").Replace("\\\\", "\\");
            }
            return raw;
        }

        static string ReadJsonField(string json, string name)
        {
            var key = "\"" + name + "\":\"";
            int i = json.IndexOf(key, StringComparison.Ordinal);
            if (i < 0) return "";
            i += key.Length;
            int j = json.IndexOf('"', i);
            if (j < 0) return "";
            return json.Substring(i, j - i);
        }

        void ShowError(string msg)
        {
            StopBootWatch();
            BootBanner.Visibility = Visibility.Collapsed;
            Status.Text = msg;
            Progress.Visibility = Visibility.Collapsed;
            Progress.IsIndeterminate = false;
            Web.Visibility = Visibility.Collapsed;
            Setup.Visibility = Visibility.Visible;
            RetryBtn.Visibility = Visibility.Visible;
            RetryBtn.IsEnabled = true;
            RetryBtn.Focus(FocusState.Programmatic);
        }

        void ShowBusy(string msg)
        {
            // A full-screen cover over a started WebView2 can stall Xbox rendering.
            if (webReady)
            {
                ShowBoot(msg);
                return;
            }
            BootBanner.Visibility = Visibility.Collapsed;
            Status.Text = msg;
            Progress.Visibility = Visibility.Visible;
            Progress.IsIndeterminate = true;
            Web.Visibility = Visibility.Collapsed;
            Setup.Visibility = Visibility.Visible;
            RetryBtn.Visibility = Visibility.Collapsed;
        }

        void ShowBoot(string msg)
        {
            Setup.Visibility = Visibility.Collapsed;
            RetryBtn.Visibility = Visibility.Collapsed;
            BootStatus.Text = msg;
            BootBanner.Visibility = Visibility.Visible;
            Web.Visibility = Visibility.Visible;
        }

        void HideBoot()
        {
            BootBanner.Visibility = Visibility.Collapsed;
            Setup.Visibility = Visibility.Collapsed;
        }

        void SetProgress(string msg, double? percent)
        {
            Status.Text = msg;
            Progress.Visibility = Visibility.Visible;
            if (percent.HasValue)
            {
                Progress.IsIndeterminate = false;
                Progress.Value = Math.Max(0, Math.Min(100, percent.Value));
            }
            else
            {
                Progress.IsIndeterminate = true;
            }
        }

        async Task<StorageFolder> EnsureGameFiles()
        {
            var local = await ApplicationData.Current.LocalFolder.TryGetItemAsync("Game") as StorageFolder;
            if (local != null)
            {
                var ready = await WithIndex(local);
                if (ready != null && await HasRequiredFiles(ready) && MappedFilesPresent(ready))
                    return ready;
            }

            var bundled = await TryGetBundledZip();
            if (bundled != null)
            {
                ShowBusy("Unpacking game files...");
                // Keep the zip in LocalState. Xbox One temp storage is a poor place
                // for a 240 MB copy, and a partial unpack must not be reused.
                var tmp = await bundled.CopyAsync(ApplicationData.Current.LocalFolder, "web.zip", NameCollisionOption.ReplaceExisting);
                await Unpack(tmp);
                await tmp.DeleteAsync();
                local = await ApplicationData.Current.LocalFolder.TryGetItemAsync("Game") as StorageFolder;
                if (local != null)
                {
                    var unpacked = await WithIndex(local);
                    if (unpacked != null && MappedFilesPresent(unpacked)) return unpacked;
                }
                throw new InvalidOperationException("The bundled game files unpacked, but required files are missing.");
            }

            await DownloadAndUnpack();
            local = await ApplicationData.Current.LocalFolder.TryGetItemAsync("Game") as StorageFolder;
            if (local == null) return null;
            return await WithIndex(local);
        }

        async Task<StorageFile> TryGetBundledZip()
        {
            try
            {
                return await StorageFile.GetFileFromApplicationUriAsync(new Uri("ms-appx:///Assets/web.zip"));
            }
            catch
            {
                return null;
            }
        }

        async Task Unpack(StorageFile zip)
        {
            SetProgress("Unpacking game files...", null);
            if (string.IsNullOrEmpty(zip.Path))
                throw new InvalidOperationException("The downloaded zip has no filesystem path.");

            var unpack = Task.Run(() =>
            {
                var dest = ApplicationData.Current.LocalFolder.Path;
                var gamePath = Path.Combine(dest, "Game");
                if (Directory.Exists(gamePath)) Directory.Delete(gamePath, true);
                Directory.CreateDirectory(gamePath);
                ZipFile.ExtractToDirectory(zip.Path, gamePath);
            });
            await WithTimeout(unpack, UnpackTimeoutMs, "Unpacking the game files timed out.");

            var target = await ApplicationData.Current.LocalFolder.GetFolderAsync("Game");
            var root = await WithIndex(target);
            if (root == null || !await HasRequiredFiles(root))
                throw new InvalidOperationException("The zip unpacked, but required game files (index.html, mobile.js) are missing.");
            VerifyMappedFiles(root);
        }

        async Task<StorageFolder> WithIndex(StorageFolder f)
        {
            if (await f.TryGetItemAsync("index.html") != null) return f;
            foreach (var sub in await f.GetFoldersAsync())
                if (await sub.TryGetItemAsync("index.html") != null) return sub;
            return null;
        }

        async Task<bool> HasRequiredFiles(StorageFolder root)
        {
            string[] needed = { "index.html", "mobile.js" };
            foreach (var name in needed)
                if (await root.TryGetItemAsync(name) == null) return false;
            return true;
        }

        // Always serve from LocalState so the mapped path is a folder this app can read
        // with System.IO and WebView2. USB / picker folders are copied in first.
        async Task<StorageFolder> StageToLocalState(StorageFolder source)
        {
            var local = ApplicationData.Current.LocalFolder;
            if (!string.IsNullOrEmpty(source.Path) &&
                !string.IsNullOrEmpty(local.Path) &&
                source.Path.StartsWith(local.Path, StringComparison.OrdinalIgnoreCase))
                return source;

            SetProgress("Copying game files into app storage...", null);
            var old = await local.TryGetItemAsync("Game");
            if (old != null) await old.DeleteAsync();
            var target = await local.CreateFolderAsync("Game");
            var copy = CopyFolder(source, target);
            await WithTimeout(copy, UnpackTimeoutMs, "Copying the game files timed out.");
            var ready = await WithIndex(target);
            if (ready == null || !await HasRequiredFiles(ready))
                throw new InvalidOperationException("Copied files are incomplete.");
            return ready;
        }

        async Task CopyFolder(StorageFolder from, StorageFolder to)
        {
            foreach (var file in await from.GetFilesAsync())
                await file.CopyAsync(to, file.Name, NameCollisionOption.ReplaceExisting);
            foreach (var sub in await from.GetFoldersAsync())
            {
                var dest = await to.CreateFolderAsync(sub.Name, CreationCollisionOption.OpenIfExists);
                await CopyFolder(sub, dest);
            }
        }

        static async Task WithTimeout(Task task, int ms, string message)
        {
            var finished = await Task.WhenAny(task, Task.Delay(ms));
            if (finished != task) throw new TimeoutException(message);
            await task;
        }

        static async Task<T> WithTimeout<T>(Task<T> task, int ms, string message)
        {
            var finished = await Task.WhenAny(task, Task.Delay(ms));
            if (finished != task) throw new TimeoutException(message);
            return await task;
        }

        // ---------- keyboard, mouse, controller shell ----------

        void Core_WebMessageReceived(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            try
            {
                if (e.TryGetWebMessageAsString() == "native-mouse")
                {
                    nativeMouse = true;
                    injectMouse = false;
                }
            }
            catch { }
        }

        void HookMouse()
        {
            if (mouseHooked) return;
            mouseHooked = true;
            var window = Window.Current.CoreWindow;
            window.PointerMoved += Core_PointerMoved;
            window.PointerPressed += Core_PointerPressed;
            window.PointerReleased += Core_PointerReleased;
            window.PointerWheelChanged += Core_PointerWheelChanged;
            try { MouseDevice.GetForCurrentView().MouseMoved += Mouse_Moved; } catch { }
        }

        static bool IsMouse(PointerPoint point)
        {
            return point != null && point.PointerDevice != null &&
                   point.PointerDevice.PointerDeviceType == PointerDeviceType.Mouse;
        }

        void Core_PointerMoved(CoreWindow sender, PointerEventArgs e)
        {
            if (!IsMouse(e.CurrentPoint)) return;
            lastAbsoluteMouseUtc = DateTime.UtcNow;
            drivingMouse = false;
            NoteMouse(e.CurrentPoint.Position.X, e.CurrentPoint.Position.Y, mouseButtons, "move", 0);
        }

        void Core_PointerPressed(CoreWindow sender, PointerEventArgs e)
        {
            if (!IsMouse(e.CurrentPoint)) return;
            if (!drivingMouse) lastAbsoluteMouseUtc = DateTime.UtcNow;
            mouseButtons = ButtonsFrom(e.CurrentPoint);
            var x = drivingMouse ? mouseX : e.CurrentPoint.Position.X;
            var y = drivingMouse ? mouseY : e.CurrentPoint.Position.Y;
            NoteMouse(x, y, mouseButtons, "down", 0);
            // Native pointer events already click XAML buttons. Only synthesize a
            // shell click when the mouse is being driven from movement deltas.
            if (drivingMouse && Setup.Visibility == Visibility.Visible)
                ClickShellAt(x, y);
        }

        void Core_PointerReleased(CoreWindow sender, PointerEventArgs e)
        {
            if (!IsMouse(e.CurrentPoint)) return;
            if (!drivingMouse) lastAbsoluteMouseUtc = DateTime.UtcNow;
            var released = mouseButtons;
            mouseButtons = ButtonsFrom(e.CurrentPoint);
            var x = drivingMouse ? mouseX : e.CurrentPoint.Position.X;
            var y = drivingMouse ? mouseY : e.CurrentPoint.Position.Y;
            NoteMouse(x, y, mouseButtons, "up", released);
        }

        void Core_PointerWheelChanged(CoreWindow sender, PointerEventArgs e)
        {
            if (!IsMouse(e.CurrentPoint)) return;
            if (!drivingMouse) lastAbsoluteMouseUtc = DateTime.UtcNow;
            var x = drivingMouse ? mouseX : e.CurrentPoint.Position.X;
            var y = drivingMouse ? mouseY : e.CurrentPoint.Position.Y;
            NoteMouse(x, y, mouseButtons, "wheel", e.CurrentPoint.Properties.MouseWheelDelta);
        }

        void Mouse_Moved(MouseDevice sender, MouseEventArgs e)
        {
            // Absolute pointer events are preferred. Deltas are the fallback when
            // Xbox reports mouse motion without a cursor position.
            if (nativeMouse) return;
            if ((DateTime.UtcNow - lastAbsoluteMouseUtc).TotalMilliseconds < 250) return;
            drivingMouse = true;
            mouseX = Math.Max(0, Math.Min(ActualWidth > 0 ? ActualWidth - 1 : 1919, mouseX + e.MouseDelta.X));
            mouseY = Math.Max(0, Math.Min(ActualHeight > 0 ? ActualHeight - 1 : 1079, mouseY + e.MouseDelta.Y));
            NoteMouse(mouseX, mouseY, mouseButtons, "move", 0);
        }

        static int ButtonsFrom(PointerPoint point)
        {
            int buttons = 0;
            if (point.Properties.IsLeftButtonPressed) buttons |= 1;
            if (point.Properties.IsRightButtonPressed) buttons |= 2;
            if (point.Properties.IsMiddleButtonPressed) buttons |= 4;
            return buttons;
        }

        void NoteMouse(double x, double y, int buttons, string type, int extra)
        {
            mouseX = x;
            mouseY = y;
            if (Web.Visibility != Visibility.Visible || Web.CoreWebView2 == null) return;
            BeginMouseProbe();
            if (!injectMouse || nativeMouse) return;

            var now = DateTime.UtcNow;
            if (type == "move" && (now - lastMouseSendUtc).TotalMilliseconds < 16) return;
            lastMouseSendUtc = now;

            var script = "window.__ygoXboxPointer&&window.__ygoXboxPointer(" +
                         Json(type) + "," +
                         x.ToString(System.Globalization.CultureInfo.InvariantCulture) + "," +
                         y.ToString(System.Globalization.CultureInfo.InvariantCulture) + "," +
                         (type == "up" ? (((extra & 2) != 0) ? 2 : 0) : (((buttons & 2) != 0) ? 2 : 0)) + "," +
                         buttons + "," +
                         extra + ")";
            var ignored = Web.CoreWebView2.ExecuteScriptAsync(script);
        }

        void BeginMouseProbe()
        {
            if (mouseProbeStarted) return;
            mouseProbeStarted = true;
            var ignored = ProbeNativeMouse();
        }

        async Task ProbeNativeMouse()
        {
            // Give WebView2 a moment to report a real mouse event. If it does,
            // the page already handles the mouse and the host must not inject a
            // second copy. If it stays silent, forward the shell mouse events.
            await Task.Delay(400);
            if (!nativeMouse) injectMouse = true;
        }

        static string Json(string value)
        {
            return "\"" + (value ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        }

        void ClickShellAt(double x, double y)
        {
            if (RetryBtn.Visibility != Visibility.Visible || !RetryBtn.IsEnabled) return;
            var transform = RetryBtn.TransformToVisual(this);
            var topLeft = transform.TransformPoint(new Windows.Foundation.Point(0, 0));
            if (x >= topLeft.X && y >= topLeft.Y &&
                x <= topLeft.X + RetryBtn.ActualWidth && y <= topLeft.Y + RetryBtn.ActualHeight)
            {
                RetryBtn.Focus(FocusState.Pointer);
                Retry_Click(RetryBtn, new RoutedEventArgs());
            }
        }

        void Page_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (Setup.Visibility != Visibility.Visible) return;
            if (RetryBtn.Visibility != Visibility.Visible || !RetryBtn.IsEnabled) return;
            if (e.Key == VirtualKey.Enter || e.Key == VirtualKey.Space || e.Key == VirtualKey.GamepadA)
                RetryBtn.Focus(FocusState.Keyboard);
        }

        // ---------- buttons ----------

        async void Retry_Click(object sender, RoutedEventArgs e)
        {
            bootRetried = false;
            await Start();
        }

        async Task DownloadAndUnpack()
        {
            ShowBusy("Downloading game files...");
            var zip = await ApplicationData.Current.TemporaryFolder.CreateFileAsync("web.zip", CreationCollisionOption.ReplaceExisting);
            using (var cts = new CancellationTokenSource(DownloadTimeoutMs))
            using (var resp = await Http.GetAsync(ZipUrl, HttpCompletionOption.ResponseHeadersRead, cts.Token))
            {
                resp.EnsureSuccessStatusCode();
                var total = resp.Content.Headers.ContentLength;
                using (var src = await resp.Content.ReadAsStreamAsync())
                using (var dst = await zip.OpenStreamForWriteAsync())
                {
                    var buffer = new byte[81920];
                    long readTotal = 0;
                    int n;
                    while ((n = await src.ReadAsync(buffer, 0, buffer.Length, cts.Token)) > 0)
                    {
                        await dst.WriteAsync(buffer, 0, n, cts.Token);
                        readTotal += n;
                        if (total.HasValue && total.Value > 0)
                        {
                            double pct = 100.0 * readTotal / total.Value;
                            SetProgress("Downloading game files... " + (readTotal / (1024 * 1024)) + " / " + (total.Value / (1024 * 1024)) + " MB", pct);
                        }
                        else
                        {
                            SetProgress("Downloading game files... " + (readTotal / (1024 * 1024)) + " MB", null);
                        }
                    }
                }
            }
            await Unpack(zip);
            await zip.DeleteAsync();
        }
    }
}
