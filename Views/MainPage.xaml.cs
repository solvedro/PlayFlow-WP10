using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PlxFlow.Models;
using PlxFlow.Services;
using PlxFlow.Services.Audio;
using Windows.Foundation;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;
using Windows.UI.Xaml.Media.Imaging;
using Windows.UI.Xaml.Navigation;

namespace PlxFlow.Views
{
    public sealed partial class MainPage : Page
    {
        private readonly PlexClient _client = PlexClient.Instance;
        private DispatcherTimer _ticker;
        private CancellationTokenSource _searchCts;
        private int _loadGeneration;

        private string _currentTab = "albums";
        private string _lastLibraryTab = "albums";
        private string _detailMode = ""; // album, playlist, artist
        private MediaListItem _detailTarget;

        private bool _isUserSeeking;
        private bool _suppressSliderEvents;
        private int _currentDurationSec;
        private int _currentElapsedSec;
        private string _currentRepeatMode = "off";
        private bool _currentShuffle;
        private string _lastArtUrl = "";
        private string _lastTrackTitle = "";
        private string _lastTrackUri = "";

        // Hi-res DAC output format (interop-unlocked phones only).
        private string _dacKey;
        private bool _dacChecked;
        private bool _dacCanControl;
        private string _dacPromptedTrack = "";
        private bool _dacDialogOpen;
        private DateTime _lastAppliedTrackResetUtc = DateTime.MinValue;
        private DateTime _lastWindowActivatedSyncUtc = DateTime.MinValue;

        private const int CoverFlowPoolCount = 9;
        private List<MediaListItem> _cfAlbums = new List<MediaListItem>();
        private CoverFlowSlot[] _cfPool;
        private double _cfScrollOffset;
        private double _cfTargetOffset;
        private int _cfSelectedIndex;
        private bool _cfAnimating;
        private bool _cfShowSearch;
        private bool _cfIsImmersive;
        // On a desktop PC cover flow is a manual toggle and never takes over the window; on a phone it
        // follows landscape orientation and goes full-screen, as before.
        private static readonly bool IsDesktop = Windows.System.Profile.AnalyticsInfo.VersionInfo.DeviceFamily == "Windows.Desktop";
        private bool _coverFlowOn;
        private double _cfFlipProgress;
        private double _cfFlipTarget;
        private bool _cfFlipAnimating;
        private MediaListItem _cfFlippedAlbum;
        private Storyboard _cfActiveFlipSb;

        private sealed class CoverFlowSlot
        {
            public Grid Root;
            public Border ArtBorder;
            public Image MainImg;
            public Image ReflectImg;
            public Border ReflectHost;
            public PlaneProjection Projection;
            public CompositeTransform Transform;
            public int BoundAlbumIndex = -1;
        }

        public MainPage()
        {
            this.InitializeComponent();
            AudioOutput.Changed += () => { var ignored = PlexClient.DispatchUiAsync(UpdateOutputBadge); };
            AudioOutput.Start();
            var allowed = Services.Audio.ExclusiveOutput.CheckAllowedAsync();
            WireSliderGestures();
            NpControlsStack.SizeChanged += (s, e) => LayoutNowPlaying();

            ApplyAccentColor();
        }

        private void WireSliderGestures()
        {
            SliderSeek.AddHandler(PointerPressedEvent, new PointerEventHandler((s, e) => { _isUserSeeking = true; }), true);
            SliderSeek.AddHandler(PointerReleasedEvent, new PointerEventHandler((s, e) => CommitSeek()), true);
            SliderSeek.AddHandler(PointerCaptureLostEvent, new PointerEventHandler((s, e) => CommitSeek()), true);

        }

        private void CommitSeek()
        {
            if (!_isUserSeeking) return;
            _isUserSeeking = false;
            int pos = (int)Math.Round(SliderSeek.Value);
            _currentElapsedSec = pos;
            PlexPlayer.Instance.Seek(pos);
        }

        private void SliderSeek_ValueChanged(object sender, Windows.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            if (_suppressSliderEvents) return;
            if (_isUserSeeking)
            {
                int pos = (int)Math.Round(e.NewValue);
                if (TvNpElapsed != null) TvNpElapsed.Text = FormatTime(pos);
                int rem = Math.Max(0, _currentDurationSec - pos);
                if (TvNpRemaining != null) TvNpRemaining.Text = "-" + FormatTime(rem);
            }
        }

        protected override async void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);

            _client.ConnectionStateChanged += Client_ConnectionStateChanged;
            DownloadStore.Instance.Changed += UpdateDownloadUi;
            _client.PlayerUpdated += Client_PlayerUpdated;
            App.AppResumed += App_AppResumed;
            Window.Current.Activated += CurrentWindow_Activated;

            try
            {
                var navMgr = SystemNavigationManager.GetForCurrentView();
                navMgr.BackRequested += OnBackRequested;
            }
            catch { }

            UpdateConnectionDot(_client.IsConnected);

            if (!_client.IsConnected && _client.IsLoggedIn)
                await _client.ConnectWithSavedSessionAsync();

            if (_client.ActivePlayer != null)
                UpdateNowPlayingUI(_client.ActivePlayer);
            _ = RestoreSessionAsync();

            SwitchTab("now_playing");
            _ = LoadTabAsync("albums", "");

            _ticker = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _ticker.Tick += Ticker_Tick;
            _ticker.Start();
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            base.OnNavigatedFrom(e);
            _ticker?.Stop();
            _client.ConnectionStateChanged -= Client_ConnectionStateChanged;
            DownloadStore.Instance.Changed -= UpdateDownloadUi;
            _client.PlayerUpdated -= Client_PlayerUpdated;
            App.AppResumed -= App_AppResumed;
            Window.Current.Activated -= CurrentWindow_Activated;
            try
            {
                SystemNavigationManager.GetForCurrentView().BackRequested -= OnBackRequested;
            }
            catch { }
        }

        private void App_AppResumed()
        {
            _ = _client.ConnectWithSavedSessionAsync();
            PlexPlayer.Instance.ResumeCast();
        }

        private void CurrentWindow_Activated(object sender, WindowActivatedEventArgs e)
        {
            if (e.WindowActivationState == CoreWindowActivationState.Deactivated) return;
            if ((DateTime.UtcNow - _lastWindowActivatedSyncUtc).TotalSeconds < 2.0) return;
            _lastWindowActivatedSyncUtc = DateTime.UtcNow;
            if (_client.ActivePlayer != null)
                UpdateNowPlayingUI(_client.ActivePlayer);
            _ = _client.ConnectWithSavedSessionAsync();
        }

        private void OnBackRequested(object sender, BackRequestedEventArgs e)
        {
            if (ShareQrScanner.Visibility == Visibility.Visible)
            {
                _ = ShareQrScanner.StopAsync();
                e.Handled = true;
                return;
            }
            if (SettingsQrScanner.Visibility == Visibility.Visible)
            {
                _ = SettingsQrScanner.StopAsync();
                e.Handled = true;
                return;
            }
            if (SettingsOverlay.Visibility == Visibility.Visible)
            {
                SettingsOverlay.Visibility = Visibility.Collapsed;
                e.Handled = true;
                return;
            }
            if (DetailOverlay.Visibility == Visibility.Visible)
            {
                DetailOverlay.Visibility = Visibility.Collapsed;
                UpdateLibraryPresentationMode();
                e.Handled = true;
                return;
            }
            if (_cfFlipProgress > 0.01 || _cfFlipTarget > 0.01)
            {
                CloseCoverFlowFlip();
                e.Handled = true;
                return;
            }
            if (_currentTab == "now_playing")
            {
                SwitchTab(_lastLibraryTab);
                e.Handled = true;
                return;
            }
            if (_cfShowSearch)
            {
                _cfShowSearch = false;
                UpdateLibraryPresentationMode();
                e.Handled = true;
                return;
            }
            if (_cfIsImmersive)
            {
                SwitchTab("now_playing");
                e.Handled = true;
            }
        }

        private void Ticker_Tick(object sender, object e)
        {
            var player = _client.ActivePlayer;
            if (player == null || !player.IsPlaying || _isUserSeeking) return;
            _client.SaveSession(10);

            if (_currentDurationSec <= 0 && player.Duration > 0)
            {
                _currentDurationSec = (int)player.Duration;
                SliderSeek.Maximum = _currentDurationSec;
                PbMini.Maximum = _currentDurationSec;
            }

            int actualElapsed = (int)player.ElapsedTime;

            if (actualElapsed >= 0)
                _currentElapsedSec = _currentDurationSec > 0 ? Math.Min(actualElapsed, _currentDurationSec) : actualElapsed;

            _suppressSliderEvents = true;
            if (_currentDurationSec <= 0 && _currentElapsedSec >= SliderSeek.Maximum)
            {
                int dynMax = Math.Max(300, _currentElapsedSec + 60);
                SliderSeek.Maximum = dynMax;
                PbMini.Maximum = dynMax;
            }
            SliderSeek.Value = Math.Min(_currentElapsedSec, SliderSeek.Maximum);
            PbMini.Value = Math.Min(_currentElapsedSec, PbMini.Maximum);
            _suppressSliderEvents = false;

            TvNpElapsed.Text = FormatTime(_currentElapsedSec);
            TvNpRemaining.Text = _currentDurationSec > 0
                ? "-" + FormatTime(Math.Max(0, _currentDurationSec - _currentElapsedSec))
                : "--:--";
        }

        private void Client_ConnectionStateChanged(bool connected, string err)
        {
            UpdateConnectionDot(connected);
            UpdateDownloadUi();
        }

        /// <summary>The detail page's download button and the totals in settings.</summary>
        private void UpdateDownloadUi()
        {
            var store = DownloadStore.Instance;
            bool canSave = _detailTarget != null && (_detailTarget.Kind == "album" || _detailTarget.Kind == "playlist");
            string status = canSave ? store.Status(_detailTarget.Id) : null;
            BtnDetailDownload.Visibility = canSave ? Visibility.Visible : Visibility.Collapsed;
            BtnDetailShare.Visibility = _detailTarget != null && LocalPlaylists.IsLocal(_detailTarget.Id) ? Visibility.Visible : Visibility.Collapsed;
            BtnDetailDownload.Content = status ?? "Download";
            BtnDetailDownload.Foreground = status == "Saved" ? (Brush)Application.Current.Resources["AccentBrush"] : new SolidColorBrush(Color.FromArgb(255, 242, 242, 242));
            BtnDetailDownload.IsEnabled = status != null || _client.IsConnected;

            foreach (var list in new[] { LvMedia, LvDetailItems })
                if (list.ItemsSource is List<MediaListItem> rows)
                    foreach (var row in rows.Where(r => r.Kind == "track" || r.Kind == "queue"))
                        row.DownloadState = store.TrackState(row.Id);

            int count = store.TrackCount;
            TvSettingsDownloads.Text = count == 0
                ? "Nothing saved on this phone"
                : $"{count} {(count == 1 ? "track" : "tracks")} · {store.TotalBytes / 1048576:0} MB";
            BtnRemoveDownloads.Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        private async void DetailDownload_Click(object sender, RoutedEventArgs e)
        {
            var target = _detailTarget;
            if (target == null) return;
            if (DownloadStore.Instance.Status(target.Id) == null)
            {
                BtnDetailDownload.IsEnabled = false;
                await _client.DownloadAsync(target);
                UpdateDownloadUi();
            }
            else if (await ConfirmAsync($"Remove \"{target.Title}\" from this phone?", "Remove"))
            {
                await DownloadStore.Instance.RemoveAsync(target.Id);
            }
        }

        /// <summary>The download button on a song's row: saves the song, or removes it again.</summary>
        private void RowQueue_Click(object sender, RoutedEventArgs e)
        {
            var button = (Button)sender;
            if (!(button.DataContext is MediaListItem item)) return;
            var menu = new MenuFlyout();
            var queue = new MenuFlyoutItem { Text = "Add to queue" };
            queue.Click += (s, a) => Enqueue(button, item, false);
            var next = new MenuFlyoutItem { Text = "Play next" };
            next.Click += (s, a) => Enqueue(button, item, true);
            var playlist = new MenuFlyoutItem { Text = "Add to local playlist" };
            playlist.Click += async (s, a) => await AddToLocalPlaylistAsync(item);
            menu.Items.Add(queue);
            menu.Items.Add(next);
            menu.Items.Add(playlist);
            menu.ShowAt(button);
        }

        private async void Enqueue(Button button, MediaListItem item, bool next)
        {
            if (!(button.Content is FontIcon icon)) return;
            button.IsEnabled = false;
            int added = await _client.EnqueueAsync(item.Uri, next);
            // A tick for a moment confirms it; nothing changes when the item could not be loaded.
            if (added > 0)
            {
                icon.Glyph = "";
                await Task.Delay(1200);
                icon.Glyph = "";
            }
            button.IsEnabled = true;
        }

        private async Task AddToLocalPlaylistAsync(MediaListItem item)
        {
            string id = await PickLocalPlaylistAsync();
            if (id == null) return;
            string name = LocalPlaylists.Instance.Name(id);
            int added = await _client.AddToLocalPlaylistAsync(id, item.Uri);
            ShowNotice(added == 0 ? $"Already in \u201C{name}\u201D" : added == 1 ? $"Added to \u201C{name}\u201D" : $"Added {added} songs to \u201C{name}\u201D");
            if (_currentTab == "playlists" && DetailOverlay.Visibility != Visibility.Visible)
                _ = LoadTabAsync("playlists", TbSearch.Text?.Trim() ?? "");
            if (_detailTarget != null && _detailTarget.Id == id && DetailOverlay.Visibility == Visibility.Visible)
                await OpenDetailOverlayAsync(_detailTarget);
        }

        /// <summary>Asks which local playlist to add to, or for a new one's name; null when cancelled.</summary>
        private async Task<string> PickLocalPlaylistAsync()
        {
            var names = LocalPlaylists.Instance.Names();
            string chosen = null;
            var list = new ListView { SelectionMode = ListViewSelectionMode.None, IsItemClickEnabled = true, MaxHeight = 360 };
            list.Items.Add(new TextBlock { Text = "New playlist\u2026", FontSize = 15, Foreground = (Brush)Application.Current.Resources["AccentBrush"], Tag = "", Margin = new Thickness(0, 8, 0, 8) });
            foreach (var pair in names)
                list.Items.Add(new TextBlock { Text = pair.Value, FontSize = 15, Foreground = new SolidColorBrush(Color.FromArgb(255, 242, 242, 242)), Tag = pair.Key, Margin = new Thickness(0, 8, 0, 8), TextTrimming = TextTrimming.CharacterEllipsis });
            var dialog = new ContentDialog { Title = "Add to local playlist", Content = list, SecondaryButtonText = "Cancel" };
            list.ItemClick += (s, a) => { chosen = (string)((TextBlock)a.ClickedItem).Tag; dialog.Hide(); };
            await dialog.ShowAsync();
            if (chosen == null || chosen.Length > 0) return chosen;

            var box = new TextBox { PlaceholderText = "Name" };
            var ask = new ContentDialog { Title = "New playlist", Content = box, PrimaryButtonText = "Create", SecondaryButtonText = "Cancel", IsPrimaryButtonEnabled = false };
            box.TextChanged += (s, a) => ask.IsPrimaryButtonEnabled = box.Text.Trim().Length > 0;
            box.KeyDown += (s, a) => { if (a.Key == Windows.System.VirtualKey.Enter && box.Text.Trim().Length > 0) { chosen = box.Text.Trim(); ask.Hide(); } };
            ask.Opened += (s, a) => box.Focus(FocusState.Programmatic);
            if (await ask.ShowAsync() == ContentDialogResult.Primary) chosen = box.Text.Trim();
            return string.IsNullOrEmpty(chosen) ? null : LocalPlaylists.Instance.Create(chosen);
        }

        // ------------------------------------------------------------ Casting

        private bool _castVolumeFromCode;

        private void UpdateCastUI(Player player)
        {
            var playerSvc = PlexPlayer.Instance;
            _castText = player.CastText ?? "";
            bool casting = playerSvc.IsCasting;
            TvCastBadge.Text = _castText;
            TvCastBadge.Visibility = _castText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            TvCastButton.Text = casting ? "Stop casting" : "Cast";
            // Album theme: the round cast button starts casting; the row with stop and volume shows while casting.
            CastRow.Visibility = App.AlbumTheme && !casting ? Visibility.Collapsed : Visibility.Visible;
            IconNpCast.Foreground = new SolidColorBrush(casting ? App.Accent : Color.FromArgb(255, 0xF2, 0xF2, 0xF2));
            double volume = playerSvc.CastVolume;
            BtnCastVolume.Visibility = casting && volume >= 0 ? Visibility.Visible : Visibility.Collapsed;
            if (volume >= 0) TvCastVolume.Text = $"{Math.Round(volume * 100)}%";
            if (!casting || volume < 0) SliderCastVolume.Visibility = Visibility.Collapsed;
            if (casting && volume >= 0 && Math.Abs(SliderCastVolume.Value - volume * 100) >= 1 && !_castVolumeDragging)
            {
                _castVolumeFromCode = true;
                SliderCastVolume.Value = Math.Round(volume * 100);
                _castVolumeFromCode = false;
            }
        }

        private bool _castVolumeDragging;
        private int _castVolumeGeneration;

        private void CastVolume_Click(object sender, RoutedEventArgs e)
        {
            bool show = SliderCastVolume.Visibility != Visibility.Visible;
            SliderCastVolume.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (show) HideCastVolumeLater();
        }

        private int _castVolumeShown;

        /// <summary>The slider folds away again after a few seconds without being touched.</summary>
        private async void HideCastVolumeLater()
        {
            int shown = ++_castVolumeShown;
            await Task.Delay(5000);
            if (shown == _castVolumeShown && !_castVolumeDragging) SliderCastVolume.Visibility = Visibility.Collapsed;
            else if (shown == _castVolumeShown) HideCastVolumeLater();
        }

        private async void SliderCastVolume_ValueChanged(object sender, Windows.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            if (_castVolumeFromCode) return;
            // Coalesce a drag into one change every 150 ms.
            _castVolumeDragging = true;
            int gen = ++_castVolumeGeneration;
            await Task.Delay(150);
            if (gen != _castVolumeGeneration) return;
            PlexPlayer.Instance.SetCastVolume(SliderCastVolume.Value / 100.0);
            TvCastVolume.Text = $"{Math.Round(SliderCastVolume.Value)}%";
            await Task.Delay(1500);
            if (gen == _castVolumeGeneration) _castVolumeDragging = false;
        }

        private async void Cast_Click(object sender, RoutedEventArgs e)
        {
            var playerSvc = PlexPlayer.Instance;
            if (playerSvc.IsCasting)
            {
                try { await playerSvc.StopCastingAsync(); }
                catch (Exception ex) { ShowNotice("Stopped casting, but the phone could not take over: " + ex.Message); }
                UpdateNowPlayingUI(PlexPlayer.Instance.Snapshot());
                return;
            }
            var list = new ListView { SelectionMode = ListViewSelectionMode.None, IsItemClickEnabled = true, MaxHeight = 360 };
            var status = new TextBlock { Text = "Looking for Chromecast and AirPlay devices on this Wi-Fi\u2026", FontSize = 13, Foreground = new SolidColorBrush(Color.FromArgb(255, 160, 160, 160)), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
            var panel = new StackPanel();
            panel.Children.Add(status);
            panel.Children.Add(list);
            var dialog = new ContentDialog { Title = "Play on", Content = panel, SecondaryButtonText = "Cancel" };
            object chosen = null;
            list.ItemClick += (s, a) => { chosen = ((FrameworkElement)a.ClickedItem).Tag; dialog.Hide(); };

            void AddRow(object device, string name, string detail, bool usable)
            {
                var row = new StackPanel { Tag = device, Margin = new Thickness(0, 8, 0, 8), Opacity = usable ? 1 : 0.5 };
                row.Children.Add(new TextBlock { Text = name, FontSize = 15, Foreground = new SolidColorBrush(Color.FromArgb(255, 242, 242, 242)), TextTrimming = TextTrimming.CharacterEllipsis });
                row.Children.Add(new TextBlock { Text = detail, FontSize = 12, Foreground = new SolidColorBrush(Color.FromArgb(255, 110, 110, 110)), TextTrimming = TextTrimming.CharacterEllipsis });
                list.Items.Add(row);
            }

            dialog.Opened += async (s, a) =>
            {
                var castSearch = Services.Cast.CastDiscovery.FindAsync(4000);
                var airPlaySearch = Services.AirPlay.AirPlayDiscovery.FindAsync(4000);
                List<Services.Cast.CastDevice> casts = null;
                List<Services.AirPlay.AirPlayDevice> airPlays = null;
                string error = null;
                try { casts = await castSearch; } catch (Exception ex) { error = ex.Message; }
                try { airPlays = await airPlaySearch; } catch (Exception ex) { error = error ?? ex.Message; }
                foreach (var device in casts ?? new List<Services.Cast.CastDevice>())
                    AddRow(device, device.Name, "Chromecast" + (device.Model.Length > 0 ? " \u00B7 " + device.Model : ""), true);
                foreach (var device in airPlays ?? new List<Services.AirPlay.AirPlayDevice>())
                    AddRow(device, device.Name, "AirPlay" + (device.Problem.Length > 0 ? " \u00B7 " + device.Problem
                                                             : device.Model.Length > 0 ? " \u00B7 " + device.Model : ""), device.Problem.Length == 0);
                status.Text = list.Items.Count > 0 ? "Pick a device"
                    : error != null ? "Could not search the network: " + error
                    : "Nothing found. The TV or speaker must be on and on the same Wi-Fi as this phone.";
            };
            await dialog.ShowAsync();

            string failed;
            if (chosen is Services.Cast.CastDevice cast)
            {
                string problem = _client.CastProblem();
                if (problem != null) { ShowNotice(problem); return; }
                ShowNotice("Connecting to " + cast.Name + "\u2026");
                failed = await playerSvc.CastToAsync(cast);
            }
            else if (chosen is Services.AirPlay.AirPlayDevice airPlay)
            {
                if (airPlay.Problem.Length > 0) { ShowNotice(airPlay.Name + " " + airPlay.Problem); return; }
                ShowNotice("Connecting to " + airPlay.Name + "\u2026");
                failed = await playerSvc.AirPlayToAsync(airPlay);
            }
            else return;
            if (failed != null) ShowNotice(failed);
            UpdateNowPlayingUI(PlexPlayer.Instance.Snapshot());
        }

        private int _noticeGeneration;

        private async void ShowNotice(string text)
        {
            int gen = ++_noticeGeneration;
            TvNotice.Text = text;
            NoticeBar.Visibility = Visibility.Visible;
            await Task.Delay(2200);
            if (gen == _noticeGeneration) NoticeBar.Visibility = Visibility.Collapsed;
        }

        /// <summary>Long press (or right click) on a library row: deletes a local playlist.</summary>
        private async void Row_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            if (!((sender as FrameworkElement)?.DataContext is MediaListItem item) || item.Kind != "playlist" || !LocalPlaylists.IsLocal(item.Id)) return;
            e.Handled = true;
            bool saved = DownloadStore.Instance.Status(item.Id) != null;
            string question = $"Delete the playlist \u201C{item.Title}\u201D?" + (saved ? " Its downloads go too, unless something else saved uses them." : " The songs stay in the library.");
            if (!await ConfirmAsync(question, "Delete")) return;
            if (saved) await DownloadStore.Instance.RemoveAsync(item.Id);
            LocalPlaylists.Instance.Delete(item.Id);
            if (_currentTab == "playlists") _ = LoadTabAsync("playlists", TbSearch.Text?.Trim() ?? "");
        }

        /// <summary>Long press (or right click) on a song in an open local playlist: takes it out.</summary>
        private async void DetailRow_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            var playlist = _detailTarget;
            if (playlist == null || !LocalPlaylists.IsLocal(playlist.Id) || !((sender as FrameworkElement)?.DataContext is MediaListItem song)) return;
            e.Handled = true;
            if (!await ConfirmAsync($"Remove \u201C{song.Title}\u201D from \u201C{playlist.Title}\u201D?", "Remove")) return;
            LocalPlaylists.Instance.RemoveTrack(playlist.Id, song.Id);
            _client.KeepLocalPlaylist(playlist.Id);
            await OpenDetailOverlayAsync(playlist);
            if (_currentTab == "playlists") _ = LoadTabAsync("playlists", TbSearch.Text?.Trim() ?? "");
        }

        // ---- Hi-res check ----

        private const string HiresCheckSetting = "hires_check";
        private static bool HiresCheckOn
        {
            get => ApplicationData.Current.LocalSettings.Values[HiresCheckSetting] is bool on && on;
            set => ApplicationData.Current.LocalSettings.Values[HiresCheckSetting] = value;
        }

        // ---- Parametric EQ ----

        private bool _showingEq;

        /// <summary>The EQ switch, the saved profiles (tap to select, QR to share, ✕ to remove) and the note.</summary>
        private void ShowEq()
        {
            _showingEq = true;
            var names = Eq.Names;
            ToggleEq.IsOn = Eq.Enabled && names.Count > 0;
            _showingEq = false;

            PanelEqProfiles.Children.Clear();
            string selected = Eq.Selected;
            var accent = (Brush)Application.Current.Resources["AccentBrush"];
            foreach (var name in names)
            {
                var profile = Eq.Profile(name);
                bool isSelected = name == selected;
                var row = new Grid { Margin = new Thickness(0, 0, 0, 4), Background = new SolidColorBrush(Color.FromArgb(255, 0x16, 0x16, 0x16)) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var bar = new Border { Background = isSelected ? accent : new SolidColorBrush(Colors.Transparent) };
                var text = new StackPanel { Margin = new Thickness(12, 8, 8, 8) };
                text.Children.Add(new TextBlock { Text = name, FontSize = 15, Foreground = isSelected ? accent : new SolidColorBrush(Color.FromArgb(255, 242, 242, 242)), TextTrimming = TextTrimming.CharacterEllipsis });
                text.Children.Add(new TextBlock { Text = profile.Summary, FontSize = 12, Foreground = new SolidColorBrush(Color.FromArgb(255, 110, 110, 110)) });
                var pick = new Button { Content = text, Background = new SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(0), Padding = new Thickness(0),
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
                pick.Click += (s, e) => { Eq.Selected = name; if (!Eq.Enabled) Eq.Enabled = true; ShowEq(); RefreshEqLabel(); };
                var share = EqRowButton("");
                share.Click += async (s, e) => await ShowQrAsync(name, Share.EqText(profile),
                    "On the other device, open Settings → Parametric EQ → Scan QR code.", "This profile has too many filters for one QR code.");
                var remove = EqRowButton("");
                remove.Click += async (s, e) =>
                {
                    var ask = new ContentDialog { Title = "Remove “" + name + "”?", PrimaryButtonText = "Remove", SecondaryButtonText = "Cancel" };
                    if (await ask.ShowAsync() != ContentDialogResult.Primary) return;
                    Eq.Remove(name);
                    ShowEq();
                    RefreshEqLabel();
                };
                Grid.SetColumn(pick, 1); Grid.SetColumn(share, 2); Grid.SetColumn(remove, 3);
                row.Children.Add(bar); row.Children.Add(pick); row.Children.Add(share); row.Children.Add(remove);
                PanelEqProfiles.Children.Add(row);
            }

            TvEqNote.Text = (names.Count == 0 ? "No profile yet. " : "") +
                "Import a ParametricEQ.txt from autoeq.app to correct your headphones. Applies to FLAC playback, " +
                "including exclusive output; other formats play without EQ. Turning it on applies from the next " +
                "album or song you start; switching profiles or turning it off is heard at once. While the EQ is on " +
                "the output is not bit-perfect.";
        }

        private static Button EqRowButton(string glyph) => new Button
        {
            Content = new FontIcon { Glyph = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 16, Foreground = new SolidColorBrush(Color.FromArgb(255, 160, 160, 160)) },
            Background = new SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(0), Width = 44, VerticalAlignment = VerticalAlignment.Stretch
        };

        /// <summary>The output line under the track names says which profile is applied.</summary>
        private void RefreshEqLabel()
        {
            if (_client.ActivePlayer != null) UpdateNowPlayingUI(_client.ActivePlayer);
        }

        private async void ToggleEq_Toggled(object sender, RoutedEventArgs e)
        {
            if (_showingEq) return;
            if (ToggleEq.IsOn && Eq.Names.Count == 0)
            {
                _showingEq = true; ToggleEq.IsOn = false; _showingEq = false;
                await ImportEqFileAsync();
                return;
            }
            Eq.Enabled = ToggleEq.IsOn;
            if (ToggleEq.IsOn && Eq.Selected == null && Eq.Names.Count > 0) Eq.Selected = Eq.Names[0];
            ShowEq();
            RefreshEqLabel();
        }

        private async void ImportEq_Click(object sender, RoutedEventArgs e) => await ImportEqFileAsync();

        private async Task ImportEqFileAsync()
        {
            try
            {
                var picker = new FileOpenPicker();
                picker.FileTypeFilter.Add(".txt");
                picker.FileTypeFilter.Add("*");
                var file = await picker.PickSingleFileAsync();
                if (file == null) return;
                string name = System.Text.RegularExpressions.Regex.Replace(file.DisplayName, @"(?i)\s*ParametricEQ$", "").Trim();
                if (name.Length == 0) name = "Custom";
                var props = await file.GetBasicPropertiesAsync();
                string content = props.Size > 65536 ? "" : await FileIO.ReadTextAsync(file);
                if (!Eq.Import(name, content)) { TvEqNote.Text = "That file is not an AutoEq parametric profile (ParametricEQ.txt)"; return; }
                ShowEq();
                RefreshEqLabel();
            }
            catch { TvEqNote.Text = "The file could not be read"; }
        }

        private async void PasteEq_Click(object sender, RoutedEventArgs e)
        {
            var box = new StackPanel();
            var name = new TextBox { PlaceholderText = "Headphones, e.g. KZ ZS10 Pro", Margin = new Thickness(0, 0, 0, 8) };
            var body = new TextBox
            {
                PlaceholderText = "Preamp: -6.3 dB\nFilter 1: ON LSC Fc 105 Hz Gain 5.9 dB Q 0.70\n…",
                AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 160, FontSize = 12,
                FontFamily = new FontFamily("Consolas"), IsSpellCheckEnabled = false
            };
            var error = new TextBlock { FontSize = 12, Foreground = new SolidColorBrush(Color.FromArgb(255, 110, 110, 110)), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
            box.Children.Add(name); box.Children.Add(body); box.Children.Add(error);
            var dialog = new ContentDialog { Title = "AutoEq profile", Content = box, PrimaryButtonText = "Save", SecondaryButtonText = "Cancel" };
            dialog.PrimaryButtonClick += (d, args) =>
            {
                string n = name.Text.Trim();
                if (!Eq.Import(n.Length > 0 ? n : "Custom", body.Text ?? ""))
                {
                    error.Text = "No filters found. Paste the ParametricEQ text from AutoEq";
                    args.Cancel = true;
                }
            };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary) { ShowEq(); RefreshEqLabel(); }
        }

        private async void ScanEq_Click(object sender, RoutedEventArgs e) => await StartShareScanAsync();

        // ---- Sharing by QR code ----

        private async void DetailShare_Click(object sender, RoutedEventArgs e)
        {
            var target = _detailTarget;
            if (target == null || !LocalPlaylists.IsLocal(target.Id)) return;
            string text = _client.ShareLocalPlaylist(target.Id);
            if (Share.ParsePlaylist(text) == null)
            {
                await new ContentDialog { Title = target.Title, Content = "The playlist is empty, so there is nothing to share.", CloseButtonText = "OK" }.ShowAsync();
                return;
            }
            await ShowQrAsync(target.Title, text, "On the other device, open Lists → Scan a shared playlist. It must use the same server.",
                "“" + target.Title + "” has too many songs for one QR code (about 350 fit). Split it into smaller playlists to share it.");
        }

        /// <summary>Shows <paramref name="text"/> as a QR code, or <paramref name="tooLong"/> when it does not fit in one.</summary>
        private async Task ShowQrAsync(string title, string text, string howToScan, string tooLong)
        {
            var matrix = Share.Qr(text);
            if (matrix == null)
            {
                await new ContentDialog { Title = title, Content = tooLong, CloseButtonText = "OK" }.ShowAsync();
                return;
            }
            // Drawn at a whole number of pixels per module so the squares stay sharp.
            int scale = Math.Max(2, 720 / matrix.Width);
            int w = matrix.Width * scale, h = matrix.Height * scale;
            var pixels = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    byte v = matrix[x / scale, y / scale] ? (byte)0 : (byte)255;
                    int i = (y * w + x) * 4;
                    pixels[i] = pixels[i + 1] = pixels[i + 2] = v;
                    pixels[i + 3] = 255;
                }
            var bitmap = new WriteableBitmap(w, h);
            using (var stream = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsStream(bitmap.PixelBuffer))
                stream.Write(pixels, 0, pixels.Length);
            bitmap.Invalidate();

            var content = new StackPanel();
            content.Children.Add(new Image { Source = bitmap, Stretch = Stretch.Uniform, MaxWidth = 320, MaxHeight = 320, HorizontalAlignment = HorizontalAlignment.Center });
            content.Children.Add(new TextBlock { Text = howToScan, FontSize = 13, Foreground = new SolidColorBrush(Color.FromArgb(255, 160, 160, 160)), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) });
            await new ContentDialog { Title = title, Content = content, CloseButtonText = "Done" }.ShowAsync();
        }

        /// <summary>Reads a playlist or EQ profile shared from another PlayFlow (Windows or Android).</summary>
        private async Task StartShareScanAsync()
        {
            ShareQrScanner.LookFor("Scan a PlayFlow QR code",
                text => Share.ParsePlaylist(text) != null || Share.ParseEq(text, out _, out _),
                "That QR code is not a PlayFlow playlist or EQ profile");
            await ShareQrScanner.StartAsync();
        }

        private async void ShareQrScanner_Scanned(string text)
        {
            if (Share.ParseEq(text, out string eqName, out string eqText))
            {
                Eq.Import(eqName, eqText);
                if (SettingsOverlay.Visibility == Visibility.Visible) ShowEq();
                RefreshEqLabel();
                ShowNotice("EQ profile “" + eqName + "” added and selected");
                return;
            }
            var shared = Share.ParsePlaylist(text);
            if (shared == null) return;
            int found;
            try { found = await _client.ImportSharedPlaylistAsync(shared); }
            catch { found = -2; }
            string message =
                found == -1 ? "This playlist comes from another server. Switch to that server to open it." :
                found == -2 ? "The server could not be reached. Try again when it is." :
                found == 0 ? "None of its songs are on this server." :
                found < shared.Keys.Count ? $"Added “{shared.Name}” with {found} of {shared.Keys.Count} songs. The rest are not on this server." :
                $"Added “{shared.Name}” with {found} {(found == 1 ? "song" : "songs")}.";
            await new ContentDialog { Title = "Shared playlist", Content = message, CloseButtonText = "OK" }.ShowAsync();
            if (found > 0 && _currentTab == "playlists") _ = LoadTabAsync("playlists", TbSearch.Text?.Trim() ?? "");
        }

        private void ToggleHiresCheck_Toggled(object sender, RoutedEventArgs e)
        {
            HiresCheckOn = ToggleHiresCheck.IsOn;
            UpdateHiresButton();
        }

        private void UpdateHiresButton()
        {
            // In the album theme the check sits in the "more" menu instead.
            BtnHiresCheck.Visibility = HiresCheckOn && !App.AlbumTheme && PlexPlayer.Instance.CurrentTrack != null ? Visibility.Visible : Visibility.Collapsed;
        }

        private async void HiresCheck_Click(object sender, RoutedEventArgs e)
        {
            var track = PlexPlayer.Instance.CurrentTrack;
            if (track == null) return;
            BtnHiresCheck.IsEnabled = false;
            TvHiresCheck.Text = "Checking\u2026";
            string report;
            try { report = await Services.Audio.HiresCheck.CheckAsync(track.RatingKey); }
            finally { BtnHiresCheck.IsEnabled = true; TvHiresCheck.Text = "Check hi-res"; }
            var text = new TextBlock { Text = report, TextWrapping = TextWrapping.Wrap, FontSize = 13, IsTextSelectionEnabled = true };
            var dialog = new ContentDialog
            {
                Title = track.Title,
                Content = new ScrollViewer { Content = text, MaxHeight = 420, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
                PrimaryButtonText = "Close"
            };
            await dialog.ShowAsync();
        }

        private async void RowDownload_Click(object sender, RoutedEventArgs e)
        {
            if (!((sender as FrameworkElement)?.DataContext is MediaListItem item)) return;
            var store = DownloadStore.Instance;
            if (store.TrackState(item.Id).Length > 0)
            {
                await store.RemoveTrackAsync(item.Id);
            }
            else
            {
                item.DownloadState = "pending";
                if (!await _client.DownloadTrackAsync(item)) item.DownloadState = "";
            }
        }

        private async void RemoveDownloads_Click(object sender, RoutedEventArgs e)
        {
            if (await ConfirmAsync("Remove all downloaded music from this phone?", "Remove all"))
                await DownloadStore.Instance.RemoveAllAsync();
        }

        private static async Task<bool> ConfirmAsync(string question, string action)
        {
            var dialog = new ContentDialog { Title = question, PrimaryButtonText = action, SecondaryButtonText = "Cancel" };
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }

        /// <summary>Reopens on the song and position last played on this server, paused.</summary>
        private async Task RestoreSessionAsync()
        {
            if (await _client.RestoreSessionAsync()) UpdateNowPlayingUI(_client.ActivePlayer);
        }

        private void Client_PlayerUpdated(Player player)
        {
            UpdateNowPlayingUI(player);
            if (_currentTab == "queue" && LvMedia.ItemsSource is IList<MediaListItem> queue)
            {
                int current = PlexPlayer.Instance.CurrentIndex;
                for (int i = 0; i < queue.Count; i++) queue[i].IsCurrent = i == current;
            }
        }

        private void UpdateConnectionDot(bool connected)
        {
            StatusDot.Fill = new SolidColorBrush(connected
                ? Color.FromArgb(255, 76, 195, 138)
                : Color.FromArgb(255, 229, 72, 77));
        }

        private bool _showOutput;
        private string _exclusiveFormat = "";
        private string _castText = "";
        private string _exclusiveNote = "";
        private string _eqName = "";

        /// <summary>The line under the track details: the output device and its format, when this phone is playing.</summary>
        private void UpdateOutputBadge()
        {
            if (_exclusiveFormat.StartsWith("AirPlay", StringComparison.Ordinal))
            {
                // What the receiver gets, and from what when it was converted here.
                TvOutputBadge.Text = _exclusiveFormat + EqSuffix;
                return;
            }
            if (_castText.Length > 0)
            {
                // Casting: the TV plays the file itself; the phone shows nothing about its own output.
                TvOutputBadge.Text = "";
                return;
            }
            if (_exclusiveFormat.StartsWith("LDAC", StringComparison.Ordinal))
            {
                // LDAC skips the sound device: show what the headphones get (rate and bitrate once the
                // engine reports them), or until then what is sent to it.
                TvOutputBadge.Text = (_exclusiveFormat.Contains("kbps") ? _exclusiveFormat
                    : "LDAC \u00B7 sending " + _exclusiveFormat.Substring(_exclusiveFormat.IndexOf('\u00B7') + 2)) + EqSuffix;
                return;
            }
            if (_exclusiveFormat.Length > 0)
            {
                // The device's name, then what is really being sent to it instead of the mixer's format.
                string device = AudioOutput.Text;
                int cut = device.IndexOf(" \u00B7 ", StringComparison.Ordinal);
                TvOutputBadge.Text = (cut > 0 ? device.Substring(0, cut) : device) + " \u00B7 " + _exclusiveFormat + " \u00B7 exclusive" + EqSuffix;
                return;
            }
            TvOutputBadge.Text = !_showOutput ? "" : (_exclusiveNote.Length > 0 ? AudioOutput.Text + " · not exclusive: " + _exclusiveNote : AudioOutput.Text) + EqSuffix;
        }

        private string EqSuffix => _eqName.Length > 0 ? " · EQ " + _eqName : "";

        private void UpdateNowPlayingUI(Player player)
        {
            UpdateCastUI(player);
            if (player == null) return;

            bool hasTrack = !string.IsNullOrEmpty(player.Title);
            _lastTrackTitle = player.Title;
            _lastTrackUri = player.Uri;
            _currentDurationSec = (int)Math.Max(0, player.Duration);
            _currentElapsedSec = (int)Math.Max(0, player.ElapsedTime);
            if (_currentDurationSec > 0 && _currentElapsedSec > _currentDurationSec)
                _currentElapsedSec = _currentDurationSec;

            _currentRepeatMode = player.RepeatMode ?? "off";
            _currentShuffle = player.ShuffleEnabled;

            TvHeaderSpeaker.Text = _client.ServerName;
            TvHeaderState.Text = player.IsPlaying ? "Playing" : (hasTrack ? "Paused" : "Idle");

            TvNpTitle.Text = hasTrack ? player.Title : "Nothing playing";
            TvNpArtist.Text = player.Artist ?? "";
            TvNpAlbum.Text = player.Album ?? "";
            TvNpFrom.Text = player.Album ?? "";
            _showOutput = hasTrack;
            _exclusiveFormat = hasTrack ? player.ExclusiveFormat : "";
            _exclusiveNote = hasTrack ? player.ExclusiveNote : "";
            _eqName = hasTrack ? player.EqName : "";
            UpdateOutputBadge();
            UpdateHiresButton();
            TvNpFormat.Text = hasTrack ? player.Format ?? "" : "";
            TvCodecBadge.Text = hasTrack && !string.IsNullOrEmpty(player.Format) ? player.Format + (player.Downloaded ? " · on this phone" : player.Converted ? " · converted to FLAC" : " · original file") : "";
            if (hasTrack) MaybePromptDacFormat();

            IconPlayPause.Glyph = player.IsPlaying ? "\uE769" : "\uE768";
            IconMiniPlayPause.Glyph = player.IsPlaying ? "\uE769" : "\uE768";
            if (IconCfPlayPause != null) IconCfPlayPause.Glyph = player.IsPlaying ? "\uE769" : "\uE768";

            TvMiniTitle.Text = TvNpTitle.Text;
            TvMiniArtist.Text = TvNpArtist.Text;

            _suppressSliderEvents = true;
            int sliderMax = Math.Max(1, _currentDurationSec);
            SliderSeek.Maximum = sliderMax;
            PbMini.Maximum = sliderMax;
            if (!_isUserSeeking)
            {
                SliderSeek.Value = Math.Min(_currentElapsedSec, SliderSeek.Maximum);
                PbMini.Value = Math.Min(_currentElapsedSec, PbMini.Maximum);
                TvNpElapsed.Text = FormatTime(_currentElapsedSec);
                TvNpRemaining.Text = _currentDurationSec > 0
                    ? "-" + FormatTime(Math.Max(0, _currentDurationSec - _currentElapsedSec))
                    : "--:--";
            }
            _suppressSliderEvents = false;

            ApplyShuffleRepeatColors();

            string art = player.ImageUrl ?? "";
            if (art == _lastArtUrl) return;
            _lastArtUrl = art;
            BitmapImage bmp = null;
            if (art.Length > 0)
            {
                try { bmp = new BitmapImage(new Uri(art)); }
                catch { }
            }
            ImgNowPlayingArt.Source = bmp;
            ImgMiniArt.Source = bmp;
            _ = UpdateAlbumTintAsync(art);
        }

        private void ApplyAccentColor()
        {
            UpdateNavHighlights();
            ApplyShuffleRepeatColors();
            ApplyNowPlayingTheme();
        }

        // ---- Album theme: now playing on the cover's colour, white text and controls ----

        private Color _albumTint = Color.FromArgb(255, 40, 40, 40);
        private string _tintFor;

        private async Task UpdateAlbumTintAsync(string art)
        {
            _tintFor = art;
            var tint = await ArtworkTint.FromUrlAsync(art);
            if (_tintFor != art) return;            // the track changed meanwhile
            _albumTint = tint ?? Color.FromArgb(255, 40, 40, 40);
            ApplyNowPlayingTheme();
        }

        private void ApplyNowPlayingTheme()
        {
            bool album = App.AlbumTheme;
            Brush Hex(byte a, byte r, byte g, byte b) => new SolidColorBrush(Color.FromArgb(a, r, g, b));
            var secondary = album ? Hex(0xB3, 255, 255, 255) : Hex(255, 0xA0, 0xA0, 0xA0);
            var muted = album ? Hex(0x80, 255, 255, 255) : Hex(255, 0x6E, 0x6E, 0x6E);
            var surface = album ? Hex(0x1F, 255, 255, 255) : Hex(255, 0x1F, 0x1F, 0x1F);

            NowPlayingView.Background = album ? new SolidColorBrush(_albumTint) : null;

            // On now playing the whole screen takes the colour, header and tab bar included.
            bool tinted = album && NowPlayingView.Visibility == Visibility.Visible;
            var bar = tinted ? new SolidColorBrush(_albumTint) : (Brush)Hex(255, 0x11, 0x11, 0x11);
            TopHeaderBar.Background = bar;
            BottomNavBar.Background = bar;
            var line = tinted ? new Thickness(0) : new Thickness(0, 0, 0, 1);
            TopHeaderBar.BorderThickness = line;
            BottomNavBar.BorderThickness = tinted ? new Thickness(0) : new Thickness(0, 1, 0, 0);
            ApplyLibraryTheme(album, tinted);
            TvNpArtist.Foreground = secondary;
            TvNpAlbum.Foreground = muted;
            TvCodecBadge.Foreground = muted;
            TvOutputBadge.Foreground = muted;
            TvNpElapsed.Foreground = secondary;
            TvNpRemaining.Foreground = secondary;
            TvNpFormat.Foreground = secondary;
            BtnCast.Background = surface;
            BtnCastVolume.Background = surface;
            BtnHiresCheck.Background = surface;

            // The format sits between the times, as the badge line above it moves out of the way.
            TvNpFormat.Visibility = album ? Visibility.Visible : Visibility.Collapsed;
            NpBottomRow.Visibility = album ? Visibility.Visible : Visibility.Collapsed;
            TvNpAlbum.Visibility = album ? Visibility.Collapsed : Visibility.Visible;   // the bottom row names it
            CastRow.Visibility = album && !PlexPlayer.Instance.IsCasting ? Visibility.Collapsed : Visibility.Visible;
            UpdateHiresButton();
            TvCodecBadge.Visibility = album ? Visibility.Collapsed : Visibility.Visible;
            TvNpTitle.FontWeight = album ? Windows.UI.Text.FontWeights.SemiBold : Windows.UI.Text.FontWeights.Normal;

            // A large bare play/pause glyph instead of the accent square.
            BtnPlayPause.Background = album ? new SolidColorBrush(Colors.Transparent) : (Brush)Application.Current.Resources["AccentBrush"];
            IconPlayPause.Foreground = album ? Hex(255, 0xF2, 0xF2, 0xF2) : Hex(255, 0, 0, 0);
            IconPlayPause.FontSize = album ? 44 : 24;
            LayoutNowPlaying();
        }

        // ---- Album theme in the library: the playing song's colour fading to black, a floating mini
        // player, and an album or artist page coloured by its own cover. ----

        private static Brush Fade(Color top) => new LinearGradientBrush
        {
            StartPoint = new Windows.Foundation.Point(0, 0),
            EndPoint = new Windows.Foundation.Point(0, 1),
            GradientStops =
            {
                new GradientStop { Color = top, Offset = 0 },
                new GradientStop { Color = Colors.Black, Offset = 0.6 }
            }
        };

        private Color _detailTint = Color.FromArgb(255, 40, 40, 40);

        private void ApplyLibraryTheme(bool album, bool nowPlaying)
        {
            var plain = new SolidColorBrush(Color.FromArgb(255, 0x11, 0x11, 0x11));
            var clear = new SolidColorBrush(Colors.Transparent);
            if (album && !nowPlaying)
            {
                // The header continues the colour the list fades from.
                TopHeaderBar.Background = new SolidColorBrush(_albumTint);
                TopHeaderBar.BorderThickness = new Thickness(0);
                BottomNavBar.Background = new SolidColorBrush(Colors.Black);
                BottomNavBar.BorderThickness = new Thickness(0);
            }
            LibraryView.Background = album ? Fade(_albumTint) : null;
            LibrarySearchHeader.Background = album ? clear : plain;
            LibrarySearchHeader.BorderThickness = album ? new Thickness(0) : new Thickness(0, 0, 0, 1);

            DetailOverlay.Background = album ? Fade(_detailTint) : new SolidColorBrush(Colors.Black);
            DetailTopBar.Background = album ? clear : plain;
            DetailInfoBar.Background = album ? clear : plain;
            DetailTopBar.BorderThickness = album ? new Thickness(0) : new Thickness(0, 0, 0, 1);
            DetailInfoBar.BorderThickness = album ? new Thickness(0) : new Thickness(0, 0, 0, 1);

            // Mini player: a rounded card in the song's colour with a white round play button.
            MiniPlayerBar.Background = album ? new SolidColorBrush(_albumTint) : plain;
            MiniPlayerBar.CornerRadius = new CornerRadius(album ? 12 : 0);
            MiniPlayerBar.Margin = album ? new Thickness(8, 4, 8, 4) : new Thickness(0);
            PbMini.Visibility = album ? Visibility.Collapsed : Visibility.Visible;
            if (album)
            {
                BtnMiniPlay.Style = (Style)Resources["RoundButton"];
                BtnMiniPlay.Background = new SolidColorBrush(Color.FromArgb(255, 0xF2, 0xF2, 0xF2));
                BtnMiniPlay.Margin = new Thickness(0, 0, 4, 0);
                IconMiniPlayPause.Foreground = new SolidColorBrush(Colors.Black);
            }
            else
            {
                BtnMiniPlay.ClearValue(StyleProperty);
                BtnMiniPlay.Background = clear;
                BtnMiniPlay.Margin = new Thickness(0);
                IconMiniPlayPause.Foreground = new SolidColorBrush(Color.FromArgb(255, 0xF2, 0xF2, 0xF2));
            }
        }

        private async Task UpdateDetailTintAsync(MediaListItem item)
        {
            _detailTint = Color.FromArgb(255, 40, 40, 40);
            if (!App.AlbumTheme) return;
            if (!string.IsNullOrEmpty(item.ResolvedImageUrl))
            {
                var tint = await ArtworkTint.FromUrlAsync(item.ResolvedImageUrl);
                if (_detailTarget != item) return;
                if (tint != null) _detailTint = tint.Value;
            }
            ApplyLibraryTheme(true, NowPlayingView.Visibility == Visibility.Visible);
        }

        private void NpQueue_Click(object sender, RoutedEventArgs e) => NavTab_Click(NavQueue, e);

        private void NpFrom_Click(object sender, RoutedEventArgs e) => _ = GoToAsync(false);

        /// <summary>Opens the playing song's album or artist page.</summary>
        private async Task GoToAsync(bool artist)
        {
            var track = PlexPlayer.Instance.CurrentTrack;
            string key = track == null ? "" : artist ? track.ArtistKey : track.AlbumKey;
            if (string.IsNullOrEmpty(key)) { ShowNotice("Not known for this song"); return; }
            var item = artist
                ? new MediaListItem { Id = key, Kind = "artist", Title = track.Artist, Subtitle = "Artist" }
                : new MediaListItem { Id = key, Kind = "album", Title = track.Album, Subtitle = track.Artist };
            if (!artist && !string.IsNullOrEmpty(track.Thumb)) item.ResolvedImageUrl = _client.ResolveImageUrl(track.Thumb);
            NavTab_Click(artist ? NavArtists : NavAlbums, null);
            await OpenDetailOverlayAsync(item);
        }

        private void NpMore_Click(object sender, RoutedEventArgs e)
        {
            var track = PlexPlayer.Instance.CurrentTrack;
            if (track == null) return;
            var menu = new MenuFlyout();
            void Add(string text, Action action)
            {
                var entry = new MenuFlyoutItem { Text = text };
                entry.Click += (s, a) => action();
                menu.Items.Add(entry);
            }
            Add("Go to album", () => _ = GoToAsync(false));
            Add("Go to artist", () => _ = GoToAsync(true));
            Add("Add to local playlist", () => _ = AddToLocalPlaylistAsync(new MediaListItem
                { Id = track.RatingKey, Kind = "track", Title = track.Title, Subtitle = track.Artist, Uri = $"/library/metadata/{track.RatingKey}" }));
            if (HiresCheckOn) Add("Check hi-res", () => HiresCheck_Click(BtnHiresCheck, null));
            menu.ShowAt((FrameworkElement)sender);
        }

        private void ApplyShuffleRepeatColors()
        {
            var accent = App.Accent;
            var inactive = App.AlbumTheme ? Color.FromArgb(0x80, 255, 255, 255) : Color.FromArgb(255, 160, 160, 160);
            IconShuffle.Foreground = new SolidColorBrush(_currentShuffle ? accent : inactive);
            IconRepeat.Foreground = new SolidColorBrush(_currentRepeatMode != "off" ? accent : inactive);
            IconRepeat.Glyph = _currentRepeatMode == "one" ? "\uE8ED" : "\uE8EE";
        }

        private void ToggleAccent_Click(object sender, RoutedEventArgs e)
        {
            App.SetAccent(App.AccentIndex + 1);
            ApplyAccentColor();
        }

        private void NowPlayingView_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            LayoutNowPlaying();
        }

        private void LayoutNowPlaying()
        {
            double w = NowPlayingView.ActualWidth;
            double h = NowPlayingView.ActualHeight;
            if (w <= 0 || h <= 0) return;
            bool isWide = w >= 560;

            if (isWide)
            {
                NpContentGrid.MinHeight = Math.Max(0, h - 4);
                NpContentGrid.MaxWidth = 980;
                NpContentGrid.HorizontalAlignment = HorizontalAlignment.Center;
                NpContentGrid.VerticalAlignment = VerticalAlignment.Stretch;
                NpRow0.Height = new GridLength(1, GridUnitType.Star);
                NpCol0.Width = GridLength.Auto;
                NpCol1.Width = new GridLength(1, GridUnitType.Star);

                Grid.SetRow(ArtworkBorder, 0);
                Grid.SetColumn(ArtworkBorder, 0);
                Grid.SetColumnSpan(ArtworkBorder, 1);
                ArtworkBorder.VerticalAlignment = VerticalAlignment.Center;
                ArtworkBorder.Margin = new Thickness(0, 0, w >= 800 ? 32 : 20, 0);

                double artSize = Math.Min(w >= 800 ? 360 : 280, Math.Max(180, h - 44));
                ArtworkBox.Width = artSize;
                ArtworkBox.Height = artSize;

                Grid.SetRow(NpControlsStack, 0);
                Grid.SetColumn(NpControlsStack, 1);
                Grid.SetColumnSpan(NpControlsStack, 1);
                NpControlsStack.VerticalAlignment = VerticalAlignment.Center;

                TvNpTitle.HorizontalAlignment = HorizontalAlignment.Left;
                TvNpTitle.TextAlignment = TextAlignment.Left;
                TvNpTitle.FontSize = w >= 800 ? 24 : 20;
                TvNpArtist.HorizontalAlignment = HorizontalAlignment.Left;
                TvNpArtist.TextAlignment = TextAlignment.Left;
                TvNpArtist.FontSize = w >= 800 ? 18 : 15;
                TvNpAlbum.HorizontalAlignment = HorizontalAlignment.Left;
                TvNpAlbum.TextAlignment = TextAlignment.Left;
                TvCodecBadge.HorizontalAlignment = HorizontalAlignment.Left;
                TvCodecBadge.TextAlignment = TextAlignment.Left;
            }
            else
            {
                NpContentGrid.MinHeight = 0;
                NpContentGrid.MaxWidth = double.PositiveInfinity;
                NpContentGrid.HorizontalAlignment = HorizontalAlignment.Stretch;
                NpContentGrid.VerticalAlignment = VerticalAlignment.Top;
                NpRow0.Height = GridLength.Auto;
                NpCol0.Width = new GridLength(1, GridUnitType.Star);
                NpCol1.Width = new GridLength(0);

                Grid.SetRow(ArtworkBorder, 0);
                Grid.SetColumn(ArtworkBorder, 0);
                Grid.SetColumnSpan(ArtworkBorder, 2);
                ArtworkBorder.Margin = new Thickness(0, 4, 0, 16);
                // Artwork takes what is left after the controls, so the transport buttons stay on screen.
                const double chrome = 24 + 20; // NpContentGrid padding + artwork margin
                double controls = NpControlsStack.ActualHeight;
                double widest = App.AlbumTheme ? w - 32 : Math.Min(w - 32, 320);   // album theme: cover edge to edge
                double artSize = controls > 0
                    ? Math.Max(140, Math.Min(widest, h - controls - chrome))
                    : 260;
                ArtworkBox.Width = artSize;
                ArtworkBox.Height = artSize;

                Grid.SetRow(NpControlsStack, 1);
                Grid.SetColumn(NpControlsStack, 0);
                Grid.SetColumnSpan(NpControlsStack, 2);

                bool album = App.AlbumTheme;
                var align = album ? HorizontalAlignment.Left : HorizontalAlignment.Center;
                var text = album ? TextAlignment.Left : TextAlignment.Center;
                TvNpTitle.HorizontalAlignment = align;
                TvNpTitle.TextAlignment = text;
                TvNpTitle.FontSize = album ? 24 : 20;
                TvNpArtist.HorizontalAlignment = align;
                TvNpArtist.TextAlignment = text;
                TvNpArtist.FontSize = album ? 18 : 15;
                TvNpAlbum.HorizontalAlignment = align;
                TvNpAlbum.TextAlignment = text;
                TvCodecBadge.HorizontalAlignment = align;
                TvCodecBadge.TextAlignment = text;
                TvOutputBadge.HorizontalAlignment = align;
                TvOutputBadge.TextAlignment = text;
                TvCastBadge.HorizontalAlignment = align;
                TvCastBadge.TextAlignment = text;
                CastRow.HorizontalAlignment = align;
                BtnHiresCheck.HorizontalAlignment = align;
            }
        }

        private void NavTab_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string tag)
            {
                DetailOverlay.Visibility = Visibility.Collapsed;
                if (tag == "playing")
                {
                    SwitchTab("now_playing");
                }
                else
                {
                    _lastLibraryTab = tag;
                    SwitchTab(tag);
                    _ = LoadTabAsync(tag, TbSearch.Text?.Trim() ?? "");
                }
            }
        }

        private void SwitchTab(string tab)
        {
            _currentTab = tab;
            bool isNowPlaying = tab == "now_playing";

            NowPlayingView.Visibility = isNowPlaying ? Visibility.Visible : Visibility.Collapsed;
            LibraryView.Visibility = isNowPlaying ? Visibility.Collapsed : Visibility.Visible;
            MiniPlayerBar.Visibility = isNowPlaying ? Visibility.Collapsed : Visibility.Visible;
            ApplyNowPlayingTheme();

            bool isQueue = tab == "queue";
            SearchBarBox.Visibility = isQueue ? Visibility.Collapsed : Visibility.Visible;
            QueueHeaderBox.Visibility = isQueue ? Visibility.Visible : Visibility.Collapsed;

            switch (tab)
            {
                case "albums": TbSearch.PlaceholderText = "Search albums"; break;
                case "artists": TbSearch.PlaceholderText = "Search artists"; break;
                case "songs": TbSearch.PlaceholderText = "Search songs"; break;
                case "playlists": TbSearch.PlaceholderText = "Search playlists"; break;
            }

            UpdateNavHighlights();
            if (isNowPlaying && _client.ActivePlayer != null)
                UpdateNowPlayingUI(_client.ActivePlayer);
            UpdateLibraryPresentationMode();
        }

        private void UpdateNavHighlights()
        {
            var activeBrush = new SolidColorBrush(App.Accent);
            var mutedBrush = new SolidColorBrush(Color.FromArgb(255, 160, 160, 160));

            SetNav(NavIconPlaying, NavTxtPlaying, _currentTab == "now_playing", activeBrush, mutedBrush);
            SetNav(NavIconAlbums, NavTxtAlbums, _currentTab == "albums", activeBrush, mutedBrush);
            SetNav(NavIconArtists, NavTxtArtists, _currentTab == "artists", activeBrush, mutedBrush);
            SetNav(NavIconSongs, NavTxtSongs, _currentTab == "songs", activeBrush, mutedBrush);
            SetNav(NavIconPlaylists, NavTxtPlaylists, _currentTab == "playlists", activeBrush, mutedBrush);
            SetNav(NavIconQueue, NavTxtQueue, _currentTab == "queue", activeBrush, mutedBrush);
        }

        private static void SetNav(FontIcon icon, TextBlock txt, bool active, Brush activeBrush, Brush mutedBrush)
        {
            var b = active ? activeBrush : mutedBrush;
            icon.Foreground = b;
            txt.Foreground = b;
        }

        private static MediaListItem Heading(string kind, string title) => new MediaListItem { Kind = kind, Title = title };

        private async Task LoadTabAsync(string tab, string query)
        {
            int gen = ++_loadGeneration;
            PbLibrary.IsActive = true;
            PbLibrary.Visibility = Visibility.Visible;
            TvEmptyLibrary.Visibility = Visibility.Collapsed;

            List<MediaListItem> items;
            string failure = null;
            try
            {
            switch (tab)
            {
                case "albums": items = await _client.FetchAlbumsAsync(query); break;
                case "artists": items = await _client.FetchArtistsAsync(query); break;
                case "songs": items = await _client.FetchTracksAsync(query); break;
                case "playlists":
                    {
                        var local = _client.FetchLocalPlaylists(query);
                        var server = await _client.FetchPlaylistsAsync(query);
                        bool searching = !string.IsNullOrEmpty(query);
                        items = new List<MediaListItem> { Heading("header", "Local playlists") };
                        items.AddRange(local.Count > 0 ? local : new List<MediaListItem> { Heading("note", searching ? "None match" : "None yet. Tap + on a song to start one") });
                        if (!searching) items.Add(Heading("action", "Scan a shared playlist"));
                        items.Add(Heading("header", "Server playlists"));
                        items.AddRange(server.Count > 0 ? server : new List<MediaListItem> { Heading("note", searching ? "None match" : _client.IsConnected ? "None" : "Out of reach") });
                        break;
                    }
                case "queue": items = _client.QueueItems(); break;
                default: items = new List<MediaListItem>(); break;
            }
            }
            catch (Exception ex)
            {
                // Without this the spinner would turn for ever; show what went wrong instead.
                items = new List<MediaListItem>();
                failure = $"Could not load the list: {ex.GetType().Name}";
            }

            if (gen != _loadGeneration) return;

            PbLibrary.IsActive = false;
            PbLibrary.Visibility = Visibility.Collapsed;
            ShowItems(items, tab == "queue");
            if (tab == "albums")
                SetCoverFlowAlbums(items);

            if (items == null || items.Count == 0)
            {
                TvEmptyLibrary.Text = failure ?? (!string.IsNullOrEmpty(_client.LastError)
                    ? $"Search error: {_client.LastError}"
                    : (tab == "queue" ? "The queue is empty" : "Nothing found"));
                TvEmptyLibrary.Visibility = Visibility.Visible;
            }
            else
            {
                TvEmptyLibrary.Visibility = Visibility.Collapsed;
            }
            UpdateLibraryPresentationMode();
        }

        private void LibraryView_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateLibraryPresentationMode();
        }

        private void CoverFlowStage_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (CoverFlowHost.Visibility == Visibility.Visible)
                RenderCoverFlow();
        }

        private void ToggleCoverFlow_Click(object sender, RoutedEventArgs e)
        {
            _coverFlowOn = !_coverFlowOn;
            UpdateLibraryPresentationMode();
        }

        private bool ShouldShowCoverFlow =>
            _currentTab == "albums" &&
            _cfAlbums.Count > 0 &&
            RootGrid.ActualWidth >= 520 &&
            (IsDesktop ? _coverFlowOn : RootGrid.ActualWidth > RootGrid.ActualHeight);

        private void UpdateLibraryPresentationMode()
        {
            if (CoverFlowHost == null || LvMedia == null) return;
            bool showCf = ShouldShowCoverFlow;
            bool isNowPlaying = _currentTab == "now_playing";

            CoverFlowHost.Visibility = showCf ? Visibility.Visible : Visibility.Collapsed;
            LvMedia.Visibility = showCf ? Visibility.Collapsed : Visibility.Visible;

            // Desktop keeps its chrome (so the toggle stays reachable) and never goes full-screen.
            bool immersive = showCf && !IsDesktop && DetailOverlay.Visibility != Visibility.Visible;
            if (BtnCoverFlow != null)
                BtnCoverFlow.Visibility = (IsDesktop && _currentTab == "albums" && _cfAlbums.Count > 0) ? Visibility.Visible : Visibility.Collapsed;
            if (TopHeaderBar != null) TopHeaderBar.Visibility = immersive ? Visibility.Collapsed : Visibility.Visible;
            if (BottomNavBar != null) BottomNavBar.Visibility = immersive ? Visibility.Collapsed : Visibility.Visible;
            if (MiniPlayerBar != null) MiniPlayerBar.Visibility = (isNowPlaying || immersive) ? Visibility.Collapsed : Visibility.Visible;
            if (LibrarySearchHeader != null)
            {
                // On the queue tab this row holds the queue header (Clear), not the search box.
                bool showSearchRow = _currentTab == "queue" || !immersive || _cfShowSearch;
                LibrarySearchHeader.Visibility = showSearchRow ? Visibility.Visible : Visibility.Collapsed;
            }

            if (immersive != _cfIsImmersive)
            {
                _cfIsImmersive = immersive;
                try
                {
                    var view = ApplicationView.GetForCurrentView();
                    if (immersive) view.TryEnterFullScreenMode();
                    else view.ExitFullScreenMode();
                }
                catch { }
            }

            if (showCf)
            {
                EnsureCoverFlowPool();
                RenderCoverFlow();
            }
        }

        private void SetCoverFlowAlbums(List<MediaListItem> items)
        {
            _cfAlbums = items ?? new List<MediaListItem>();
            if (_cfAlbums.Count == 0)
            {
                _cfSelectedIndex = 0;
                _cfScrollOffset = 0;
                _cfTargetOffset = 0;
            }
            else if (_cfSelectedIndex >= _cfAlbums.Count)
            {
                _cfSelectedIndex = 0;
                _cfScrollOffset = 0;
                _cfTargetOffset = 0;
            }
            if (_cfPool != null)
            {
                foreach (var s in _cfPool) s.BoundAlbumIndex = -1;
            }
            UpdateLibraryPresentationMode();
        }

        private void EnsureCoverFlowPool()
        {
            if (_cfPool != null) return;
            _cfPool = new CoverFlowSlot[CoverFlowPoolCount];
            var reflectBrush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1)
            };
            reflectBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(165, 0, 0, 0), Offset = 0.0 });
            reflectBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(255, 0, 0, 0), Offset = 0.90 });

            for (int i = 0; i < CoverFlowPoolCount; i++)
            {
                var slot = new CoverFlowSlot();
                slot.Projection = new PlaneProjection { CenterOfRotationX = 0.5, CenterOfRotationY = 0.5 };
                slot.Transform = new CompositeTransform();

                slot.Root = new Grid
                {
                    Projection = slot.Projection,
                    RenderTransform = slot.Transform,
                    RenderTransformOrigin = new Point(0.5, 0.5),
                    Visibility = Visibility.Collapsed
                };
                slot.Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                slot.Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                var inner = new Grid();
                inner.Children.Add(new FontIcon
                {
                    Glyph = "\uE93C",
                    FontFamily = new FontFamily("Segoe MDL2 Assets"),
                    FontSize = 36,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 58, 58, 58)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                });
                slot.MainImg = new Image { Stretch = Stretch.UniformToFill };
                inner.Children.Add(slot.MainImg);

                slot.ArtBorder = new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(255, 22, 22, 22)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(120, 255, 255, 255)),
                    BorderThickness = new Thickness(1),
                    Child = inner
                };
                Grid.SetRow(slot.ArtBorder, 0);
                slot.Root.Children.Add(slot.ArtBorder);

                slot.ReflectImg = new Image
                {
                    Stretch = Stretch.UniformToFill,
                    RenderTransformOrigin = new Point(0.5, 0.5),
                    RenderTransform = new ScaleTransform { ScaleY = -1 }
                };
                var reflectGrid = new Grid();
                reflectGrid.Children.Add(slot.ReflectImg);
                reflectGrid.Children.Add(new Windows.UI.Xaml.Shapes.Rectangle { Fill = reflectBrush });

                slot.ReflectHost = new Border
                {
                    Clip = new RectangleGeometry(),
                    Margin = new Thickness(0, 2, 0, 0),
                    Child = reflectGrid
                };
                Grid.SetRow(slot.ReflectHost, 1);
                slot.Root.Children.Add(slot.ReflectHost);

                slot.Root.Tapped += CoverFlowCard_Tapped;
                CoverFlowCanvas.Children.Add(slot.Root);
                _cfPool[i] = slot;
            }
        }

        private void RenderCoverFlow()
        {
            if (_cfPool == null || _cfAlbums.Count == 0) return;
            double stageW = CoverFlowStage.ActualWidth;
            double stageH = CoverFlowStage.ActualHeight;
            if (stageW <= 10 || stageH <= 10) return;

            double cardSize = Math.Max(140.0, Math.Min(stageH * 0.66, stageW * 0.36));
            double reflectH = Math.Round(cardSize * 0.28);
            double centerX = stageW / 2.0;
            double centerY = Math.Max(18.0, (stageH - (cardSize + reflectH * 0.65)) / 2.0 - 12.0);

            int centerIdx = (int)Math.Round(_cfScrollOffset);
            centerIdx = Math.Max(0, Math.Min(_cfAlbums.Count - 1, centerIdx));
            int half = CoverFlowPoolCount / 2;

            for (int slotIdx = 0; slotIdx < CoverFlowPoolCount; slotIdx++)
            {
                var slot = _cfPool[slotIdx];
                int albumIdx = centerIdx + (slotIdx - half);
                if (albumIdx < 0 || albumIdx >= _cfAlbums.Count)
                {
                    slot.Root.Visibility = Visibility.Collapsed;
                    slot.BoundAlbumIndex = -1;
                    continue;
                }

                double rel = albumIdx - _cfScrollOffset;
                var layout = CoverFlowLayout.ComputeCoverFlowCardLayout(rel, cardSize);
                if (!layout.Visible || (albumIdx == _cfSelectedIndex && _cfFlipProgress > 0.001))
                {
                    slot.Root.Visibility = Visibility.Collapsed;
                    continue;
                }

                var album = _cfAlbums[albumIdx];
                slot.Root.Visibility = Visibility.Visible;
                slot.Root.Tag = albumIdx;
                slot.ArtBorder.Width = cardSize;
                slot.ArtBorder.Height = cardSize;
                slot.ReflectHost.Width = cardSize;
                slot.ReflectHost.Height = reflectH;
                if (slot.ReflectHost.Clip is RectangleGeometry clipRect)
                    clipRect.Rect = new Rect(0, 0, cardSize, reflectH);

                if (slot.BoundAlbumIndex != albumIdx)
                {
                    slot.BoundAlbumIndex = albumIdx;
                    string artUrl = album.ResolvedImageUrl;
                    if (!string.IsNullOrEmpty(artUrl))
                    {
                        var bmp = new BitmapImage(new Uri(artUrl)) { DecodePixelWidth = 480 };
                        slot.MainImg.Source = bmp;
                        slot.ReflectImg.Source = bmp;
                    }
                    else
                    {
                        slot.MainImg.Source = null;
                        slot.ReflectImg.Source = null;
                    }
                }

                Canvas.SetLeft(slot.Root, centerX - cardSize / 2.0);
                Canvas.SetTop(slot.Root, centerY);
                Canvas.SetZIndex(slot.Root, layout.ZIndex);

                slot.Projection.RotationY = layout.RotationY;
                slot.Projection.GlobalOffsetZ = layout.ZOffset;
                slot.Transform.TranslateX = layout.TranslateX;
                slot.Transform.ScaleX = layout.Scale;
                slot.Transform.ScaleY = layout.Scale;
                slot.Root.Opacity = layout.Opacity;
            }

            _cfSelectedIndex = centerIdx;
            var current = _cfAlbums[centerIdx];
            TvCfTitle.Text = current.Title ?? "Album";
            TvCfSubtitle.Text = current.Subtitle ?? "";
            TvCfCounter.Text = $"{centerIdx + 1} / {_cfAlbums.Count}";
        }

        private void AnimateCoverFlowTo(int targetIdx)
        {
            if (_cfAlbums.Count == 0) return;
            targetIdx = Math.Max(0, Math.Min(_cfAlbums.Count - 1, targetIdx));
            _cfTargetOffset = targetIdx;
            if (!_cfAnimating)
            {
                _cfAnimating = true;
                CompositionTarget.Rendering += CoverFlowAnimation_Tick;
            }
        }

        private void CoverFlowAnimation_Tick(object sender, object e)
        {
            double diff = _cfTargetOffset - _cfScrollOffset;
            if (Math.Abs(diff) < 0.006)
            {
                _cfScrollOffset = _cfTargetOffset;
                _cfAnimating = false;
                CompositionTarget.Rendering -= CoverFlowAnimation_Tick;
                RenderCoverFlow();
                return;
            }
            _cfScrollOffset += diff * 0.24;
            RenderCoverFlow();
        }

        private void CoverFlowStage_ManipulationDelta(object sender, ManipulationDeltaRoutedEventArgs e)
        {
            if (_cfAlbums.Count == 0 || _cfFlipProgress > 0.01 || _cfFlipTarget > 0.01) return;
            if (_cfAnimating)
            {
                _cfAnimating = false;
                CompositionTarget.Rendering -= CoverFlowAnimation_Tick;
            }
            double stepPx = Math.Max(75.0, CoverFlowStage.ActualHeight * 0.35);
            _cfScrollOffset = Math.Max(0.0, Math.Min(_cfAlbums.Count - 1, _cfScrollOffset - e.Delta.Translation.X / stepPx));
            RenderCoverFlow();
        }

        private void CoverFlowStage_ManipulationCompleted(object sender, ManipulationCompletedRoutedEventArgs e)
        {
            if (_cfAlbums.Count == 0 || _cfFlipProgress > 0.01 || _cfFlipTarget > 0.01) return;
            double vx = e.Velocities.Linear.X;
            int target = (int)Math.Round(_cfScrollOffset);
            if (vx > 0.45) target = (int)Math.Floor(_cfScrollOffset);
            else if (vx < -0.45) target = (int)Math.Ceiling(_cfScrollOffset);
            AnimateCoverFlowTo(target);
        }

        private void CoverFlowStage_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
        {
            int delta = e.GetCurrentPoint(CoverFlowStage).Properties.MouseWheelDelta;
            if (delta != 0)
            {
                AnimateCoverFlowTo(_cfSelectedIndex + (delta > 0 ? -1 : 1));
                e.Handled = true;
            }
        }

        private async void CoverFlowCard_Tapped(object sender, TappedRoutedEventArgs e)
        {
            if (sender is Grid g && g.Tag is int idx && idx >= 0 && idx < _cfAlbums.Count)
            {
                if (idx == _cfSelectedIndex)
                    await OpenCoverFlowFlipAsync(_cfAlbums[idx]);
                else
                    AnimateCoverFlowTo(idx);
            }
        }

        private void CoverFlowExit_Click(object sender, RoutedEventArgs e)
        {
            _cfShowSearch = false;
            CloseCoverFlowFlip();
            SwitchTab("now_playing");
        }

        private void CoverFlowToggleSearch_Click(object sender, RoutedEventArgs e)
        {
            _cfShowSearch = !_cfShowSearch;
            UpdateLibraryPresentationMode();
            if (_cfShowSearch)
                TbSearch.Focus(FocusState.Programmatic);
        }

        private async void CoverFlowPlay_Click(object sender, RoutedEventArgs e)
        {
            if (_cfSelectedIndex >= 0 && _cfSelectedIndex < _cfAlbums.Count)
            {
                var album = _cfAlbums[_cfSelectedIndex];
                if (!string.IsNullOrEmpty(album.Uri))
                    await _client.PlayMediaAsync(album.Uri);
            }
        }

        private async void CoverFlowOpen_Click(object sender, RoutedEventArgs e)
        {
            if (_cfSelectedIndex >= 0 && _cfSelectedIndex < _cfAlbums.Count)
                await OpenCoverFlowFlipAsync(_cfAlbums[_cfSelectedIndex]);
        }

        private async Task OpenCoverFlowFlipAsync(MediaListItem album)
        {
            if (album == null) return;
            double stageW = CoverFlowStage.ActualWidth;
            double stageH = CoverFlowStage.ActualHeight;
            if (stageW <= 10 || stageH <= 10) return;

            _cfFlippedAlbum = album;

            TvCfFlipTitle.Text = album.Title ?? "Album";
            TvCfFlipSubtitle.Text = string.IsNullOrEmpty(album.Detail) ? album.Subtitle : $"{album.Subtitle} • {album.Detail}";
            if (!string.IsNullOrEmpty(album.ResolvedImageUrl))
            {
                var bmp = new BitmapImage(new Uri(album.ResolvedImageUrl)) { DecodePixelWidth = 480 };
                ImgCfFlipFront.Source = bmp;
                ImgCfFlipMini.Source = bmp;
            }
            else
            {
                ImgCfFlipFront.Source = null;
                ImgCfFlipMini.Source = null;
            }

            LvCfTracks.ItemsSource = null;
            PbCfTracks.IsActive = true;
            PbCfTracks.Visibility = Visibility.Visible;

            double cardSize = Math.Max(140.0, Math.Min(stageH * 0.66, stageW * 0.36));
            double reflectH = Math.Round(cardSize * 0.28);
            double centerY = Math.Max(18.0, (stageH - (cardSize + reflectH * 0.65)) / 2.0 - 12.0);
            var endBounds = CoverFlowLayout.ComputeCoverFlowFlipFrame(1.0, cardSize, stageW, stageH);

            CfFlipCard.Width = endBounds.Width;
            CfFlipCard.Height = endBounds.Height;

            double startScaleX = cardSize / endBounds.Width;
            double startScaleY = cardSize / endBounds.Height;
            double startTransY = (centerY + cardSize / 2.0) - (stageH / 2.0);

            StopFlipStoryboard();
            _cfFlipProgress = 0.01;
            _cfFlipTarget = 1.0;
            _cfFlipAnimating = true;

            CfFlipFront.Visibility = Visibility.Visible;
            CfFlipBack.Visibility = Visibility.Collapsed;
            CfFlipTransform.ScaleX = startScaleX;
            CfFlipTransform.ScaleY = startScaleY;
            CfFlipTransform.TranslateY = startTransY;
            CfFlipProjection.RotationY = 0.0;
            CfFlipBackdropRect.Opacity = 0.0;

            CfFlipOverlay.Visibility = Visibility.Visible;
            if (CfBottomHud != null) CfBottomHud.Visibility = Visibility.Collapsed;
            RenderCoverFlow();

            var tracksTask = _client.FetchAlbumTracksAsync(album.Id);

            // GPU Phase 1: 0 -> 90 deg while zooming halfway & dimming backdrop
            await RunFlipHalfStoryboardAsync(
                fromRotY: 0.0, toRotY: 90.0,
                fromSx: startScaleX, toSx: (startScaleX + 1.0) * 0.5,
                fromSy: startScaleY, toSy: (startScaleY + 1.0) * 0.5,
                fromTy: startTransY, toTy: startTransY * 0.5,
                fromDim: 0.0, toDim: 0.80,
                durationMs: 130,
                easeIn: true);

            if (_cfFlipTarget < 0.5 || _cfFlippedAlbum != album) return;

            CfFlipFront.Visibility = Visibility.Collapsed;
            CfFlipBack.Visibility = Visibility.Visible;
            CfFlipProjection.RotationY = -90.0;

            // GPU Phase 2: -90 -> 0 deg while finishing expansion to target card
            await RunFlipHalfStoryboardAsync(
                fromRotY: -90.0, toRotY: 0.0,
                fromSx: (startScaleX + 1.0) * 0.5, toSx: 1.0,
                fromSy: (startScaleY + 1.0) * 0.5, toSy: 1.0,
                fromTy: startTransY * 0.5, toTy: 0.0,
                fromDim: 0.80, toDim: 0.82,
                durationMs: 170,
                easeIn: false);

            _cfFlipAnimating = false;
            _cfFlipProgress = 1.0;

            var tracks = await tracksTask;
            if (_cfFlippedAlbum == album && _cfFlipTarget > 0.5)
            {
                PbCfTracks.IsActive = false;
                PbCfTracks.Visibility = Visibility.Collapsed;
                LvCfTracks.ItemsSource = tracks;
            }
        }

        private async void CloseCoverFlowFlip()
        {
            if (_cfFlipProgress <= 0.001 && _cfFlipTarget <= 0.001) return;
            _cfFlippedAlbum = null;
            _cfFlipTarget = 0.0;

            double stageW = CoverFlowStage.ActualWidth;
            double stageH = CoverFlowStage.ActualHeight;
            double cardSize = Math.Max(140.0, Math.Min(stageH * 0.66, stageW * 0.36));
            double reflectH = Math.Round(cardSize * 0.28);
            double centerY = Math.Max(18.0, (stageH - (cardSize + reflectH * 0.65)) / 2.0 - 12.0);
            double endW = Math.Max(1.0, CfFlipCard.Width);
            double endH = Math.Max(1.0, CfFlipCard.Height);
            double endScaleX = cardSize / endW;
            double endScaleY = cardSize / endH;
            double endTransY = (centerY + cardSize / 2.0) - (stageH / 2.0);

            StopFlipStoryboard();
            _cfFlipAnimating = true;

            await RunFlipHalfStoryboardAsync(
                fromRotY: CfFlipProjection.RotationY, toRotY: -90.0,
                fromSx: CfFlipTransform.ScaleX, toSx: (endScaleX + 1.0) * 0.5,
                fromSy: CfFlipTransform.ScaleY, toSy: (endScaleY + 1.0) * 0.5,
                fromTy: CfFlipTransform.TranslateY, toTy: endTransY * 0.5,
                fromDim: CfFlipBackdropRect.Opacity, toDim: 0.35,
                durationMs: 125,
                easeIn: true);

            if (_cfFlipTarget > 0.5) return;

            CfFlipBack.Visibility = Visibility.Collapsed;
            CfFlipFront.Visibility = Visibility.Visible;
            CfFlipProjection.RotationY = 90.0;

            await RunFlipHalfStoryboardAsync(
                fromRotY: 90.0, toRotY: 0.0,
                fromSx: (endScaleX + 1.0) * 0.5, toSx: endScaleX,
                fromSy: (endScaleY + 1.0) * 0.5, toSy: endScaleY,
                fromTy: endTransY * 0.5, toTy: endTransY,
                fromDim: 0.35, toDim: 0.0,
                durationMs: 155,
                easeIn: false);

            _cfFlipAnimating = false;
            _cfFlipProgress = 0.0;
            CfFlipOverlay.Visibility = Visibility.Collapsed;
            if (CfBottomHud != null) CfBottomHud.Visibility = Visibility.Visible;
            RenderCoverFlow();
        }

        private void StopFlipStoryboard()
        {
            if (_cfActiveFlipSb != null)
            {
                try { _cfActiveFlipSb.Stop(); } catch { }
                _cfActiveFlipSb = null;
            }
        }

        private Task RunFlipHalfStoryboardAsync(
            double fromRotY, double toRotY,
            double fromSx, double toSx,
            double fromSy, double toSy,
            double fromTy, double toTy,
            double fromDim, double toDim,
            int durationMs,
            bool easeIn)
        {
            var sb = new Storyboard();
            var dur = new Duration(TimeSpan.FromMilliseconds(durationMs));
            EasingFunctionBase easing = easeIn
                ? (EasingFunctionBase)new QuadraticEase { EasingMode = EasingMode.EaseIn }
                : new CubicEase { EasingMode = EasingMode.EaseOut };

            void AddAnim(DependencyObject target, string prop, double from, double to)
            {
                var anim = new DoubleAnimation
                {
                    From = from,
                    To = to,
                    Duration = dur,
                    EasingFunction = easing,
                    EnableDependentAnimation = true
                };
                Storyboard.SetTarget(anim, target);
                Storyboard.SetTargetProperty(anim, prop);
                sb.Children.Add(anim);
            }

            AddAnim(CfFlipProjection, "RotationY", fromRotY, toRotY);
            AddAnim(CfFlipTransform, "ScaleX", fromSx, toSx);
            AddAnim(CfFlipTransform, "ScaleY", fromSy, toSy);
            AddAnim(CfFlipTransform, "TranslateY", fromTy, toTy);
            AddAnim(CfFlipBackdropRect, "Opacity", fromDim, toDim);

            var tcs = new TaskCompletionSource<bool>();
            sb.Completed += (s, e) => tcs.TrySetResult(true);
            _cfActiveFlipSb = sb;
            sb.Begin();
            return tcs.Task;
        }

        private void CfFlipBackdrop_Tapped(object sender, TappedRoutedEventArgs e)
        {
            CloseCoverFlowFlip();
        }

        private void CfFlipCard_Tapped(object sender, TappedRoutedEventArgs e)
        {
            e.Handled = true;
        }

        private void CloseCfFlip_Click(object sender, RoutedEventArgs e)
        {
            CloseCoverFlowFlip();
        }

        private async void CoverFlowFlipShuffle_Click(object sender, RoutedEventArgs e)
        {
            if (_cfFlippedAlbum != null && !string.IsNullOrEmpty(_cfFlippedAlbum.Uri))
            {
                await _client.PlayMediaAsync(_cfFlippedAlbum.Uri, shuffle: true);
            }
        }

        private async void LvCfTracks_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is MediaListItem track && !string.IsNullOrEmpty(track.Uri))
                await _client.PlayMediaAsync(track.Uri);
        }

        private async void TbSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            string query = TbSearch.Text?.Trim() ?? "";
            BtnClearSearch.Visibility = string.IsNullOrEmpty(query) ? Visibility.Collapsed : Visibility.Visible;

            _searchCts?.Cancel();
            _searchCts = new CancellationTokenSource();
            var ct = _searchCts.Token;

            // If cleared, reload immediately after short pause; while typing, wait 1.1s of idle time
            int delayMs = string.IsNullOrEmpty(query) ? 250 : 1100;
            if (!string.IsNullOrEmpty(query) && query.Length < 2)
                return;

            try
            {
                await Task.Delay(delayMs, ct);
                if (!ct.IsCancellationRequested && _currentTab != "now_playing" && _currentTab != "queue")
                    await LoadTabAsync(_currentTab, query);
            }
            catch { }
        }

        private async void TbSearch_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == Windows.System.VirtualKey.Enter)
            {
                e.Handled = true;
                _searchCts?.Cancel();
                LvMedia.Focus(FocusState.Programmatic);
                if (_currentTab != "now_playing" && _currentTab != "queue")
                    await LoadTabAsync(_currentTab, TbSearch.Text?.Trim() ?? "");
            }
        }

        private async void DoSearch_Click(object sender, RoutedEventArgs e)
        {
            _searchCts?.Cancel();
            LvMedia.Focus(FocusState.Programmatic);
            if (_currentTab != "now_playing" && _currentTab != "queue")
                await LoadTabAsync(_currentTab, TbSearch.Text?.Trim() ?? "");
        }

        private void ClearSearch_Click(object sender, RoutedEventArgs e)
        {
            TbSearch.Text = "";
        }

        private async void LvMedia_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is MediaListItem action && action.IsAction) { await StartShareScanAsync(); return; }
            if (!(e.ClickedItem is MediaListItem item) || item.IsHeading) return;

            if (item.Kind == "track")
            {
                await _client.PlayMediaAsync(item.Uri);
            }
            else if (item.Kind == "queue")
            {
                if (!string.IsNullOrEmpty(item.QueueItemId))
                    _client.JumpToQueueItem(item.QueueItemId);
                else if (!string.IsNullOrEmpty(item.Uri))
                    await _client.PlayMediaAsync(item.Uri);
            }
            else if (item.Kind == "album" || item.Kind == "playlist" || item.Kind == "artist")
            {
                await OpenDetailOverlayAsync(item);
            }
        }

        private async Task OpenDetailOverlayAsync(MediaListItem item)
        {
            _detailTarget = item;
            UpdateDownloadUi();
            _detailMode = item.Kind;

            DetailOverlay.Visibility = Visibility.Visible;
            _ = UpdateDetailTintAsync(item);
            UpdateLibraryPresentationMode();
            TvDetailHeader.Text = item.Kind == "album" ? "Album" : (item.Kind == "playlist" ? "Playlist" : "Artist Discography");
            TvDetailTitle.Text = item.Title;
            TvDetailSubtitle.Text = string.IsNullOrEmpty(item.Detail) ? item.Subtitle : $"{item.Subtitle} • {item.Detail}";

            BtnDetailPlay.Visibility = item.Kind == "artist" ? Visibility.Collapsed : Visibility.Visible;
            BtnDetailShuffle.Visibility = item.Kind == "artist" ? Visibility.Collapsed : Visibility.Visible;

            if (!string.IsNullOrEmpty(item.ResolvedImageUrl))
            {
                try { ImgDetailArt.Source = new BitmapImage(new Uri(item.ResolvedImageUrl)); }
                catch { ImgDetailArt.Source = null; }
            }
            else
            {
                ImgDetailArt.Source = null;
            }

            LvDetailItems.ItemsSource = null;
            // An artist lists albums (with covers); an album or playlist lists numbered tracks.
            LvDetailItems.ItemTemplate = (DataTemplate)Resources[item.Kind == "artist" ? "MediaRowTemplate" : "TrackRowTemplate"];
            PbDetail.IsActive = true;
            PbDetail.Visibility = Visibility.Visible;

            List<MediaListItem> subItems;
            if (item.Kind == "album")
                subItems = await _client.FetchAlbumTracksAsync(item.Id);
            else if (item.Kind == "playlist")
                subItems = await _client.FetchPlaylistTracksAsync(item.Id);
            else
                subItems = await _client.FetchArtistAlbumsAsync(item.Id);

            PbDetail.IsActive = false;
            PbDetail.Visibility = Visibility.Collapsed;
            LvDetailItems.ItemsSource = subItems;
        }

        private void CloseDetail_Click(object sender, RoutedEventArgs e)
        {
            DetailOverlay.Visibility = Visibility.Collapsed;
            UpdateLibraryPresentationMode();
        }

        private async void DetailPlayAll_Click(object sender, RoutedEventArgs e)
        {
            if (_detailTarget != null && !string.IsNullOrEmpty(_detailTarget.Uri))
                await _client.PlayMediaAsync(_detailTarget.Uri);
        }

        private async void DetailShuffle_Click(object sender, RoutedEventArgs e)
        {
            if (_detailTarget != null && !string.IsNullOrEmpty(_detailTarget.Uri))
            {
                await _client.PlayMediaAsync(_detailTarget.Uri, shuffle: true);
            }
        }

        private async void LvDetailItems_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (!(e.ClickedItem is MediaListItem item)) return;
            if (item.Kind == "album")
                await OpenDetailOverlayAsync(item);
            else if (!string.IsNullOrEmpty(item.Uri))
                await _client.PlayMediaAsync(item.Uri);
        }

        private void Artwork_Tapped(object sender, TappedRoutedEventArgs e)
        {
            _lastLibraryTab = "albums";
            SwitchTab("queue");
            _ = LoadTabAsync("queue", "");
        }

        private void MiniPlayer_Tapped(object sender, TappedRoutedEventArgs e)
        {
            // An album or artist page lies over now playing, so it has to close first.
            DetailOverlay.Visibility = Visibility.Collapsed;
            SwitchTab("now_playing");
        }

        private void PlayPause_Click(object sender, RoutedEventArgs e) => PlexPlayer.Instance.PlayPause();
        private void Next_Click(object sender, RoutedEventArgs e) => PlexPlayer.Instance.Next();
        private void Prev_Click(object sender, RoutedEventArgs e) => PlexPlayer.Instance.Previous();

        private void Shuffle_Click(object sender, RoutedEventArgs e)
        {
            _currentShuffle = !_currentShuffle;
            PlexPlayer.Instance.SetShuffle(_currentShuffle);
            ApplyShuffleRepeatColors();
        }

        private void Repeat_Click(object sender, RoutedEventArgs e)
        {
            _currentRepeatMode = _currentRepeatMode == "off" ? "all" : (_currentRepeatMode == "all" ? "one" : "off");
            PlexPlayer.Instance.SetRepeat(_currentRepeatMode);
            ApplyShuffleRepeatColors();
        }

        private void RefreshQueue_Click(object sender, RoutedEventArgs e) => _ = LoadTabAsync("queue", "");
        private async void ClearQueue_Click(object sender, RoutedEventArgs e)
        {
            if (PlexPlayer.Instance.Queue.Count == 0) return;
            if (!await ConfirmAsync("Clear the queue? Playback stops.", "Clear")) return;
            PlexPlayer.Instance.Clear();
            _ = LoadTabAsync("queue", "");
        }

        /// <summary>
        /// Fills the list. The queue's rows can be dragged into a new order (press and hold on a phone),
        /// which needs a collection the list can rearrange.
        /// </summary>
        private void ShowItems(List<MediaListItem> items, bool queue)
        {
            LvMedia.CanReorderItems = queue;
            LvMedia.CanDragItems = queue;
            LvMedia.AllowDrop = queue;
            LvMedia.ItemsSource = queue ? new System.Collections.ObjectModel.ObservableCollection<MediaListItem>(items) : (object)items;
        }

        private MediaListItem _dragged;

        private void LvMedia_DragItemsStarting(object sender, DragItemsStartingEventArgs e)
        {
            _dragged = _currentTab == "queue" ? e.Items.FirstOrDefault() as MediaListItem : null;
            if (_dragged == null) e.Cancel = true;
        }

        private void LvMedia_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
        {
            var item = _dragged;
            _dragged = null;
            if (item == null || !(LvMedia.ItemsSource is IList<MediaListItem> rows) || !int.TryParse(item.QueueItemId, out int from)) return;
            int to = rows.IndexOf(item);
            if (to >= 0 && to != from) PlexPlayer.Instance.Move(from, to);
            RefreshQueueInPlace();
        }

        private void RowRemove_Click(object sender, RoutedEventArgs e)
        {
            if (!((sender as FrameworkElement)?.DataContext is MediaListItem item) || !int.TryParse(item.QueueItemId, out int index)) return;
            PlexPlayer.Instance.RemoveAt(index);
            RefreshQueueInPlace();
        }

        /// <summary>Redraws the queue without jumping back to the playing track.</summary>
        private void RefreshQueueInPlace()
        {
            if (_currentTab != "queue") return;
            var scroller = FindScroller(LvMedia);
            double offset = scroller?.VerticalOffset ?? 0;
            ShowItems(_client.QueueItems(), true);
            if (scroller != null) { LvMedia.UpdateLayout(); scroller.ChangeView(null, offset, null, true); }
        }

        private static ScrollViewer FindScroller(DependencyObject root)
        {
            if (root is ScrollViewer found) return found;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var inner = FindScroller(VisualTreeHelper.GetChild(root, i));
                if (inner != null) return inner;
            }
            return null;
        }

        // SETTINGS
        private void ToggleExclusive_Toggled(object sender, RoutedEventArgs e)
        {
            Services.Audio.ExclusiveOutput.Enabled = ToggleExclusive.IsOn;
        }

        private void ToggleLdacCast_Toggled(object sender, RoutedEventArgs e)
        {
            if (Services.Audio.ExclusiveOutput.ToLdacCast == ToggleLdacCast.IsOn) return;    // set from the stored value
            Services.Audio.ExclusiveOutput.ToLdacCast = ToggleLdacCast.IsOn;
            if (!Services.Audio.LdacPhone.Available) return;
            // Phone: power the adapter and connect to the headphones now, or switch it off (battery).
            if (ToggleLdacCast.IsOn)
            {
                string error = Services.Audio.LdacPhone.Start();
                if (error != null) TvLdacStatus.Text = error;
            }
            else Services.Audio.LdacPhone.Stop();
            ShowLdacPhone();
        }

        // ---- LDAC on the phone: the USB Bluetooth adapter, pairing, volume ----

        private DispatcherTimer _ldacTimer;

        private void ShowLdacPhone()
        {
            bool phone = Services.Audio.LdacPhone.Available;
            // the adapter, pairing and volume only matter while LDAC is on
            PanelLdacPhone.Visibility = phone && ToggleLdacCast.IsOn ? Visibility.Visible : Visibility.Collapsed;
            if (!phone) return;
            ToggleLdacCast.Header = "LDAC through a USB Bluetooth adapter";
            TvLdacCastNote.Text = "FLAC goes to your headphones as LDAC (up to 24-bit / 96 kHz) through a USB Bluetooth adapter on the hub, "
                + "instead of the phone's own sound. Applies from the next album or song you start.";
            if (!ToggleLdacCast.IsOn) return;
            try
            {
                var entries = Services.Audio.BluetoothDongle.Find();
                TvLdacAdapter.Text = entries.Count == 0
                    ? "No adapter seen yet: plug in an ASUS USB-BT500 or a Broadcom BCM20702A0"
                    : string.Join("\n", entries.Select(x => x.Name + ": " + x.DriverText));
                BtnLdacWinUsb.IsEnabled = entries.Any(x => !x.OnWinUsb);
                BtnLdacBluetooth.IsEnabled = entries.Any(x => x.OnWinUsb);
            }
            catch (Exception ex)
            {
                TvLdacAdapter.Text = ex.Message;
                BtnLdacWinUsb.IsEnabled = BtnLdacBluetooth.IsEnabled = false;
            }
            SliderLdacVolume.Value = Services.Audio.LdacPhone.Volume;
            TvLdacVolume.Text = $"Volume {Services.Audio.LdacPhone.Volume}%";
            UpdateLdacStatus();
            if (_ldacTimer == null)
            {
                _ldacTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                _ldacTimer.Tick += (s, e) =>
                {
                    if (SettingsOverlay.Visibility == Visibility.Visible) UpdateLdacStatus();
                    else _ldacTimer.Stop();
                };
            }
            _ldacTimer.Start();
        }

        private void UpdateLdacStatus()
        {
            string status = Services.Audio.LdacPhone.Read(out string log);
            TvLdacStatus.Text = status;
            var lines = log.TrimEnd('\n').Split('\n');
            TvLdacLog.Text = string.Join("\n", lines.Skip(Math.Max(0, lines.Length - 8)));
            UpdateLdacDevices(status);
            UpdateLdacPaired();
        }

        public sealed class LdacPairedRow
        {
            public string Address { get; set; }
            public string Title { get; set; }
            public string Detail { get; set; }
            public bool CanConnect { get; set; }
        }

        private string _ldacPairedKey = "";

        private void UpdateLdacPaired()
        {
            var paired = Services.Audio.LdacPhone.PairedDevices();
            string key = string.Join("|", paired.Select(p => p.Address + p.Name + p.Current + p.Connected));
            if (key == _ldacPairedKey) return;      // unchanged: keep the buttons steady under the finger
            _ldacPairedKey = key;
            ListLdacPaired.ItemsSource = paired.Select(p => new LdacPairedRow
            {
                Address = p.Address,
                Title = string.IsNullOrEmpty(p.Name) ? p.Address : p.Name,
                Detail = (string.IsNullOrEmpty(p.Name) ? "" : p.Address + " · ")
                    + (p.Connected ? "connected" : p.Current ? "in use, connecting" : "paired"),
                CanConnect = !p.Current,
            }).ToList();
            var visible = paired.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            ListLdacPaired.Visibility = TvLdacPairedHeader.Visibility = visible;
        }

        private void LdacPairedConnect_Click(object sender, RoutedEventArgs e)
        {
            if (!((sender as Button)?.Tag is string address)) return;
            Services.Audio.LdacPhone.Connect(address);
            TvLdacStatus.Text = "connecting";
        }

        private void LdacPairedForget_Click(object sender, RoutedEventArgs e)
        {
            if (!((sender as Button)?.Tag is string address)) return;
            Services.Audio.LdacPhone.Forget(address);
            _ldacPairedKey = "";
        }

        public sealed class LdacDeviceRow
        {
            public string Address { get; set; }
            public string Title { get; set; }
            public string Detail { get; set; }
        }

        private string _ldacDeviceKey = "";

        // While searching, every device the adapter sees, headphones and speakers first.
        private void UpdateLdacDevices(string status)
        {
            bool searching = status.StartsWith("looking for", StringComparison.OrdinalIgnoreCase);
            var devices = searching ? Services.Audio.LdacPhone.Devices() : new List<Services.Audio.LdacPhone.Device>();
            // Paired devices are in the Paired list (with Connect and Unpair); the search list is for new ones.
            var paired = new HashSet<string>(Services.Audio.LdacPhone.PairedDevices().Select(p => p.Address), StringComparer.OrdinalIgnoreCase);
            devices = devices.Where(d => !paired.Contains(d.Address)).ToList();
            string key = string.Join("|", devices.Select(d => d.Address + d.Name));
            if (key == _ldacDeviceKey) return;      // unchanged: keep the list (and the tap) steady
            _ldacDeviceKey = key;
            ListLdacDevices.ItemsSource = devices.Select(d => new LdacDeviceRow
            {
                Address = d.Address,
                Title = string.IsNullOrEmpty(d.Name) ? "(no name)" : d.Name,
                Detail = d.Address + (d.Audio ? " · headphones or speaker" : ""),
            }).ToList();
            ListLdacDevices.Visibility = devices.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void LdacDevice_Click(object sender, ItemClickEventArgs e)
        {
            if (!(e.ClickedItem is LdacDeviceRow row)) return;
            Services.Audio.LdacPhone.Connect(row.Address, row.Title == "(no name)" ? null : row.Title);
            TvLdacStatus.Text = "connecting to " + row.Title;
            _ldacDeviceKey = "";
            ListLdacDevices.ItemsSource = null;
            ListLdacDevices.Visibility = Visibility.Collapsed;
        }

        private void LdacWinUsb_Click(object sender, RoutedEventArgs e) => SwitchLdacAdapter(true);
        private void LdacBluetooth_Click(object sender, RoutedEventArgs e) => SwitchLdacAdapter(false);

        private void SwitchLdacAdapter(bool toWinUsb)
        {
            try
            {
                if (!toWinUsb) Services.Audio.LdacPhone.Stop();
                string error = null;
                foreach (var entry in Services.Audio.BluetoothDongle.Find())
                    error = error ?? Services.Audio.BluetoothDongle.Switch(entry, toWinUsb);
                ShowLdacPhone();
                TvLdacStatus.Text = error ?? "Done. Unplug the adapter and plug it in again.";
            }
            catch (Exception ex)
            {
                TvLdacStatus.Text = ex.Message;
            }
        }

        private void LdacPair_Click(object sender, RoutedEventArgs e)
        {
            Services.Audio.LdacPhone.Pair();
            UpdateLdacStatus();
        }

        private void SliderLdacVolume_ValueChanged(object sender, Windows.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            int percent = (int)Math.Round(e.NewValue);
            if (percent == Services.Audio.LdacPhone.Volume) return;
            Services.Audio.LdacPhone.Volume = percent;
            if (TvLdacVolume != null) TvLdacVolume.Text = $"Volume {percent}%";
        }

        // ---- Hi-res DAC output format ----

        /// <summary>True once we know this phone lets the app write the output format (interop-unlocked).</summary>
        private bool EnsureDacControl()
        {
            string key = Services.Audio.DacFormat.CurrentOutputKey();
            if (key == null) { _dacCanControl = false; return false; }
            if (!_dacChecked || key != _dacKey)
            {
                _dacKey = key;
                _dacChecked = true;
                try { _dacCanControl = Services.Audio.DacFormat.CanControl(key); }
                catch { _dacCanControl = false; }
            }
            return _dacCanControl;
        }

        private void UpdateDacPanel()
        {
            if (!EnsureDacControl()) { PanelDacFormat.Visibility = Visibility.Collapsed; return; }
            var now = Services.Audio.DacFormat.Current(_dacKey);
            TvDacCurrent.Text = now != null ? "Output is set to " + now.Value + "." : "";
            PanelDacFormat.Visibility = Visibility.Visible;
        }

        private async void BtnDacFormat_Click(object sender, RoutedEventArgs e)
        {
            await ShowDacDialogAsync(null);
            UpdateDacPanel();
        }

        /// <summary>When a track's format wants a different DAC setting, offer the change (unless turned off).</summary>
        private async void MaybePromptDacFormat()
        {
            if (_dacDialogOpen || !Services.Audio.DacFormat.PromptEnabled) return;
            var track = PlexPlayer.Instance.CurrentTrack;
            if (track == null || track.RatingKey == _dacPromptedTrack) return;
            var ideal = Services.Audio.DacFormat.IdealFor(track);
            if (ideal == null) return;                              // lossy, or format not known yet (re-check next tick)
            if (!EnsureDacControl()) { _dacPromptedTrack = track.RatingKey; return; }
            // From here the format is known: settle this track once so we don't re-read the registry each tick.
            _dacPromptedTrack = track.RatingKey;
            var target = Services.Audio.DacFormat.Match(Services.Audio.DacFormat.Supported(_dacKey), ideal.Value);
            if (target == null) return;                             // DAC can't do this track's rate
            var current = Services.Audio.DacFormat.Current(_dacKey);
            if (current == null || current.Value.Equals(target.Value)) return;   // already right
            await ShowDacDialogAsync(target);
        }

        private async Task ShowDacDialogAsync(Services.Audio.DacFormat.Fmt? preselect)
        {
            if (_dacDialogOpen) return;
            string key = EnsureDacControl() ? _dacKey : null;
            if (key == null) return;
            var supported = Services.Audio.DacFormat.Supported(key);
            if (supported.Count == 0) return;
            var current = Services.Audio.DacFormat.Current(key);

            var panel = new StackPanel();
            if (preselect != null)
                panel.Children.Add(new TextBlock
                {
                    Text = "This track plays best at " + preselect.Value + ", but the output is set to " +
                           (current?.ToString() ?? "an unknown format") + ".",
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 8)
                });

            var group = new List<RadioButton>();
            var choose = preselect ?? current;
            foreach (var f in supported.OrderBy(x => x.Rate).ThenBy(x => x.Bits))
            {
                var rb = new RadioButton
                {
                    Content = f.ToString() + (current != null && current.Value.Equals(f) ? "  (current)" : ""),
                    GroupName = "dacfmt",
                    IsChecked = choose != null && choose.Value.Equals(f),
                    Tag = f
                };
                group.Add(rb);
                panel.Children.Add(rb);
            }
            if (!group.Any(r => r.IsChecked == true) && group.Count > 0) group[0].IsChecked = true;

            var dontAsk = new CheckBox
            {
                Content = "Don't offer this during playback",
                IsChecked = !Services.Audio.DacFormat.PromptEnabled,
                Margin = new Thickness(0, 10, 0, 0)
            };
            panel.Children.Add(dontAsk);

            var dialog = new ContentDialog
            {
                Title = "Output format",
                Content = panel,
                PrimaryButtonText = "Apply",
                CloseButtonText = "Cancel"
            };

            _dacDialogOpen = true;
            try
            {
                var result = await dialog.ShowAsync();
                Services.Audio.DacFormat.PromptEnabled = !(dontAsk.IsChecked == true);
                if (result != ContentDialogResult.Primary) return;
                var pick = group.FirstOrDefault(r => r.IsChecked == true);
                if (pick == null) return;
                var f = (Services.Audio.DacFormat.Fmt)pick.Tag;
                int code = Services.Audio.DacFormat.SetFormat(key, f.Rate, f.Bits);
                string title, message;
                if (code != 0)
                {
                    title = "Could not change the format";
                    message = "The registry write failed (0x" + code.ToString("X8") + ").";
                }
                else
                {
                    AudioOutput.Refresh();
                    UpdateDacPanel();
                    // A fresh stream after the device goes idle re-reads the format, so restart the track.
                    bool restarted = await PlexPlayer.Instance.ReapplyFormatAsync();
                    AudioOutput.Refresh();
                    title = "Output format";
                    message = restarted
                        ? "Set to " + f + ". The track was restarted so the device switched to it."
                        : "Set to " + f + ". It takes effect the next time you start a track.";
                }
                var done = new ContentDialog { Title = title, Content = message, CloseButtonText = "OK" };
                await done.ShowAsync();
            }
            finally { _dacDialogOpen = false; }
        }

        private void OpenSettings_Click(object sender, RoutedEventArgs e)
        {
            ShowServers();
            TvSettingsConnection.Text = _client.ServerUrl;
            // Only where Windows lets an app take the sound device for itself: a PC, not a phone.
            PanelExclusive.Visibility = Services.Audio.ExclusiveOutput.Allowed ? Visibility.Visible : Visibility.Collapsed;
            ToggleExclusive.IsOn = Services.Audio.ExclusiveOutput.Enabled;
            // LDAC: the LdacCast program on a PC, the engine in this app on the phone (ARM package).
            bool desktop = Windows.System.Profile.AnalyticsInfo.VersionInfo.DeviceFamily == "Windows.Desktop";
            PanelLdacCast.Visibility = desktop || Services.Audio.LdacPhone.Available ? Visibility.Visible : Visibility.Collapsed;
            ToggleLdacCast.IsOn = Services.Audio.ExclusiveOutput.ToLdacCast;
            ShowLdacPhone();
            ToggleHiresCheck.IsOn = HiresCheckOn;
            ShowEq();
            UpdateDacPanel();
            var wg = Services.WireGuard.WireGuardManager.Instance;
            ToggleWireGuard.IsOn = wg.IsEnabled;
            TbSettingsWgConfig.Text = wg.RawConfigText ?? "";
            PanelSettingsWg.Visibility = wg.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
            TvSettingsWgStatus.Text = wg.IsEnabled ? wg.StatusSummary : "";
            UpdateDownloadUi();
            SettingsOverlay.Visibility = Visibility.Visible;
        }

        private void ToggleWireGuard_Toggled(object sender, RoutedEventArgs e)
        {
            if (PanelSettingsWg != null)
                PanelSettingsWg.Visibility = ToggleWireGuard.IsOn ? Visibility.Visible : Visibility.Collapsed;
        }

        private async void ImportSettingsWg_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var picker = new FileOpenPicker();
                picker.FileTypeFilter.Add(".conf");
                picker.FileTypeFilter.Add(".txt");
                picker.FileTypeFilter.Add("*");
                var file = await picker.PickSingleFileAsync();
                if (file != null) TbSettingsWgConfig.Text = await FileIO.ReadTextAsync(file);
            }
            catch { }
        }

        private async void ScanSettingsQr_Click(object sender, RoutedEventArgs e)
        {
            await SettingsQrScanner.StartAsync();
        }

        private void SettingsQrScanner_ConfigScanned(string qrConf)
        {
            TbSettingsWgConfig.Text = qrConf;
            TvSettingsWgStatus.Text = "QR code read. Apply to connect";
        }

        /// <summary>Saves the tunnel settings, brings the tunnel up and looks the server up again through it.</summary>
        private async void ApplyWg_Click(object sender, RoutedEventArgs e)
        {
            var wg = Services.WireGuard.WireGuardManager.Instance;
            BtnApplyWg.IsEnabled = false;
            try
            {
                wg.StopTunnel();
                wg.SaveSettings(ToggleWireGuard.IsOn, TbSettingsWgConfig.Text ?? "");
                if (wg.IsEnabled)
                {
                    TvSettingsWgStatus.Text = "Starting WireGuard tunnel...";
                    await wg.EnsureTunnelUpAsync();
                    TvSettingsWgStatus.Text = wg.StatusSummary;
                }
                else TvSettingsWgStatus.Text = "";

                var result = await _client.ReconnectAsync();
                TvSettingsConnection.Text = result.Success ? _client.ServerUrl : result.Error;
                if (result.Success) _ = LoadTabAsync(_currentTab, "");
            }
            catch (Exception ex)
            {
                TvSettingsWgStatus.Text = ex.Message;
            }
            BtnApplyWg.IsEnabled = true;
        }

        private void CloseSettings_Click(object sender, RoutedEventArgs e)
        {
            SettingsOverlay.Visibility = Visibility.Collapsed;
        }

        /// <summary>
        /// Shown under Settings → About. Keep it true to what the app sends: plex.tv, the user's own
        /// servers, and the speakers and TVs the user casts to.
        /// </summary>
        private const string PrivacyNotice =
            "PlayFlow collects no personal data. It has no accounts of its own, no analytics, no advertising and " +
            "no crash reporting, and its developer receives nothing from it.\n\n" +
            "What the app sends, and where:\n" +
            "• plex.tv, when you sign in and when the app looks up your servers. Like any Plex app, it sends your " +
            "Plex sign-in, a random ID for this installation, the app's name and that it runs on a Windows phone. " +
            "Plex's own privacy policy covers " +
            "what Plex does with that.\n" +
            "• Your Plex server, to browse and play your music, with the same details. If your server is reached " +
            "through Plex's relay, that traffic passes through Plex.\n" +
            "• Your Jellyfin server, if you sign in to one instead: your user name and password at sign-in, then the " +
            "access key it gives back, a random ID for this installation, the app's name and version and that it runs " +
            "on a Windows phone. Nothing about a Jellyfin server reaches plex.tv.\n" +
            "• Your WireGuard server, only if you set up the tunnel.\n" +
            "• A TV or speaker you cast to, on your own network. A Chromecast gets a link to the song on your " +
            "server, which includes your server's access key, plus the title, artist and cover. An AirPlay " +
            "speaker gets only the music, streamed from this phone.\n\n" +
            "What stays on this phone: your sign-in (the Jellyfin password is not kept), settings, EQ profiles, local playlists, downloaded " +
            "music and, if the app crashes, a description of the error. Signing out removes the sign-in and the " +
            "downloads; uninstalling removes everything.\n\n" +
            "The camera is used only while the QR scanner is open, to read a WireGuard, playlist or EQ code; " +
            "nothing is recorded or kept.\n\n" +
            "PlayFlow is an unofficial app, not affiliated with or endorsed by Plex.";

        private async void Privacy_Click(object sender, RoutedEventArgs e)
        {
            await new Windows.UI.Popups.MessageDialog(PrivacyNotice, "Privacy").ShowAsync();
        }

        private void ShowServers()
        {
            PanelServers.Children.Clear();
            var saved = _client.SavedServers();
            if (saved.Count == 0)
                PanelServers.Children.Add(new TextBlock { Text = "Not signed in", FontSize = 15, Foreground = new SolidColorBrush(Color.FromArgb(255, 0xF2, 0xF2, 0xF2)) });
            foreach (var s in saved)
            {
                var row = new Button
                {
                    Content = $"{s.Name}  \u00B7  {s.Kind}",
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    BorderThickness = new Thickness(0),
                    Padding = new Thickness(12, 8, 12, 8),
                    Margin = new Thickness(0, 4, 0, 0),
                    Background = s.Active ? new SolidColorBrush(App.Accent) : new SolidColorBrush(Color.FromArgb(255, 0x1F, 0x1F, 0x1F)),
                    Foreground = new SolidColorBrush(s.Active ? Colors.Black : Color.FromArgb(255, 0xF2, 0xF2, 0xF2))
                };
                if (!s.Active) row.Click += async (_, __) =>
                {
                    SettingsOverlay.Visibility = Visibility.Collapsed;
                    await _client.SwitchToAsync(s.Space);
                    GoToLogin(null);
                };
                PanelServers.Children.Add(row);
            }
        }

        private async void AddServer_Click(object sender, RoutedEventArgs e)
        {
            SettingsOverlay.Visibility = Visibility.Collapsed;
            string back = _client.Space;
            await _client.BeginAddingAsync();
            GoToLogin(back);
        }

        /// <summary>The sign-in page connects to the active server and opens the library again; <paramref name="returnTo"/> offers a way back.</summary>
        private void GoToLogin(string returnTo)
        {
            Frame.Navigate(typeof(LoginPage), returnTo != null ? LoginPage.ReturnPrefix + returnTo : null);
            Frame.BackStack.Clear();
        }

        private async void Logout_Click(object sender, RoutedEventArgs e)
        {
            string name = string.IsNullOrEmpty(_client.ServerName) ? "this server" : _client.ServerName;
            if (!await ConfirmAsync($"Sign out of {name}? Its downloaded music is removed from this phone.", "Sign out")) return;
            SettingsOverlay.Visibility = Visibility.Collapsed;
            await _client.LogoutAsync();
            GoToLogin(null);
        }

        private static string FormatTime(int seconds)
        {
            if (seconds < 0) seconds = 0;
            return $"{seconds / 60}:{seconds % 60:D2}";
        }
    }
    /// <summary>Headings in the Lists tab get their own look; every other row the usual one.</summary>
    public sealed class RowTemplateSelector : DataTemplateSelector
    {
        public DataTemplate Row { get; set; }
        public DataTemplate Heading { get; set; }
        protected override DataTemplate SelectTemplateCore(object item) => item is MediaListItem i && (i.IsHeading || i.IsAction) ? Heading : Row;
        protected override DataTemplate SelectTemplateCore(object item, DependencyObject container) => SelectTemplateCore(item);
    }
}
