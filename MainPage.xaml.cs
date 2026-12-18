using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Storage;
using Windows.Storage.AccessCache;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.UI.Core;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.Web;

namespace YgoRogueXbox
{
    public sealed partial class MainPage : Page
    {
        // Paste the link of web-x.x.x.zip from the game's GitHub Releases page here
        // (tap the file on the releases page -> copy link address).
        const string ZipUrl = "";"https://github.com/Thronior/ygo-rogue-duelist/releases/download/v0.2.64/web-0.2.64.zip";

        const string LocalTag = "ygo";
        string inject = "";

        public MainPage()
        {
            InitializeComponent();
            ElementSoundPlayer.State = ElementSoundPlayerState.Off;
            ApplicationView.GetForCurrentView().SetDesiredBoundsMode(ApplicationViewBoundsMode.UseCoreWindow);
            SystemNavigationManager.GetForCurrentView().BackRequested += (s, e) => e.Handled = true;

            Loaded += async (s, e) =>
            {
                var f = await StorageFile.GetFileFromApplicationUriAsync(new Uri("ms-appx:///Assets/inject.js"));
                inject = await FileIO.ReadTextAsync(f);
                await Start();
            };
        }

        // ---------- finding / starting the game ----------

        async Task Start()
        {
            var root = await FindGameRoot();
            if (root == null)
            {
                ShowSetup("Game files not found. Download them, plug in a USB/SSD with the web zip (or unzipped folder) in its top folder, or choose a folder.");
                return;
            }
            Setup.Visibility = Visibility.Collapsed;
            Web.Visibility = Visibility.Visible;
            var resolver = new FolderResolver(root, LocalTag);
            Web.NavigateToLocalStreamUri(Web.BuildLocalStreamUri(LocalTag, "/index.html"), resolver);
            Web.Focus(FocusState.Programmatic);
        }

        void ShowSetup(string msg)
        {
            Status.Text = msg;
            Web.Visibility = Visibility.Collapsed;
            Setup.Visibility = Visibility.Visible;
            DlBtn.IsEnabled = true;
            UsbBtn.IsEnabled = true;
            PickBtn.IsEnabled = true;
            DlBtn.Focus(FocusState.Programmatic);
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

        // Look on USB / SSD drives for an unzipped game folder or a web*.zip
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
                        // 1) a ready-to-run folder
                        var direct = await WithIndex(pl);
                        if (direct != null) return direct;
                        // 2) a web-*.zip to import into app storage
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

        void Busy(string msg)
        {
            Status.Text = msg;
            Web.Visibility = Visibility.Collapsed;
            Setup.Visibility = Visibility.Visible;
            DlBtn.IsEnabled = false; UsbBtn.IsEnabled = false; PickBtn.IsEnabled = false;
        }

        async Task Unpack(StorageFile zip)
        {
            Status.Text = "Unpacking...";
            var old = await ApplicationData.Current.LocalFolder.TryGetItemAsync("Game");
            if (old != null) await old.DeleteAsync();
            var target = await ApplicationData.Current.LocalFolder.CreateFolderAsync("Game");
            await Task.Run(() => ZipFile.ExtractToDirectory(zip.Path, target.Path));
        }

        // index.html may be in the folder itself or one level down
        async Task<StorageFolder> WithIndex(StorageFolder f)
        {
            if (await f.TryGetItemAsync("index.html") != null) return f;
            foreach (var sub in await f.GetFoldersAsync())
                if (await sub.TryGetItemAsync("index.html") != null) return sub;
            return null;
        }

        // ---------- buttons ----------

        async void Download_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(ZipUrl))
            {
                Status.Text = "No download link set. Put the zip link in ZipUrl (MainPage.xaml.cs), or use Choose game folder.";
                return;
            }
            try
            {
                Busy("Downloading game files...");
                var zip = await ApplicationData.Current.TemporaryFolder.CreateFileAsync("web.zip", CreationCollisionOption.ReplaceExisting);
                using (var http = new HttpClient())
                using (var resp = await http.GetAsync(ZipUrl, HttpCompletionOption.ResponseHeadersRead))
                {
                    resp.EnsureSuccessStatusCode();
                    using (var src = await resp.Content.ReadAsStreamAsync())
                    using (var dst = await zip.OpenStreamForWriteAsync())
                        await src.CopyToAsync(dst);
                }
                await Unpack(zip);
                await zip.DeleteAsync();
                await Start();
            }
            catch (Exception ex)
            {
                ShowSetup("Failed: " + ex.Message);
            }
        }

        async void Usb_Click(object sender, RoutedEventArgs e)
        {
            Busy("Looking for a USB / SSD drive...");
            await Start();
        }

        async void Pick_Click(object sender, RoutedEventArgs e)
        {
            var p = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            p.FileTypeFilter.Add("*");
            var f = await p.PickSingleFolderAsync();
            if (f == null) return;
            StorageApplicationPermissions.FutureAccessList.AddOrReplace("game", f);
            await Start();
        }

        // ---------- WebView plumbing ----------

        async void Inject()
        {
            try { await Web.InvokeScriptAsync("eval", new[] { inject }); } catch { }
        }

        void Web_DOMContentLoaded(WebView s, WebViewDOMContentLoadedEventArgs e) { Inject(); }

        void Web_NavigationCompleted(WebView s, WebViewNavigationCompletedEventArgs e)
        {
            Inject();
            Web.Focus(FocusState.Programmatic);
        }

        void Web_NewWindowRequested(WebView s, WebViewNewWindowRequestedEventArgs e) { e.Handled = true; }

        void Web_FullScreenChanged(WebView s, object e)
        {
            var v = ApplicationView.GetForCurrentView();
            if (Web.ContainsFullScreenElement) v.TryEnterFullScreenMode();
            else v.ExitFullScreenMode();
        }
    }

    // Serves files from a StorageFolder to the WebView (ms-local-stream://)
    sealed class FolderResolver : IUriToStreamResolver
    {
        readonly StorageFolder root;
        readonly string tag;
        public FolderResolver(StorageFolder root, string tag) { this.root = root; this.tag = tag; }

        public IAsyncOperation<IInputStream> UriToStreamAsync(Uri uri)
        {
            return Open(uri).AsAsyncOperation();
        }

        async Task<IInputStream> Open(Uri uri)
        {
            try
            {
                var rel = Uri.UnescapeDataString(uri.AbsolutePath).TrimStart('/');
                if (rel.StartsWith(tag + "/")) rel = rel.Substring(tag.Length + 1);
                if (rel.Length == 0) rel = "index.html";
                var file = await root.GetFileAsync(rel.Replace('/', '\\'));
                return await file.OpenReadAsync();
            }
            catch { return null; }
        }
    }
}
