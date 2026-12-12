using Windows.ApplicationModel.Activation;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace GreenVitaUwp
{
    sealed partial class App : Application
    {
        public App()
        {
            Ui.InitializeLanguage();
            InitializeComponent();
            RequiresPointerMode = ApplicationRequiresPointerMode.WhenRequested;
            Suspending += OnSuspending;
        }
        protected override void OnLaunched(LaunchActivatedEventArgs e)
        {
            var frame = Window.Current.Content as Frame;
            if (frame == null) { frame = new Frame(); Window.Current.Content = frame; }
            if (frame.Content == null) frame.Navigate(typeof(MainPage), e.Arguments);
            (frame.Content as MainPage)?.HandleLaunchArguments(e.Arguments);
            Window.Current.Activate();
        }
        private async void OnSuspending(object sender, Windows.ApplicationModel.SuspendingEventArgs e)
        {
            var deferral = e.SuspendingOperation.GetDeferral();
            try
            {
                var frame = Window.Current.Content as Frame;
                var page = frame == null ? null : frame.Content as MainPage;
                if (page != null) await page.ShutdownStreamAsync();
            }
            finally { deferral.Complete(); }
        }
    }
}
