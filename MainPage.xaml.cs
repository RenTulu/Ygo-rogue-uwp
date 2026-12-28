using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;
using Windows.Storage;
using Windows.Storage.AccessCache;
using Windows.Storage.Pickers;
using Windows.UI.Core;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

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
        DispatcherTimer bootTimer;
        DateTime bootStartedUtc;
        int bootGeneration;
        bool webReady;
        bool busy;

        public MainPage()
        {
            InitializeComponent();
            ElementSoundPlayer.State = ElementSoundPlayerState.Off;
            ApplicationView.GetForCurrentView().SetDesiredBoundsMode(ApplicationViewBoundsMode.UseCoreWindow);
            SystemNavigationManager.GetForCurrentView().BackRequested += (s, e) => e.Handled = true;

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
                root = await FolderForBrowser(root);
                await LaunchGame(root);
            }
            catch (Exception ex)
            {
                ShowError(ex.Message);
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

            Setup.Visibility = Visibility.Collapsed;
            Web.Visibility = Visibility.Visible;
            Progress.Visibility = Visibility.Collapsed;
            Web.Focus(FocusState.Programmatic);

            bootGeneration++;
            bootStartedUtc = DateTime.UtcNow;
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
            core.NavigationCompleted += Core_NavigationCompleted;
            core.ProcessFailed += Core_ProcessFailed;
            core.NewWindowRequested += (s, e) => e.Handled = true;
            if (!string.IsNullOrEmpty(inject))
                await core.AddScriptToExecuteOnDocumentCreatedAsync(inject);
            webReady = true;
        }

        void MapGameFolder(StorageFolder root)
        {
            if (string.IsNullOrEmpty(root.Path))
                throw new InvalidOperationException("The game folder has no filesystem path, so it cannot be served to the browser.");
            try { Web.CoreWebView2.ClearVirtualHostNameToFolderMapping(VirtualHost); } catch { }
            Web.CoreWebView2.SetVirtualHostNameToFolderMapping(
                VirtualHost, root.Path, CoreWebView2HostResourceAccessKind.Allow);
        }

        async void Core_NavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            if (!e.IsSuccess)
            {
                StopBootWatch();
                ShowError("The game page failed to load (" + e.WebErrorStatus + ").");
                return;
            }
            try { await Web.CoreWebView2.ExecuteScriptAsync(inject); } catch { }
            Web.Focus(FocusState.Programmatic);
        }

        void Core_ProcessFailed(CoreWebView2 sender, CoreWebView2ProcessFailedEventArgs e)
        {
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

                var elapsed = DateTime.UtcNow - bootStartedUtc;
                if (elapsed.TotalMilliseconds >= GameBootTimeoutMs)
                {
                    StopBootWatch();
                    ShowError("The game stayed on \"Checking game files\" for too long. " +
                              ReadJsonField(json, "status") + " " + ReadJsonField(json, "count") +
                              " Press Retry.");
                }
            }
            catch
            {
                if ((DateTime.UtcNow - bootStartedUtc).TotalMilliseconds >= GameBootTimeoutMs)
                {
                    StopBootWatch();
                    ShowError("The game did not finish starting. Press Retry.");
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

        // Prefer a real filesystem path so WebView2 can map the folder. If a picker or USB
        // folder has no path, copy it into LocalState first.
        async Task<StorageFolder> FolderForBrowser(StorageFolder source)
        {
            if (!string.IsNullOrEmpty(source.Path)) return source;

            SetProgress("Copying game files into app storage...", null);
            var local = ApplicationData.Current.LocalFolder;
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

        // ---------- buttons ----------

        async void Retry_Click(object sender, RoutedEventArgs e)
        {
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
                ShowError("Download timed out. Check the Xbox network connection and press Retry.");
            }
            catch (Exception ex)
            {
                ShowError("Download failed: " + ex.Message);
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
