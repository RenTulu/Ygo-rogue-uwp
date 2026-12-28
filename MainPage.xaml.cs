using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;
using Windows.Data.Json;
using Windows.Gaming.Input;
using Windows.Storage;
using Windows.Storage.AccessCache;
using Windows.Storage.Pickers;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace YgoRogueXbox
{
    public sealed partial class MainPage : Page
    {
        const string GameUrl = "https://ygo-rogue.pages.dev/";
        const string FallbackZipUrl = "https://github.com/Thronior/ygo-rogue-duelist/releases/download/v0.2.69/web-0.2.69.zip";
        const string LocalHost = "ygo.local";

        static readonly HttpClient Http = CreateHttp();
        readonly DispatcherTimer padTimer = new DispatcherTimer();
        string inject = "";
        bool webReady;
        bool loadingLocal;

        public MainPage()
        {
            InitializeComponent();
            ElementSoundPlayer.State = ElementSoundPlayerState.Off;
            SystemNavigationManager.GetForCurrentView().BackRequested += (s, e) => e.Handled = true;

            padTimer.Interval = TimeSpan.FromMilliseconds(16);
            padTimer.Tick += async (s, e) => await PushPadAsync();

            Loaded += async (s, e) =>
            {
                try
                {
                    var f = await StorageFile.GetFileFromApplicationUriAsync(new Uri("ms-appx:///Assets/inject.js"));
                    inject = await FileIO.ReadTextAsync(f);
                }
                catch { inject = ""; }

                SetupKeys();
                await StartAsync();
            };
        }

        static HttpClient CreateHttp()
        {
            var http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("YgoRogueXbox");
            return http;
        }

        async Task StartAsync()
        {
            try
            {
                await EnsureWebAsync();
            }
            catch (Exception ex)
            {
                ShowSetup("WebView2 failed to start: " + ex.Message);
                return;
            }

            var local = await FindGameRoot();
            if (local != null)
            {
                await LoadLocalAsync(local);
                return;
            }

            await LoadOnlineAsync();
        }

        async Task EnsureWebAsync()
        {
            if (webReady) return;
            await Web.EnsureCoreWebView2Async();
            var core = Web.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            if (!string.IsNullOrEmpty(inject))
                await core.AddScriptToExecuteOnDocumentCreatedAsync(inject);

            core.NavigationCompleted += async (sender, args) =>
            {
                if (!args.IsSuccess)
                {
                    if (!loadingLocal)
                    {
                        var root = await FindGameRoot();
                        if (root != null)
                        {
                            await LoadLocalAsync(root);
                            return;
                        }
                        ShowSetup("Could not load the online game (" + args.WebErrorStatus + "). Download the files, plug in a USB/SSD with the web zip, or choose a folder.");
                    }
                    else
                    {
                        ShowSetup("Could not load the local game files (" + args.WebErrorStatus + ").");
                    }
                    return;
                }

                Setup.Visibility = Visibility.Collapsed;
                Web.Visibility = Visibility.Visible;
                Web.Focus(FocusState.Programmatic);
            };

            webReady = true;
            padTimer.Start();
        }

        async Task LoadOnlineAsync()
        {
            loadingLocal = false;
            Setup.Visibility = Visibility.Collapsed;
            Web.Visibility = Visibility.Visible;
            Status.Text = "";
            Web.CoreWebView2.Navigate(GameUrl);
            Web.Focus(FocusState.Programmatic);
            await Task.CompletedTask;
        }

        async Task LoadLocalAsync(StorageFolder root)
        {
            loadingLocal = true;
            Setup.Visibility = Visibility.Collapsed;
            Web.Visibility = Visibility.Visible;
            try
            {
                Web.CoreWebView2.SetVirtualHostNameToFolderMapping(
                    LocalHost,
                    root.Path,
                    CoreWebView2HostResourceAccessKind.Allow);
                Web.CoreWebView2.Navigate("https://" + LocalHost + "/index.html");
                Web.Focus(FocusState.Programmatic);
            }
            catch (Exception ex)
            {
                ShowSetup("Could not open local game files: " + ex.Message);
            }
            await Task.CompletedTask;
        }

        void ShowSetup(string msg)
        {
            Status.Text = msg;
            Web.Visibility = Visibility.Collapsed;
            Setup.Visibility = Visibility.Visible;
            OnlineBtn.IsEnabled = true;
            DlBtn.IsEnabled = true;
            UsbBtn.IsEnabled = true;
            PickBtn.IsEnabled = true;
            OnlineBtn.Focus(FocusState.Programmatic);
        }

        void Busy(string msg)
        {
            Status.Text = msg;
            Web.Visibility = Visibility.Collapsed;
            Setup.Visibility = Visibility.Visible;
            OnlineBtn.IsEnabled = false;
            DlBtn.IsEnabled = false;
            UsbBtn.IsEnabled = false;
            PickBtn.IsEnabled = false;
        }

        async Task<StorageFolder> FindGameRoot()
        {
            var candidates = new List<StorageFolder>();
            var local = await ApplicationData.Current.LocalFolder.TryGetItemAsync("Game") as StorageFolder;
            if (local != null) candidates.Add(local);
            if (StorageApplicationPermissions.FutureAccessList.ContainsItem("game"))
            {
                try { candidates.Add(await StorageApplicationPermissions.FutureAccessList.GetFolderAsync("game")); }
                catch { }
            }
            foreach (var c in candidates)
            {
                var r = await WithIndex(c);
                if (r != null) return r;
            }
            return await FromRemovable();
        }

        async Task<StorageFolder> FromRemovable()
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
                        if (direct != null) return direct;
                        foreach (var file in await pl.GetFilesAsync())
                        {
                            var fn = file.Name.ToLowerInvariant();
                            if (fn.EndsWith(".zip") && (fn.StartsWith("web") || fn.Contains("ygo")))
                            {
                                Busy("Importing " + file.Name + " from drive...");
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
            catch (Exception ex) { Status.Text = "Drive scan failed: " + ex.Message; }
            return null;
        }

        async Task Unpack(StorageFile zip)
        {
            Status.Text = "Unpacking...";
            var old = await ApplicationData.Current.LocalFolder.TryGetItemAsync("Game");
            if (old != null) await old.DeleteAsync();
            var target = await ApplicationData.Current.LocalFolder.CreateFolderAsync("Game");
            await Task.Run(() => ZipFile.ExtractToDirectory(zip.Path, target.Path));
        }

        async Task<StorageFolder> WithIndex(StorageFolder f)
        {
            if (await f.TryGetItemAsync("index.html") != null) return f;
            foreach (var sub in await f.GetFoldersAsync())
                if (await sub.TryGetItemAsync("index.html") != null) return sub;
            return null;
        }

        async Task<string> ResolveZipUrlAsync()
        {
            try
            {
                var json = await Http.GetStringAsync("https://api.github.com/repos/Thronior/ygo-rogue-duelist/releases/latest");
                var obj = JsonObject.Parse(json);
                foreach (var item in obj.GetNamedArray("assets"))
                {
                    var asset = item.GetObject();
                    var name = asset.GetNamedString("name", "");
                    if (name.StartsWith("web-") && name.EndsWith(".zip") && name.IndexOf("delta", StringComparison.OrdinalIgnoreCase) < 0)
                        return asset.GetNamedString("browser_download_url");
                }
            }
            catch { }
            return FallbackZipUrl;
        }

        async void Online_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await EnsureWebAsync();
                await LoadOnlineAsync();
            }
            catch (Exception ex)
            {
                ShowSetup("Failed: " + ex.Message);
            }
        }

        async void Download_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Busy("Looking up the latest game files...");
                var zipUrl = await ResolveZipUrlAsync();
                Busy("Downloading game files...");
                var zip = await ApplicationData.Current.TemporaryFolder.CreateFileAsync("web.zip", CreationCollisionOption.ReplaceExisting);
                using (var resp = await Http.GetAsync(zipUrl, HttpCompletionOption.ResponseHeadersRead))
                {
                    resp.EnsureSuccessStatusCode();
                    using (var src = await resp.Content.ReadAsStreamAsync())
                    using (var dst = await zip.OpenStreamForWriteAsync())
                    {
                        dst.SetLength(0);
                        await src.CopyToAsync(dst);
                    }
                }
                await Unpack(zip);
                await zip.DeleteAsync();
                var root = await FindGameRoot();
                if (root == null)
                {
                    ShowSetup("Download finished, but index.html was not found in the zip.");
                    return;
                }
                await EnsureWebAsync();
                await LoadLocalAsync(root);
            }
            catch (Exception ex)
            {
                ShowSetup("Failed: " + ex.Message);
            }
        }

        async void Usb_Click(object sender, RoutedEventArgs e)
        {
            Busy("Looking for a USB / SSD drive...");
            var root = await FromRemovable();
            if (root == null)
            {
                ShowSetup("No game files found on a USB / SSD drive.");
                return;
            }
            await EnsureWebAsync();
            await LoadLocalAsync(root);
        }

        async void Pick_Click(object sender, RoutedEventArgs e)
        {
            var p = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            p.FileTypeFilter.Add("*");
            var f = await p.PickSingleFolderAsync();
            if (f == null) return;
            StorageApplicationPermissions.FutureAccessList.AddOrReplace("game", f);
            var root = await WithIndex(f);
            if (root == null)
            {
                ShowSetup("That folder does not contain index.html.");
                return;
            }
            await EnsureWebAsync();
            await LoadLocalAsync(root);
        }

        void SetupKeys()
        {
            try
            {
                Window.Current.CoreWindow.KeyDown += async (s, a) =>
                {
                    if (!webReady || Web.CoreWebView2 == null) return;
                    string key = null;
                    int code = 0;
                    switch (a.VirtualKey)
                    {
                        case Windows.System.VirtualKey.Up: key = "ArrowUp"; code = 38; break;
                        case Windows.System.VirtualKey.Down: key = "ArrowDown"; code = 40; break;
                        case Windows.System.VirtualKey.Left: key = "ArrowLeft"; code = 37; break;
                        case Windows.System.VirtualKey.Right: key = "ArrowRight"; code = 39; break;
                        case Windows.System.VirtualKey.Enter: key = "Enter"; code = 13; break;
                        case Windows.System.VirtualKey.Space: key = " "; code = 32; break;
                        case Windows.System.VirtualKey.Escape: key = "Escape"; code = 27; break;
                        case Windows.System.VirtualKey.GamepadB: key = "Escape"; code = 27; break;
                        case Windows.System.VirtualKey.Back: key = "Backspace"; code = 8; break;
                        case Windows.System.VirtualKey.Tab: key = "Tab"; code = 9; break;
                    }
                    if (key == null) return;
                    try
                    {
                        var jsKey = key == "\\" ? "\\\\" : key.Replace("'", "\\'");
                        await Web.CoreWebView2.ExecuteScriptAsync(
                            "window.__ygoKey && window.__ygoKey('keydown','" + jsKey + "'," + code + ")");
                    }
                    catch { }
                };
            }
            catch { }
        }

        async Task PushPadAsync()
        {
            if (!webReady || Web.CoreWebView2 == null) return;
            try
            {
                var pads = Gamepad.Gamepads;
                if (pads.Count == 0)
                {
                    await Web.CoreWebView2.ExecuteScriptAsync("window.__xboxPad && window.__xboxPad(null)");
                    return;
                }

                var r = pads[0].GetCurrentReading();
                uint b = 0;
                if (r.Buttons.HasFlag(GamepadButtons.A)) b |= 1u << 0;
                if (r.Buttons.HasFlag(GamepadButtons.B)) b |= 1u << 1;
                if (r.Buttons.HasFlag(GamepadButtons.X)) b |= 1u << 2;
                if (r.Buttons.HasFlag(GamepadButtons.Y)) b |= 1u << 3;
                if (r.Buttons.HasFlag(GamepadButtons.LeftShoulder)) b |= 1u << 4;
                if (r.Buttons.HasFlag(GamepadButtons.RightShoulder)) b |= 1u << 5;
                if (r.LeftTrigger > 0.5) b |= 1u << 6;
                if (r.RightTrigger > 0.5) b |= 1u << 7;
                if (r.Buttons.HasFlag(GamepadButtons.View)) b |= 1u << 8;
                if (r.Buttons.HasFlag(GamepadButtons.Menu)) b |= 1u << 9;
                if (r.Buttons.HasFlag(GamepadButtons.LeftThumbstick)) b |= 1u << 10;
                if (r.Buttons.HasFlag(GamepadButtons.RightThumbstick)) b |= 1u << 11;
                if (r.Buttons.HasFlag(GamepadButtons.DPadUp)) b |= 1u << 12;
                if (r.Buttons.HasFlag(GamepadButtons.DPadDown)) b |= 1u << 13;
                if (r.Buttons.HasFlag(GamepadButtons.DPadLeft)) b |= 1u << 14;
                if (r.Buttons.HasFlag(GamepadButtons.DPadRight)) b |= 1u << 15;

                // Gamepad API Y axes are inverted relative to Windows.Gaming.Input.
                string json = "{\"b\":" + b +
                    ",\"lt\":" + r.LeftTrigger.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                    ",\"rt\":" + r.RightTrigger.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                    ",\"lx\":" + r.LeftThumbstickX.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                    ",\"ly\":" + (-r.LeftThumbstickY).ToString(System.Globalization.CultureInfo.InvariantCulture) +
                    ",\"rx\":" + r.RightThumbstickX.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                    ",\"ry\":" + (-r.RightThumbstickY).ToString(System.Globalization.CultureInfo.InvariantCulture) +
                    "}";
                await Web.CoreWebView2.ExecuteScriptAsync("window.__xboxPad && window.__xboxPad(" + json + ")");
            }
            catch { }
        }
    }
}
