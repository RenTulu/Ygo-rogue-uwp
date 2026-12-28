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
            // Xbox mouse mode turns the stick into a cursor and makes the card wheel hard to use.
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
