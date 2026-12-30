using System;
using System.Linq;
using System.Threading.Tasks;
using PlxFlow.Services;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Navigation;

namespace PlxFlow.Views
{
    /// <summary>
    /// Signs in to a server: Plex with a plex.tv link code, so no Plex password is typed here, or Jellyfin
    /// with its address, user name and password. Also where the app reconnects after switching servers.
    /// </summary>
    public sealed partial class LoginPage : Page
    {
        private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(10);

        private readonly PlexClient _client = PlexClient.Instance;
        // Bumped whenever the pending sign-in is abandoned, which stops its polling loop.
        private int _attempt;
        /// <summary>Marks the navigation parameter naming the server to go back to; app launch passes other strings.</summary>
        public const string ReturnPrefix = "return:";
        /// <summary>While adding a server: the one to go back to on Cancel.</summary>
        private string _returnTo;

        public LoginPage()
        {
            InitializeComponent();
        }

        protected override async void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            _returnTo = e.Parameter is string p && p.StartsWith(ReturnPrefix) ? p.Substring(ReturnPrefix.Length) : null;
            if (_returnTo != null && !_client.SavedServers().Any(s => s.Space == _returnTo)) _returnTo = null;
            BtnBack.Visibility = _returnTo != null ? Visibility.Visible : Visibility.Collapsed;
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
            PanelJellyfin.Visibility = Visibility.Collapsed;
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

        private void Jellyfin_Click(object sender, RoutedEventArgs e)
        {
            _attempt++;
            PanelStart.Visibility = Visibility.Collapsed;
            PanelJellyfin.Visibility = Visibility.Visible;
            if (TbJfAddress.Text.Length == 0)
                TbJfAddress.Text = Windows.Storage.ApplicationData.Current.LocalSettings.Values["jellyfin_address"] as string ?? "";
            SetStatus("", false);
        }

        private async void JellyfinSignIn_Click(object sender, RoutedEventArgs e)
        {
            if (TbJfAddress.Text.Trim().Length == 0) { SetStatus("Enter the server's address", true); return; }
            Windows.Storage.ApplicationData.Current.LocalSettings.Values["jellyfin_address"] = TbJfAddress.Text.Trim();
            BtnJfSignIn.IsEnabled = false;
            PbBusy.IsActive = true;
            SetStatus("Signing in...", false);
            var result = await _client.SignInJellyfinAsync(TbJfAddress.Text, TbJfUser.Text, PbJfPassword.Password);
            PbBusy.IsActive = false;
            BtnJfSignIn.IsEnabled = true;
            if (result.Success)
            {
                PbJfPassword.Password = "";
                Frame.Navigate(typeof(MainPage));
                Frame.BackStack.Clear();
                return;
            }
            SetStatus(result.Error, true);
        }

        private async void Back_Click(object sender, RoutedEventArgs e)
        {
            _attempt++;
            if (_returnTo == null) return;
            await _client.SwitchToAsync(_returnTo);
            _returnTo = null;
            BtnBack.Visibility = Visibility.Collapsed;
            await ConnectAsync(saved: true);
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
            SetStatus(_client.IsJellyfin ? $"Connecting to {_client.ServerName}..." : "Finding your Plex Media Server...", false);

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
