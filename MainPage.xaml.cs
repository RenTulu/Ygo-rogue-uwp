using System;
using Windows.Storage;
using Windows.UI.Core;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;

namespace YgoRogueXbox
{
    public sealed partial class MainPage : Page
    {
        // IMPORTANT: use the DIRECT game URL (the iframe src on the itch page),
        // NOT the itch.io page. Scripts can't be injected into a cross-origin iframe.
        const string GameUrl = "https://CHANGE-ME-TO-THE-GAME-URL/";

        string inject = "";

        public MainPage()
        {
            InitializeComponent();
            ElementSoundPlayer.State = ElementSoundPlayerState.Off;
            ApplicationView.GetForCurrentView().SetDesiredBoundsMode(ApplicationViewBoundsMode.UseCoreWindow);
            // B button = system "back"; swallow it so the app isn't closed. The game still sees B.
            SystemNavigationManager.GetForCurrentView().BackRequested += (s, e) => e.Handled = true;

            Loaded += async (s, e) =>
            {
                var f = await StorageFile.GetFileFromApplicationUriAsync(new Uri("ms-appx:///Assets/inject.js"));
                inject = await FileIO.ReadTextAsync(f);
                Web.Navigate(new Uri(GameUrl));
                Web.Focus(FocusState.Programmatic);
            };
        }

        async void Inject()
        {
            try { await Web.InvokeScriptAsync("eval", new[] { inject }); } catch { }
        }

        void Web_DOMContentLoaded(WebView s, WebViewDOMContentLoadedEventArgs e) { Inject(); }

        void Web_NavigationCompleted(WebView s, WebViewNavigationCompletedEventArgs e)
        {
            Inject();   // script is guarded, safe to run twice
            Web.Focus(FocusState.Programmatic);
        }

        void Web_NewWindowRequested(WebView s, WebViewNewWindowRequestedEventArgs e)
        {
            e.Handled = true;   // block pop-ups / external links
        }

        void Web_FullScreenChanged(WebView s, object e)
        {
            var v = ApplicationView.GetForCurrentView();
            if (Web.ContainsFullScreenElement) v.TryEnterFullScreenMode();
            else v.ExitFullScreenMode();
        }
    }
}
