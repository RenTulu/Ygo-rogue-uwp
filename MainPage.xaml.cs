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
        const int UsbScanTimeoutMs = 15000;
        const int DownloadTimeoutMs = 15 * 60 * 1000;
        const int UnpackTimeoutMs = 5 * 60 * 1000;
        const int WebViewInitTimeoutMs = 20000;
        const int GameBootTimeoutMs = 120000;

        static readonly HttpClient Http = CreateHttp();

        string inject = "";
        StorageFolder gameRoot;
        string mappedPath = "";
        DispatcherTimer bootTimer;
        DateTime bootStartedUtc;
        int bootGeneration;
        bool webReady;
        bool resourceHooked;
        bool busy;
        bool bootRetried;
        int unresponsiveHits;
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
                var root = await WithTimeout(FindGameRoot(), FileCheckTimeoutMs, "Checking game files timed out.");
                if (root == null)
                {
                    ShowSetup("Game files not found. Download them, plug in a USB/SSD with the web zip (or unzipped folder) in its top folder, or choose a folder.");
                    return;
                }
                root = await StageToLocalState(root);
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
            ShowBusy("Starting the game...");
            await EnsureWebView();
            MapGameFolder(root);
            // Give the virtual-host mapping a moment to settle before the first
            // module import. A first-launch race showed up as a mobile.js fetch error.
            await Task.Delay(200);

            Setup.Visibility = Visibility.Collapsed;
            Web.Visibility = Visibility.Visible;
            Progress.Visibility = Visibility.Collapsed;
            Web.Focus(FocusState.Keyboard);

            bootGeneration++;
            bootStartedUtc = DateTime.UtcNow;
            unresponsiveHits = 0;
            bootTimer.Start();
            Web.CoreWebView2.Navigate("https://" + VirtualHost + "/index.html");
        }

        async Task EnsureWebView()
        {
            if (webReady && Web.CoreWebView2 != null) return;

            var init = Web.EnsureCoreWebView2Async().AsTask();
            var finished = await Task.WhenAny(init, Task.Delay(WebViewInitTimeoutMs));
            if (finished != init)
                throw new TimeoutException("WebView2 did not start in time. Xbox Series needs the built-in WebView2 runtime.");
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
                // Mapping serves images and CSS in the WebView2 process. Module
                // import()/fetch still needs a JavaScript MIME type and CORS headers,
                // so only those requests are answered on the UI thread.
                core.AddWebResourceRequestedFilter(
                    "https://" + VirtualHost + "/*",
                    CoreWebView2WebResourceContext.Script);
                core.AddWebResourceRequestedFilter(
                    "https://" + VirtualHost + "/*",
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

            var full = Path.Combine(mappedPath, rel);
            if (!File.Exists(full))
            {
                args.Response = sender.Environment.CreateWebResourceResponse(
                    null, 404, "Not Found", CorsHeaders("text/plain"));
                return;
            }

            var file = await StorageFile.GetFileFromPathAsync(full);
            var input = await file.OpenReadAsync();
            var copy = new InMemoryRandomAccessStream();
            await RandomAccessStream.CopyAsync(input, copy);
            input.Dispose();
            copy.Seek(0);
            args.Response = sender.Environment.CreateWebResourceResponse(
                copy, 200, "OK", CorsHeaders(MimeFor(full)));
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
            string[] needed = { "index.html", "web-boot.js", "mobile.js", "pwa.js", "mobile.css" };
            foreach (var name in needed)
            {
                var full = Path.Combine(mappedPath, name);
                if (!File.Exists(full))
                    throw new FileNotFoundException("Missing " + name + " at the mapped path.", full);
            }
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
            if (!e.IsSuccess)
            {
                StopBootWatch();
                ShowError("The game page failed to load (" + e.WebErrorStatus + ")." + MappedPathSuffix());
                return;
            }
            try { await Web.CoreWebView2.ExecuteScriptAsync(inject); } catch { }
            nativeMouse = false;
            mouseProbeStarted = false;
            injectMouse = false;
            Web.Focus(FocusState.Keyboard);
        }

        async void Core_ProcessFailed(CoreWebView2 sender, CoreWebView2ProcessFailedEventArgs e)
        {
            if (recovering) return;

            if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
            {
                unresponsiveHits++;
                // This event repeats while the renderer is stuck. Give it one cycle
                // to recover, then reload instead of leaving a dead menu.
                if (unresponsiveHits < 2) return;
            }

            if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessUnresponsive ||
                e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited)
            {
                recovering = true;
                unresponsiveHits = 0;
                try
                {
                    ShowBusy("The game stopped responding. Reloading...");
                    await Task.Delay(250);
                    if (Web.CoreWebView2 != null)
                    {
                        Setup.Visibility = Visibility.Collapsed;
                        Web.Visibility = Visibility.Visible;
                        Web.CoreWebView2.Reload();
                        recovering = false;
                        return;
                    }
                }
                catch { }
                recovering = false;
            }

            StopBootWatch();
            ShowError("The game browser process stopped (" + e.ProcessFailedKind + "). Press Retry.");
        }

        async void BootTimer_Tick(object sender, object e)
        {
            if (Web.CoreWebView2 == null) return;
            int gen = bootGeneration;
            try
            {
                var raw = await Web.CoreWebView2.ExecuteScriptAsync(
                    "(function(){var loading=document.querySelector('.loading');" +
                    "var count=document.querySelector('#loading-count');" +
                    "var status=document.querySelector('#loading-status');" +
                    "return JSON.stringify({loading:!!loading,count:count?count.textContent:'',status:status?status.textContent:''});})()");
                if (gen != bootGeneration) return;

                var json = UnwrapScriptString(raw);
                bool stillLoading = json.IndexOf("\"loading\":true", StringComparison.OrdinalIgnoreCase) >= 0;
                if (!stillLoading)
                {
                    StopBootWatch();
                    return;
                }

                var status = ReadJsonField(json, "status");
                if (status.IndexOf("Could not finish loading", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    StopBootWatch();
                    if (!bootRetried)
                    {
                        bootRetried = true;
                        ShowBusy("Retrying game start...");
                        await Start();
                        return;
                    }
                    ShowError(status + MappedPathSuffix() + " Press Retry.");
                    return;
                }

                var elapsed = DateTime.UtcNow - bootStartedUtc;
                if (elapsed.TotalMilliseconds >= GameBootTimeoutMs)
                {
                    StopBootWatch();
                    ShowError("The game stayed on \"Checking game files\" for too long. " +
                              status + " " + ReadJsonField(json, "count") +
                              MappedPathSuffix() + " Press Retry.");
                }
            }
            catch
            {
                if ((DateTime.UtcNow - bootStartedUtc).TotalMilliseconds >= GameBootTimeoutMs)
                {
                    StopBootWatch();
                    ShowError("The game did not finish starting." + MappedPathSuffix() + " Press Retry.");
                }
            }
        }

        void StopBootWatch()
        {
            bootTimer.Stop();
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

        void ShowSetup(string msg)
        {
            StopBootWatch();
            Status.Text = msg;
            Progress.Visibility = Visibility.Collapsed;
            Progress.IsIndeterminate = false;
            Web.Visibility = Visibility.Collapsed;
            Setup.Visibility = Visibility.Visible;
            RetryBtn.Visibility = Visibility.Collapsed;
            SetButtonsEnabled(true);
            DlBtn.Focus(FocusState.Programmatic);
        }

        void ShowError(string msg)
        {
            StopBootWatch();
            Status.Text = msg;
            Progress.Visibility = Visibility.Collapsed;
            Progress.IsIndeterminate = false;
            Web.Visibility = Visibility.Collapsed;
            Setup.Visibility = Visibility.Visible;
            RetryBtn.Visibility = Visibility.Visible;
            SetButtonsEnabled(true);
            RetryBtn.Focus(FocusState.Programmatic);
        }

        void ShowBusy(string msg)
        {
            Status.Text = msg;
            Progress.Visibility = Visibility.Visible;
            Progress.IsIndeterminate = true;
            Web.Visibility = Visibility.Collapsed;
            Setup.Visibility = Visibility.Visible;
            RetryBtn.Visibility = Visibility.Collapsed;
            SetButtonsEnabled(false);
        }

        void SetButtonsEnabled(bool enabled)
        {
            DlBtn.IsEnabled = enabled;
            UsbBtn.IsEnabled = enabled;
            PickBtn.IsEnabled = enabled;
            RetryBtn.IsEnabled = enabled;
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

        async Task<StorageFolder> FindGameRoot()
        {
            var local = await ApplicationData.Current.LocalFolder.TryGetItemAsync("Game") as StorageFolder;
            if (local != null)
            {
                var ready = await WithIndex(local);
                if (ready != null && await HasRequiredFiles(ready)) return ready;
            }

            if (StorageApplicationPermissions.FutureAccessList.ContainsItem("game"))
            {
                try
                {
                    var picked = await StorageApplicationPermissions.FutureAccessList.GetFolderAsync("game");
                    var ready = await WithIndex(picked);
                    if (ready != null && await HasRequiredFiles(ready))
                        return ready;
                }
                catch { }
            }

            return await FromRemovable();
        }

        async Task<StorageFolder> FromRemovable()
        {
            var scan = ScanRemovable();
            var finished = await Task.WhenAny(scan, Task.Delay(UsbScanTimeoutMs));
            if (finished != scan)
            {
                Status.Text = "USB / SSD scan timed out.";
                return null;
            }
            return await scan;
        }

        async Task<StorageFolder> ScanRemovable()
        {
            try
            {
                var drives = await KnownFolders.RemovableDevices.GetFoldersAsync();
                foreach (var d in drives)
                {
                    var places = new List<StorageFolder> { d };
                    var subs = await d.GetFoldersAsync();
                    int n = 0;
                    foreach (var sf in subs)
                    {
                        if (++n > 60) break;
                        var nm = sf.Name.ToLowerInvariant();
                        if (nm.Contains("ygo") || nm.Contains("rogue") || nm.Contains("game") || nm.Contains("web"))
                            places.Add(sf);
                    }
                    foreach (var pl in places)
                    {
                        var direct = await WithIndex(pl);
                        if (direct != null && await HasRequiredFiles(direct))
                            return direct;

                        foreach (var file in await pl.GetFilesAsync())
                        {
                            var fn = file.Name.ToLowerInvariant();
                            if (fn.EndsWith(".zip") && (fn.StartsWith("web") || fn.Contains("ygo")))
                            {
                                SetProgress("Importing " + file.Name + " from drive...", null);
                                var tmp = await file.CopyAsync(ApplicationData.Current.TemporaryFolder, "web.zip", NameCollisionOption.ReplaceExisting);
                                await Unpack(tmp);
                                await tmp.DeleteAsync();
                                var local = await ApplicationData.Current.LocalFolder.TryGetItemAsync("Game") as StorageFolder;
                                if (local != null) return await WithIndex(local);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Status.Text = "Drive scan failed: " + ex.Message;
            }
            return null;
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
            foreach (var btn in ShellButtons())
            {
                if (btn.Visibility != Visibility.Visible || !btn.IsEnabled) continue;
                var transform = btn.TransformToVisual(this);
                var topLeft = transform.TransformPoint(new Windows.Foundation.Point(0, 0));
                if (x >= topLeft.X && y >= topLeft.Y &&
                    x <= topLeft.X + btn.ActualWidth && y <= topLeft.Y + btn.ActualHeight)
                {
                    btn.Focus(FocusState.Pointer);
                    if (btn == RetryBtn) Retry_Click(btn, new RoutedEventArgs());
                    else if (btn == DlBtn) Download_Click(btn, new RoutedEventArgs());
                    else if (btn == UsbBtn) Usb_Click(btn, new RoutedEventArgs());
                    else if (btn == PickBtn) Pick_Click(btn, new RoutedEventArgs());
                    return;
                }
            }
        }

        Button[] ShellButtons()
        {
            return new[] { RetryBtn, DlBtn, UsbBtn, PickBtn };
        }

        void Page_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (Setup.Visibility != Visibility.Visible) return;
            if (e.Key == VirtualKey.GamepadA || e.Key == VirtualKey.GamepadDPadDown ||
                e.Key == VirtualKey.GamepadDPadUp || e.Key == VirtualKey.GamepadDPadLeft ||
                e.Key == VirtualKey.GamepadDPadRight)
                return;

            var buttons = new List<Button>();
            foreach (var btn in ShellButtons())
                if (btn.Visibility == Visibility.Visible && btn.IsEnabled)
                    buttons.Add(btn);
            if (buttons.Count == 0) return;

            int index = buttons.FindIndex(b => b.FocusState != FocusState.Unfocused);
            if (index < 0) index = 0;

            if (e.Key == VirtualKey.Down || e.Key == VirtualKey.Tab || e.Key == VirtualKey.S)
            {
                buttons[(index + 1) % buttons.Count].Focus(FocusState.Keyboard);
                e.Handled = true;
            }
            else if (e.Key == VirtualKey.Up || e.Key == VirtualKey.W)
            {
                buttons[(index - 1 + buttons.Count) % buttons.Count].Focus(FocusState.Keyboard);
                e.Handled = true;
            }
            else if (e.Key == VirtualKey.Enter || e.Key == VirtualKey.Space)
            {
                // Leave confirm to the focused XAML button so it is not clicked twice.
                buttons[index].Focus(FocusState.Keyboard);
            }
        }

        // ---------- buttons ----------

        async void Retry_Click(object sender, RoutedEventArgs e)
        {
            bootRetried = false;
            unresponsiveHits = 0;
            await Start();
        }

        async void Download_Click(object sender, RoutedEventArgs e)
        {
            if (busy) return;
            if (string.IsNullOrWhiteSpace(ZipUrl))
            {
                ShowError("No download link set. Put the zip link in ZipUrl (MainPage.xaml.cs), or use Choose game folder.");
                return;
            }
            busy = true;
            try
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
                busy = false;
                await Start();
            }
            catch (OperationCanceledException)
            {
                ShowError("Download timed out. Check the Xbox network connection and press Retry." + MappedPathSuffix());
            }
            catch (Exception ex)
            {
                ShowError("Download failed: " + ex.Message + MappedPathSuffix());
            }
            finally
            {
                busy = false;
            }
        }

        async void Usb_Click(object sender, RoutedEventArgs e)
        {
            await Start();
        }

        async void Pick_Click(object sender, RoutedEventArgs e)
        {
            if (busy) return;
            var p = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            p.FileTypeFilter.Add("*");
            var f = await p.PickSingleFolderAsync();
            if (f == null) return;
            StorageApplicationPermissions.FutureAccessList.AddOrReplace("game", f);
            await Start();
        }
    }
}
