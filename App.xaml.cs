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
            // Turn off Xbox's built-in "mouse mode" (left stick cursor) so the
            // game receives real gamepad input. Real USB/BT mice still work.
            RequiresPointerMode = ApplicationRequiresPointerMode.WhenRequested;
            Suspending += (s, e) => { var d = e.SuspendingOperation.GetDeferral(); d.Complete(); };
        }

        protected override void OnLaunched(LaunchActivatedEventArgs e)
        {
            ApplicationViewScaling.TrySetDisableLayoutScaling(true);   // no overscan scaling
            var frame = Window.Current.Content as Frame;
            if (frame == null)
            {
                frame = new Frame();
                Window.Current.Content = frame;
            }
            if (frame.Content == null) frame.Navigate(typeof(MainPage), e.Arguments);
            Window.Current.Activate();
        }
    }
}
