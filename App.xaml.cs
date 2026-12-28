using Windows.ApplicationModel;
using Windows.ApplicationModel.Activation;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace YgoRogueXbox
{
    sealed partial class App : Application
    {
        public App()
        {
            InitializeComponent();
            // Keep Xbox mouse mode off so the controller stays on focus navigation
            // and never turns into a cursor. A physical USB mouse is separate from
            // that gamepad cursor and is handled by the page and WebView2.
            RequiresPointerMode = ApplicationRequiresPointerMode.WhenRequested;
            Suspending += (s, e) => { var d = e.SuspendingOperation.GetDeferral(); d.Complete(); };
        }

        void Init(string args)
        {
            ApplicationViewScaling.TrySetDisableLayoutScaling(true);
            var frame = Window.Current.Content as Frame;
            if (frame == null)
            {
                frame = new Frame();
                Window.Current.Content = frame;
            }
            if (frame.Content == null) frame.Navigate(typeof(MainPage), args);
            Window.Current.Activate();
        }

        protected override void OnLaunched(LaunchActivatedEventArgs e) { Init(e.Arguments); }
        protected override void OnFileActivated(FileActivatedEventArgs e) { Init(null); }
    }
}
