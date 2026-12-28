using System;
using System.Threading.Tasks;
using PlxFlow.Services;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Navigation;

namespace PlxFlow.Views
{
    /// <summary>Signs in with a plex.tv link code, so no password is ever typed into this app.</summary>
    public sealed partial class LoginPage : Page
    {
        private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(10);

        private readonly PlexClient _client = PlexClient.Instance;
        // Bumped whenever the pending sign-in is abandoned, which stops its polling loop.
        private int _attempt;

        public LoginPage()
        {
            InitializeComponent();
        }

        protected override async void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            await DownloadStore.Instance.LoadAsync();
            await LocalPlaylists.Instance.LoadAsync();
            Services.Audio.Eq.Load();
            if (_client.IsLoggedIn) await ConnectAsync(saved: true);
            else ShowStart("", false);
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            base.OnNavigatedFrom(e);
            _attempt++;
        }

        private void ShowStart(string status, bool isError)
        {
            PbBusy.IsActive = false;
            PanelCode.Visibility = Visibility.Collapsed;
            PanelStart.Visibility = Visibility.Visible;
            BtnSignIn.IsEnabled = true;
            SetStatus(status, isError);
        }

        private void SetStatus(string text, bool isError)
        {
            TvStatus.Text = text;
            TvStatus.Foreground = new SolidColorBrush(isError
                ? Color.FromArgb(255, 229, 72, 77)
                : Color.FromArgb(255, 160, 160, 160));
        }

        private async void SignIn_Click(object sender, RoutedEventArgs e)
        {
            int attempt = ++_attempt;
            BtnSignIn.IsEnabled = false;
            SetStatus("Contacting plex.tv...", false);

            var pin = await _client.CreatePinAsync();
            if (attempt != _attempt) return;
            if (pin == null)
            {
                ShowStart("Could not reach plex.tv. Check the internet connection and try again", true);
                return;
            }

            TvCode.Text = pin.Code.ToUpperInvariant();
            PanelStart.Visibility = Visibility.Collapsed;
            PanelCode.Visibility = Visibility.Visible;
            SetStatus("Waiting for the code to be entered", false);

            var deadline = DateTime.UtcNow + CodeLifetime;
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(PollInterval);
                if (attempt != _attempt) return;
                bool linked = await _client.CheckPinAsync(pin);
                if (attempt != _attempt) return;
                if (linked)
                {
                    await ConnectAsync(saved: false);
                    return;
                }
            }
            ShowStart("The code expired. Get a new one", true);
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            _attempt++;
            ShowStart("", false);
        }

        private async Task ConnectAsync(bool saved)
        {
            PanelStart.Visibility = Visibility.Collapsed;
            PanelCode.Visibility = Visibility.Collapsed;
            PbBusy.IsActive = true;
            SetStatus("Finding your Plex Media Server...", false);

            var result = saved ? await _client.ConnectWithSavedSessionAsync() : await _client.ConnectAsync();
            if (result.Success || (saved && _client.IsLoggedIn))
            {
                // With a saved sign-in the library opens even when the server is unreachable right now;
                // the main page shows the connection state and retries on resume.
                Frame.Navigate(typeof(MainPage));
                Frame.BackStack.Clear();
                return;
            }
            ShowStart(result.Error, true);
        }
    }
}
