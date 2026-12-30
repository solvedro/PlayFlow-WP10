using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using PlxFlow.Models;
using PlxFlow.Services.Audio;
using Windows.Media;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;

namespace PlxFlow.Services
{
    /// <summary>
    /// Plays a queue of tracks on this device. The queue lives here, not on the server.
    ///
    /// There are two ways of running it, chosen when a queue is started:
    /// - Normally the queue is a MediaPlaybackList, which gives background playback, the
    ///   lock-screen controls and track advance for free. This is the only way on a phone.
    /// - With exclusive output switched on (a PC), the queue is kept here and each FLAC track
    ///   is sent straight to the sound device by <see cref="ExclusiveOutput"/>. A track that
    ///   cannot go that way is played by the media player, one track at a time.
    /// </summary>
    public sealed class PlexPlayer
    {
        public static PlexPlayer Instance { get; } = new PlexPlayer();

        private readonly MediaPlayer _player = new MediaPlayer { AutoPlay = false };
        private readonly List<PlexTrack> _tracks = new List<PlexTrack>();
        private MediaPlaybackList _list;
        private Func<string, string> _resolveImage = thumb => "";
        private Func<PlexTrack, Uri> _streamUri;
        private string _repeat = "off";

        // The exclusive-output way of running the queue.
        private readonly object _gate = new object();
        private bool _own;
        private List<int> _order = new List<int>();       // play order, as indexes into _tracks
        private int _at = -1;                             // position in _order
        private bool _ownShuffle;
        private bool _ownPlaying;
        private ExclusiveOutput _engine;
        private EqFlacSource _eqSource;     // the current track, decoded here so the EQ can be applied
        private int _opening;               // counts track opens, so a slow EQ open cannot land on a later track
        private bool _viaMediaPlayer;                     // the current track is on the media player
        private double _resumeAt = -1;                    // where to pick up when nothing is open
        private double _restoreAt = -1;                   // a restored queue: where to seek once the media player opens it
        private readonly HashSet<string> _notExclusive = new HashSet<string>();
        private string _lastOutputError = "";
        private PlexTrack _qualityAsked;

        // Casting: the queue runs on a Cast receiver (a Google TV, ...), steered from here.
        private Cast.CastPlayer _cast;
        private bool _castShuffle;
        private string _castNote = "";       // why the last cast ended or failed, shown under the track
        // AirPlay: the queue plays here as usual, but the engine sends the sound to this receiver.
        private AirPlay.RaopSession _airPlay;
        private bool _airPlayContinues;      // the next track follows one that ran out: no flush

        private async System.Threading.Tasks.Task LoadQualityAsync(PlexTrack track)
        {
            await PlexClient.Instance.LoadQualityAsync(track);
            if (track.SampleRate > 0) await PlexClient.DispatchUiAsync(() => StateChanged?.Invoke());
        }

        /// <summary>Raised on a background thread whenever anything in <see cref="Snapshot"/> may have changed.</summary>
        public event Action StateChanged;

        private PlexPlayer()
        {
            _player.AudioCategory = MediaPlayerAudioCategory.Media;
            _player.PlaybackSession.PlaybackStateChanged += (s, e) => StateChanged?.Invoke();
            _player.MediaFailed += (s, e) => StateChanged?.Invoke();
            _player.MediaOpened += (s, e) =>
            {
                double at = _restoreAt;
                if (at <= 0 || _own) return;
                OnUi(() => { if (_restoreAt == at) { _restoreAt = -1; SeekPlayer(at); } });
            };
            _player.MediaEnded += (s, e) =>
            {
                OnUi(() => { lock (_gate) if (_own && _viaMediaPlayer) Advance(true); });
            };
            _player.SystemMediaTransportControls.ButtonPressed += (s, e) =>
            {
                if (!_own && _cast == null) return;
                var button = e.Button;
                OnUi(() =>
                {
                    switch (button)
                    {
                        case SystemMediaTransportControlsButton.Play: if (!IsPlaying) PlayPause(); break;
                        case SystemMediaTransportControlsButton.Pause: if (IsPlaying) PlayPause(); break;
                        case SystemMediaTransportControlsButton.Next: Next(); break;
                        case SystemMediaTransportControlsButton.Previous: Previous(); break;
                    }
                });
            };
        }

        /// <summary>
        /// Everything that changes what plays runs on the interface thread. Media keys, the end of a
        /// track and the output engine report on threads of their own; acting there while the
        /// interface thread waits for the queue's lock left the two waiting on each other.
        /// </summary>
        private static void OnUi(Action work)
        {
            var ignored = PlexClient.DispatchUiAsync(work);
        }

        public IReadOnlyList<PlexTrack> Queue => _tracks;

        public int CurrentIndex
        {
            get
            {
                var cast = _cast;
                if (cast != null) { var track = cast.CurrentTrack; return track == null ? -1 : _tracks.IndexOf(track); }
                if (_own) lock (_gate) return _at >= 0 && _at < _order.Count ? _order[_at] : -1;
                if (_list == null) return -1;
                uint index = _list.CurrentItemIndex;
                return index < _tracks.Count ? (int)index : -1;
            }
        }

        public PlexTrack CurrentTrack
        {
            get { int i = CurrentIndex; return i >= 0 && i < _tracks.Count ? _tracks[i] : null; }
        }

        public bool IsPlaying => _cast != null ? _cast.IsPlaying : _own ? _ownPlaying : _player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing;

        public double PositionSec
        {
            get
            {
                var cast = _cast;
                if (cast != null) return cast.PositionSec;
                if (!_own) return _restoreAt > 0 ? _restoreAt : _player.PlaybackSession.Position.TotalSeconds;
                var engine = _engine;
                if (engine != null) return engine.PositionSec;
                if (_viaMediaPlayer) return _player.PlaybackSession.Position.TotalSeconds;
                return Math.Max(0, _resumeAt);
            }
        }

        private bool HasQueue => _cast != null || _own ? _tracks.Count > 0 : _list != null;

        /// <summary>
        /// Replaces the queue and starts playing at <paramref name="startIndex"/>. With <paramref name="autoPlay"/>
        /// false the queue is only loaded, paused at <paramref name="startAt"/> seconds, as when the app reopens.
        /// </summary>
        public void Play(IList<PlexTrack> tracks, int startIndex, Func<PlexTrack, Uri> streamUri, Func<string, string> resolveImage,
                         bool autoPlay = true, double startAt = 0)
        {
            Clear();
            if (tracks.Count == 0) return;
            _resolveImage = resolveImage;
            _streamUri = streamUri;
            int start = Math.Max(0, Math.Min(startIndex, tracks.Count - 1));

            if (_cast != null)
            {
                _tracks.AddRange(tracks);
                _castShuffle = false;
                CastLoad(start, 0, true);
                return;
            }

            // Exclusive output and the EQ both need the samples, so the queue is played track by track here.
            if (ExclusiveOutput.Active || Eq.Active != null)
            {
                lock (_gate)
                {
                    _own = true;
                    _player.CommandManager.IsEnabled = false;   // the lock-screen controls are driven from here
                    _tracks.AddRange(tracks);
                    _order = Enumerable.Range(0, tracks.Count).ToList();
                    _ownShuffle = false;
                    _at = start;
                    if (autoPlay) StartCurrent(startAt);
                    else { _resumeAt = startAt; _ownPlaying = false; }
                }
                StateChanged?.Invoke();
                return;
            }

            _player.CommandManager.IsEnabled = true;
            var list = new MediaPlaybackList
            {
                AutoRepeatEnabled = _repeat == "all",
                MaxPlayedItemsToKeepOpen = 1
            };
            foreach (var track in tracks) list.Items.Add(ToItem(track, streamUri));
            _tracks.AddRange(tracks);
            list.StartingItem = list.Items[start];
            list.CurrentItemChanged += List_CurrentItemChanged;
            list.ItemFailed += (s, e) => StateChanged?.Invoke();

            _list = list;
            if (!autoPlay) _restoreAt = startAt;
            _player.Source = list;
            if (autoPlay) _player.Play();
            StateChanged?.Invoke();
        }

        /// <summary>Adds tracks to the end of the queue; with nothing queued it starts playing them.</summary>
        public void Append(IList<PlexTrack> tracks, Func<PlexTrack, Uri> streamUri, Func<string, string> resolveImage)
        {
            if (_cast != null && _tracks.Count > 0)
            {
                _tracks.AddRange(tracks);
                _cast.Append(tracks);
                StateChanged?.Invoke();
                return;
            }
            if (!HasQueue)
            {
                Play(tracks, 0, streamUri, resolveImage);
                return;
            }
            if (_own)
            {
                lock (_gate)
                {
                    _order.AddRange(Enumerable.Range(_tracks.Count, tracks.Count));
                    _tracks.AddRange(tracks);
                }
            }
            else
            {
                foreach (var track in tracks) _list.Items.Add(ToItem(track, streamUri));
                _tracks.AddRange(tracks);
            }
            StateChanged?.Invoke();
        }

        /// <summary>Puts tracks right after the one playing, in the queue as shown and in play order.</summary>
        public void InsertNext(IList<PlexTrack> tracks, Func<PlexTrack, Uri> streamUri, Func<string, string> resolveImage)
        {
            int current = CurrentIndex;
            if (!HasQueue || current < 0)
            {
                Append(tracks, streamUri, resolveImage);
                return;
            }
            int at = current + 1;
            if (_cast != null)
            {
                _tracks.InsertRange(at, tracks);
                _cast.InsertNext(tracks);
                StateChanged?.Invoke();
                return;
            }
            if (_own)
            {
                lock (_gate)
                {
                    _tracks.InsertRange(at, tracks);
                    for (int i = 0; i < _order.Count; i++) if (_order[i] >= at) _order[i] += tracks.Count;
                    _order.InsertRange(_at + 1, Enumerable.Range(at, tracks.Count));
                }
            }
            else
            {
                var items = tracks.Select(t => ToItem(t, streamUri)).ToList();
                for (int i = 0; i < items.Count; i++) _list.Items.Insert(at + i, items[i]);
                _tracks.InsertRange(at, tracks);
                if (_list.ShuffleEnabled)
                {
                    // Shuffled play has its own order: the new tracks go right after the current one there too.
                    var shuffled = _list.ShuffledItems.Where(x => !items.Contains(x)).ToList();
                    int pos = shuffled.IndexOf(_list.CurrentItem);
                    shuffled.InsertRange(pos + 1, items);
                    _list.SetShuffledItems(shuffled);
                }
            }
            StateChanged?.Invoke();
        }

        private MediaPlaybackItem ToItem(PlexTrack track, Func<PlexTrack, Uri> streamUri)
        {
            var item = new MediaPlaybackItem(MediaSource.CreateFromUri(streamUri(track)));
            var props = item.GetDisplayProperties();
            props.Type = MediaPlaybackType.Music;
            props.MusicProperties.Title = track.Title;
            props.MusicProperties.Artist = track.Artist;
            props.MusicProperties.AlbumTitle = track.Album;
            string art = _resolveImage(track.Thumb);
            if (art.Length > 0) props.Thumbnail = RandomAccessStreamReference.CreateFromUri(new Uri(art));
            item.ApplyDisplayProperties(props);
            return item;
        }

        private void List_CurrentItemChanged(MediaPlaybackList sender, CurrentMediaPlaybackItemChangedEventArgs args)
        {
            // "Repeat one": a track that ran to its end is started again instead of advancing.
            if (_repeat == "one" && args.Reason == MediaPlaybackItemChangedReason.EndOfStream && args.OldItem != null)
            {
                int previous = sender.Items.IndexOf(args.OldItem);
                if (previous >= 0 && previous != (int)sender.CurrentItemIndex)
                {
                    sender.MoveTo((uint)previous);
                    return;
                }
            }
            StateChanged?.Invoke();
        }

        // ------------------------------------------ The exclusive-output queue

        /// <summary>Opens the current track, exclusively when it can be. Call with <see cref="_gate"/> held.</summary>
        private void StartCurrent(double atSeconds)
        {
            CloseOutputs();
            _opening++;
            var track = CurrentTrack;
            if (track == null) return;
            _ownPlaying = true;

            // Converted tracks arrive as FLAC too; for AirPlay everything does.
            bool flac = track.Container == "flac" || track.NeedsConversion;
            if (_airPlay != null)
            {
                _lastOutputError = "";
                var engine = new ExclusiveOutput { ContinuesStream = _airPlayContinues };
                _airPlayContinues = false;
                _engine = engine;
                engine.Changed += () => StateChanged?.Invoke();
                engine.Finished += outcome => OnUi(() => EngineFinished(engine, outcome));
                engine.Start(PlexClient.Instance.AirPlayStreamUri(track), atSeconds);
            }
            else if (flac && ExclusiveOutput.Active && !_notExclusive.Contains(track.RatingKey))
            {
                _lastOutputError = "";
                var engine = new ExclusiveOutput();
                _engine = engine;
                engine.Changed += () => StateChanged?.Invoke();
                engine.Finished += outcome => OnUi(() => EngineFinished(engine, outcome));
                engine.Start(_streamUri(track), atSeconds);
            }
            else if (flac && Eq.Active != null)
            {
                _viaMediaPlayer = true;
                var uri = _streamUri(track);
                var ignored = OpenWithEqAsync(_opening, uri, atSeconds);
            }
            else
            {
                _viaMediaPlayer = true;
                _player.Source = MediaSource.CreateFromUri(_streamUri(track));
                if (atSeconds > 0) _player.PlaybackSession.Position = TimeSpan.FromSeconds(atSeconds);
                _player.Play();
            }
            UpdateSystemControls();
            StateChanged?.Invoke();
        }

        /// <summary>Opens a FLAC track through <see cref="EqFlacSource"/>; plays it plainly if that fails.</summary>
        private async System.Threading.Tasks.Task OpenWithEqAsync(int opening, Uri uri, double atSeconds)
        {
            MediaSource media;
            EqFlacSource source = null;
            try { source = await EqFlacSource.OpenAsync(uri); media = source.Media; }
            catch { media = MediaSource.CreateFromUri(uri); }
            lock (_gate)
            {
                if (opening != _opening || !_viaMediaPlayer) { source?.Dispose(); return; }
                _eqSource = source;
                _player.Source = media;
                if (atSeconds > 0) _player.PlaybackSession.Position = TimeSpan.FromSeconds(atSeconds);
                if (_ownPlaying) _player.Play();
            }
            StateChanged?.Invoke();
        }

        private void CloseOutputs()
        {
            _engine?.Dispose();
            _engine = null;
            _eqSource?.Dispose();
            _eqSource = null;
            if (_viaMediaPlayer)
            {
                _player.Pause();
                _player.Source = null;
                _viaMediaPlayer = false;
            }
            _resumeAt = -1;
        }

        private void EngineFinished(ExclusiveOutput engine, ExclusiveOutput.Outcome outcome)
        {
            lock (_gate)
            {
                if (engine != _engine) return;
                if (outcome == ExclusiveOutput.Outcome.Ended)
                {
                    _airPlayContinues = _airPlay != null;   // the receiver still plays the last 2 s: no flush
                    Advance(true);
                }
                else if (outcome == ExclusiveOutput.Outcome.CouldNotStart && !engine.ViaLdacCast && !engine.ViaAirPlay)
                {
                    // Not a format the device takes, or the device is busy: this track goes through Windows.
                    _lastOutputError = engine.Error;
                    var track = CurrentTrack;
                    if (track != null) _notExclusive.Add(track.RatingKey);
                    StartCurrent(0);
                }
                else
                {
                    // The device went away mid-track, as when a DAC is unplugged, or LdacCast is not
                    // there: stop, rather than play out of the laptop's speakers.
                    _lastOutputError = engine.Error;
                    double position = engine.PositionSec;
                    CloseOutputs();
                    _resumeAt = position;
                    _ownPlaying = false;
                    UpdateSystemControls();
                    StateChanged?.Invoke();
                }
            }
        }

        /// <param name="ended">True when the track ran out, false when the user asked for the next one.</param>
        private void Advance(bool ended)
        {
            if (ended && _repeat == "one") { StartCurrent(0); return; }
            if (_at + 1 < _order.Count) { _at++; StartCurrent(0); return; }
            if (!ended || _repeat == "all") { _at = 0; StartCurrent(0); return; }

            // The end of the queue: stay on the last track, stopped.
            CloseOutputs();
            _resumeAt = 0;
            _ownPlaying = false;
            UpdateSystemControls();
            StateChanged?.Invoke();
        }

        /// <summary>What the lock screen and the media keys show while the queue is run from here.</summary>
        private void UpdateSystemControls()
        {
            try
            {
                var controls = _player.SystemMediaTransportControls;
                var track = CurrentTrack;
                controls.IsEnabled = track != null;
                if (track == null) return;
                controls.IsPlayEnabled = controls.IsPauseEnabled = controls.IsNextEnabled = controls.IsPreviousEnabled = true;
                controls.PlaybackStatus = (_cast != null ? _cast.IsPlaying : _ownPlaying) ? MediaPlaybackStatus.Playing : MediaPlaybackStatus.Paused;
                var display = controls.DisplayUpdater;
                display.Type = MediaPlaybackType.Music;
                display.MusicProperties.Title = track.Title;
                display.MusicProperties.Artist = track.Artist;
                display.MusicProperties.AlbumTitle = track.Album;
                string art = _resolveImage(track.Thumb);
                display.Thumbnail = art.Length > 0 ? RandomAccessStreamReference.CreateFromUri(new Uri(art)) : null;
                display.Update();
            }
            catch { }
        }

        // ------------------------------------------------------------ Controls

        /// <summary>Takes a track out of the queue. Removing the one playing goes on to the next (or stops at the end).</summary>
        public void RemoveAt(int index)
        {
            if (!HasQueue || index < 0 || index >= _tracks.Count) return;
            if (_tracks.Count == 1) { Clear(); return; }
            if (_cast != null)
            {
                var track = _tracks[index];
                if (index == CurrentIndex) _cast.Jump(1);
                _tracks.RemoveAt(index);
                _cast.Remove(track);
                StateChanged?.Invoke();
                return;
            }
            if (_own)
            {
                lock (_gate)
                {
                    bool wasCurrent = index == CurrentIndex;
                    bool playing = _ownPlaying;
                    int pos = _order.IndexOf(index);
                    _tracks.RemoveAt(index);
                    _order.RemoveAt(pos);
                    for (int i = 0; i < _order.Count; i++) if (_order[i] > index) _order[i]--;
                    if (pos < _at) _at--;
                    if (wasCurrent)
                    {
                        bool atEnd = _at >= _order.Count;
                        if (atEnd) _at = _order.Count - 1;
                        StartCurrent(0);
                        if (atEnd || !playing) PlayPause();
                        return;
                    }
                }
                StateChanged?.Invoke();
                return;
            }
            if (index == CurrentIndex)
            {
                // Step off the track first; the list cannot drop the item it is playing.
                var order = PlayOrder();
                int pos = order.IndexOf(_list.Items[index]);
                bool atEnd = pos == order.Count - 1;
                var next = order[atEnd ? pos - 1 : pos + 1];
                _list.MoveTo((uint)_list.Items.IndexOf(next));
                if (atEnd) _player.Pause();
            }
            var shuffled = _list.ShuffleEnabled ? _list.ShuffledItems.ToList() : null;
            var item = _list.Items[index];
            _list.Items.RemoveAt(index);
            _tracks.RemoveAt(index);
            if (shuffled != null) { shuffled.Remove(item); _list.SetShuffledItems(shuffled); }
            StateChanged?.Invoke();
        }

        /// <summary>Moves a track in the queue as shown; without shuffle the play order follows it. Playback goes on.</summary>
        public void Move(int from, int to)
        {
            if (!HasQueue || from < 0 || to < 0 || from >= _tracks.Count || to >= _tracks.Count || from == to) return;
            int current = CurrentIndex;
            int Moved(int k) => k == from ? to : from < to && k > from && k <= to ? k - 1 : from > to && k >= to && k < from ? k + 1 : k;
            if (_cast != null)
            {
                var track = _tracks[from];
                _tracks.RemoveAt(from);
                _tracks.Insert(to, track);
                if (!_castShuffle) _cast.Move(track, to + 1 < _tracks.Count ? _tracks[to + 1] : null);
                StateChanged?.Invoke();
                return;
            }
            if (_own)
            {
                lock (_gate)
                {
                    var track = _tracks[from];
                    _tracks.RemoveAt(from);
                    _tracks.Insert(to, track);
                    if (_ownShuffle) _order = _order.Select(Moved).ToList();
                    else { _order = Enumerable.Range(0, _tracks.Count).ToList(); if (current >= 0) _at = Moved(current); }
                }
                StateChanged?.Invoke();
                return;
            }
            var shuffled = _list.ShuffleEnabled ? _list.ShuffledItems.ToList() : null;
            // The playing item cannot leave the list, so when it is the one moving, its neighbours move round it.
            if (from == current)
            {
                if (from < to) for (int k = from + 1; k <= to; k++) MoveListItem(k, k - 1);
                else for (int k = from - 1; k >= to; k--) MoveListItem(k, k + 1);
            }
            else MoveListItem(from, to);
            if (shuffled != null) _list.SetShuffledItems(shuffled);
            StateChanged?.Invoke();
        }

        private void MoveListItem(int from, int to)
        {
            var item = _list.Items[from];
            var track = _tracks[from];
            _list.Items.RemoveAt(from);
            _tracks.RemoveAt(from);
            _list.Items.Insert(to, item);
            _tracks.Insert(to, track);
        }

        private List<MediaPlaybackItem> PlayOrder() => _list.ShuffleEnabled ? _list.ShuffledItems.ToList() : _list.Items.ToList();

        public void Clear()
        {
            if (_cast != null)
            {
                _cast.Clear();
                _tracks.Clear();
                StateChanged?.Invoke();
                return;
            }
            lock (_gate)
            {
                if (_own)
                {
                    CloseOutputs();
                    _own = false;
                    _ownPlaying = false;
                    _order = new List<int>();
                    _at = -1;
                    try { _player.SystemMediaTransportControls.IsEnabled = false; } catch { }
                }
            }
            _restoreAt = -1;
            _player.Pause();
            _player.Source = null;
            if (_list != null) _list.CurrentItemChanged -= List_CurrentItemChanged;
            _list = null;
            _tracks.Clear();
            StateChanged?.Invoke();
        }

        public void PlayPause()
        {
            if (!HasQueue) return;
            int press = ++_presses;
            if (_cast != null)
            {
                _cast.PlayPause();
                UpdateSystemControls();
                StateChanged?.Invoke();
                return;
            }
            if (_own)
            {
                lock (_gate)
                {
                    if (_ownPlaying)
                    {
                        _engine?.Pause();
                        if (_viaMediaPlayer) _player.Pause();
                        _ownPlaying = false;
                    }
                    else if (_engine != null) { _engine.Resume(); _ownPlaying = true; }
                    else if (_viaMediaPlayer)
                    {
                        double at = PositionSec;
                        _player.Play();
                        _ownPlaying = true;
                        EnsureResumed(press, at);
                    }
                    else StartCurrent(Math.Max(0, _resumeAt));
                    UpdateSystemControls();
                }
                StateChanged?.Invoke();
                return;
            }
            if (IsPlaying) { _player.Pause(); return; }
            double position = PositionSec;
            _player.Play();
            EnsureResumed(press, position);
        }

        private int _presses;   // play/pause presses, so a check for a resume is dropped once the user pauses again

        /// <summary>
        /// A pause left long enough, as with the phone locked, can leave the media player holding a
        /// stream that is gone: Windows closes a paused source while the app is suspended, and the
        /// server drops an idle connection. Play then does nothing. If the track has not started
        /// shortly after a resume, it is opened again where it was.
        /// </summary>
        private async void EnsureResumed(int press, double position)
        {
            await Task.Delay(2500);
            if (press != _presses) return;
            var state = _player.PlaybackSession.PlaybackState;
            if (state == MediaPlaybackState.Playing || state == MediaPlaybackState.Opening || state == MediaPlaybackState.Buffering) return;
            if (_own)
            {
                lock (_gate)
                {
                    if (!_ownPlaying || !_viaMediaPlayer) return;
                    StartCurrent(position);
                }
                return;
            }
            if (_list == null) return;
            await ReopenListAsync((int)_list.CurrentItemIndex, position, 0);
        }

        public void Next()
        {
            if (_cast != null) { _cast.Jump(1); return; }
            if (_own) { lock (_gate) if (_tracks.Count > 0) Advance(false); return; }
            _list?.MoveNext();
        }

        /// <summary>Restarts the track when more than a few seconds in, otherwise goes to the previous one.</summary>
        public void Previous()
        {
            if (!HasQueue) return;
            if (PositionSec > 4) { Seek(0); return; }
            if (_cast != null) { _cast.Jump(-1); return; }
            if (_own)
            {
                lock (_gate)
                {
                    if (_at > 0) { _at--; StartCurrent(0); }
                    else Seek(0);
                }
                return;
            }
            _list.MovePrevious();
        }

        public void JumpTo(int index)
        {
            if (!HasQueue || index < 0 || index >= _tracks.Count) return;
            if (_cast != null)
            {
                if (!_cast.JumpTo(_tracks[index])) CastLoad(index, 0, true);
                return;
            }
            if (_own)
            {
                lock (_gate)
                {
                    int at = _order.IndexOf(index);
                    if (at < 0) return;
                    _at = at;
                    StartCurrent(0);
                }
                return;
            }
            _list.MoveTo((uint)index);
            _player.Play();
        }

        /// <summary>
        /// Releases the output stream, lets the device go idle, then restarts the current track so the audio
        /// engine re-reads a newly written device format. This is how a format change is applied on the phone
        /// without unplugging the device — a fresh stream after an idle gap picks up the stored format.
        /// Returns false when nothing is playing to restart.
        /// </summary>
        public async Task<bool> ReapplyFormatAsync(int idleGapMs = 1500)
        {
            if (_cast != null || _own || _list == null) return false;      // exclusive path is not used on the phone
            return await ReopenListAsync((int)_list.CurrentItemIndex, _player.PlaybackSession.Position.TotalSeconds, idleGapMs);
        }

        /// <summary>Drops the list's stream and opens it again at <paramref name="index"/>, <paramref name="position"/>.</summary>
        private async Task<bool> ReopenListAsync(int index, double position, int idleGapMs)
        {
            lock (_gate)
            {
                if (_list == null) return false;
                _player.Pause();
                _player.Source = null;                    // drop the stream so the device deactivates
            }
            if (idleGapMs > 0) await Task.Delay(idleGapMs);
            lock (_gate)
            {
                if (_list == null) return false;
                _player.Source = _list;
                if (index >= 0 && index < _list.Items.Count) _list.MoveTo((uint)index);
                _player.Play();
            }
            // Seek back to where it was, once the restarted item is open enough to accept it.
            var track = CurrentTrack;
            bool canSeek = !(track != null && track.NeedsConversion && DownloadStore.Instance.LocalFile(track.RatingKey) == null);
            if (canSeek && position > 1)
            {
                await Task.Delay(400);
                lock (_gate) { try { _player.PlaybackSession.Position = TimeSpan.FromSeconds(position); } catch { } }
            }
            StateChanged?.Invoke();
            return true;
        }

        public void Seek(double seconds)
        {
            if (!HasQueue) return;
            seconds = Math.Max(0, seconds);
            if (_cast != null) { _cast.Seek(seconds); return; }
            if (_own)
            {
                lock (_gate)
                {
                    if (_engine != null) _engine.Seek(seconds);
                    else if (_viaMediaPlayer) SeekPlayer(seconds);
                    else _resumeAt = seconds;
                }
                StateChanged?.Invoke();
                return;
            }
            SeekPlayer(seconds);
        }

        /// <summary>
        /// A converted track comes from the server as an endless stream with no positions in it. The media player
        /// claims it can seek one, then starts the track over, so the request is dropped instead.
        /// </summary>
        private void SeekPlayer(double seconds)
        {
            var track = CurrentTrack;
            if (track != null && track.NeedsConversion && DownloadStore.Instance.LocalFile(track.RatingKey) == null) return;
            _player.PlaybackSession.Position = TimeSpan.FromSeconds(seconds);
        }

        public void SetShuffle(bool enabled)
        {
            if (_cast != null)
            {
                _castShuffle = enabled;
                _cast.SetShuffle(enabled, _tracks);
                StateChanged?.Invoke();
                return;
            }
            if (_own)
            {
                lock (_gate)
                {
                    int current = _at >= 0 && _at < _order.Count ? _order[_at] : -1;
                    _ownShuffle = enabled;
                    var rest = Enumerable.Range(0, _tracks.Count).Where(i => i != current).ToList();
                    if (enabled)
                    {
                        var random = new Random();
                        rest = rest.OrderBy(i => random.Next()).ToList();
                        // The playing track stays first; the others follow in a new order.
                        _order = current >= 0 ? new[] { current }.Concat(rest).ToList() : rest;
                        _at = current >= 0 ? 0 : -1;
                    }
                    else
                    {
                        _order = Enumerable.Range(0, _tracks.Count).ToList();
                        _at = current;
                    }
                }
            }
            else if (_list != null) _list.ShuffleEnabled = enabled;
            StateChanged?.Invoke();
        }

        /// <param name="mode">off, all or one.</param>
        public void SetRepeat(string mode)
        {
            _repeat = mode;
            _cast?.SetRepeat(mode);
            if (_list != null) _list.AutoRepeatEnabled = mode == "all";
            StateChanged?.Invoke();
        }

        // ------------------------------------------------------------ Casting

        public bool IsCasting => _cast != null || _airPlay != null;
        public string CastDeviceName => _cast?.Device.Name ?? _airPlay?.Device.Name ?? "";
        public double CastVolume => _cast?.Volume ?? _airPlay?.Volume ?? -1;

        public void SetCastVolume(double level)
        {
            _cast?.SetVolume(level);
            var airPlay = _airPlay;
            if (airPlay != null) { var ignored = Task.Run(() => airPlay.SetVolumeAsync(level)); }
        }

        // Where a new AirPlay session starts: low, since the speaker's own level is unknown.
        private const double AirPlayStartVolume = 0.3;

        /// <summary>
        /// Moves playback to an AirPlay receiver: this phone keeps running the queue and sends the
        /// sound there, from the current track and position. Returns why it failed, or null.
        /// </summary>
        public async Task<string> AirPlayToAsync(AirPlay.AirPlayDevice device)
        {
            if (_airPlay != null && _airPlay.Device.Id == device.Id) return null;
            if (_cast != null) await StopCastingAsync(false);
            else if (_airPlay != null) await StopAirPlayAsync(false, "");

            AirPlay.RaopSession session;
            try { session = await Task.Run(() => AirPlay.RaopSession.ConnectAsync(device, AirPlayStartVolume)); }
            catch (Exception ex) { return $"Could not connect to {device.Name}: {ex.Message}"; }

            var tracks = _tracks.ToList();
            int index = CurrentIndex;
            double position = PositionSec;
            bool playing = IsPlaying;
            Clear();
            _castNote = "";
            session.Ended += reason => OnUi(() => { if (_airPlay == session) { var ignored = StopAirPlayAsync(true, reason); } });
            _airPlay = session;
            ExclusiveOutput.AirPlayTarget = session;
            if (tracks.Count > 0 && _streamUri != null)
            {
                Play(tracks, Math.Max(0, index), _streamUri, _resolveImage);
                if (position > 1) Seek(position);
                if (!playing && IsPlaying) PlayPause();
            }
            StateChanged?.Invoke();
            return null;
        }

        /// <summary>Brings the sound back to the phone, paused where it was.</summary>
        private async Task StopAirPlayAsync(bool lost, string reason)
        {
            var session = _airPlay;
            if (session == null) return;
            var tracks = _tracks.ToList();
            int index = CurrentIndex;
            double position = PositionSec;
            Clear();                                    // ends the engine before the session goes
            _airPlay = null;
            ExclusiveOutput.AirPlayTarget = null;
            _castNote = lost ? reason : "";
            StateChanged?.Invoke();
            if (!lost) await Task.WhenAny(Task.Run(() => session.StopAsync()), Task.Delay(3000));
            else session.Dispose();
            if (tracks.Count == 0 || _streamUri == null) { StateChanged?.Invoke(); return; }
            try
            {
                Play(tracks, Math.Max(0, index), _streamUri, _resolveImage);
                if (_own) { if (_ownPlaying) PlayPause(); }
                else _player.Pause();
                if (position > 1) Seek(position);
                UpdateSystemControls();
            }
            finally
            {
                StateChanged?.Invoke();
            }
        }

        /// <summary>
        /// Moves playback to a Cast device: the queue goes to it from the current track and position,
        /// and the phone stops playing. Returns why it failed, or null.
        /// </summary>
        public async Task<string> CastToAsync(Cast.CastDevice device)
        {
            string problem = PlexClient.Instance.CastProblem();
            if (problem != null) return problem;
            if (_cast != null)
            {
                if (_cast.Device.Id == device.Id) return null;
                await StopCastingAsync(false);
            }

            Cast.CastPlayer cast;
            try { cast = await Cast.CastPlayer.ConnectAsync(device, PlexClient.Instance.CastMedia); }
            catch (Exception ex) { return $"Could not connect to {device.Name}: {ex.Message}"; }

            // Take the queue over from the phone's own playback.
            var tracks = _tracks.ToList();
            int index = CurrentIndex;
            double position = PositionSec;
            bool playing = IsPlaying || index < 0;
            Clear();
            _tracks.AddRange(tracks);
            _player.CommandManager.IsEnabled = false;   // the lock-screen controls are driven from here
            _castNote = "";
            _castShuffle = false;
            cast.Changed += () => StateChanged?.Invoke();
            cast.Restart += () => OnUi(() => { if (_cast == cast) CastLoad(Math.Max(0, CurrentIndex), 0, true); });
            cast.Ended += reason => OnUi(() => { if (_cast == cast) { var ignored = StopCastingAsync(true, reason); } });
            _cast = cast;
            if (_tracks.Count > 0) CastLoad(Math.Max(0, index), position, playing);
            UpdateSystemControls();
            StateChanged?.Invoke();
            return null;
        }

        /// <summary>Hands the queue to the TV from <paramref name="index"/> (in the queue as shown).</summary>
        private void CastLoad(int index, double position, bool play)
        {
            var cast = _cast;
            if (cast == null || _tracks.Count == 0) return;
            index = Math.Max(0, Math.Min(index, _tracks.Count - 1));
            var tracks = _tracks.ToList();
            var ignored = Task.Run(async () =>
            {
                try { await cast.LoadAsync(tracks, index, position, play, _repeat); }
                catch (Exception) { }
                StateChanged?.Invoke();
            });
            StateChanged?.Invoke();
        }

        /// <summary>Brings playback back to the phone, paused at the track and position the TV was at.</summary>
        public async Task StopCastingAsync(bool lost = false, string reason = "")
        {
            if (_airPlay != null) { await StopAirPlayAsync(lost, reason); return; }
            var cast = _cast;
            if (cast == null) return;
            int index = CurrentIndex;
            double position = cast.PositionSec;
            _cast = null;
            _castNote = lost ? reason : "";
            _player.CommandManager.IsEnabled = true;
            var tracks = _tracks.ToList();
            _tracks.Clear();
            StateChanged?.Invoke();                     // the screen leaves the cast state right away
            if (!lost)
            {
                // The TV is told to stop without holding up the phone; a TV that went away is no reason to wait.
                var stop = cast.StopAsync();
                await Task.WhenAny(stop, Task.Delay(3000));
            }
            if (tracks.Count == 0 || _streamUri == null) { StateChanged?.Invoke(); return; }
            try
            {
                // Rebuilt for the phone, then left paused where the TV was.
                Play(tracks, Math.Max(0, index), _streamUri, _resolveImage);
                if (_own) { if (_ownPlaying) PlayPause(); }
                else _player.Pause();
                if (position > 1) Seek(position);
                UpdateSystemControls();
            }
            finally
            {
                StateChanged?.Invoke();
            }
        }

        /// <summary>After the phone wakes: the TV went on alone, so join it again if the link dropped.</summary>
        public void ResumeCast() => _cast?.EnsureConnected();

        public Player Snapshot()
        {
            var session = _player.PlaybackSession;
            var track = CurrentTrack;
            var player = new Player
            {
                RepeatMode = _repeat,
                ShuffleEnabled = _cast != null ? _castShuffle : _own ? _ownShuffle : _list?.ShuffleEnabled ?? false
            };
            var cast = _cast;
            if (cast != null)
            {
                string state = cast.Reconnecting ? "reconnecting" : cast.Error.Length > 0 ? cast.Error : cast.IsBuffering ? "loading" : cast.Note;
                player.CastText = "Casting to " + cast.Device.Name + (state.Length > 0 ? " \u00B7 " + state : "");
            }
            else if (_airPlay != null) player.CastText = "AirPlay to " + _airPlay.Device.Name;
            else if (_castNote.Length > 0) player.CastText = _castNote;
            if (track == null) return player;
            if (cast != null)
            {
                player.IsPlaying = cast.IsPlaying;
                player.State = player.IsPlaying ? "playing" : "paused";
                player.Title = track.Title;
                player.Artist = track.Artist;
                player.Album = track.Album;
                player.ImageUrl = _resolveImage(track.Thumb);
                player.Uri = track.RatingKey;
                player.Format = track.Container == "dca" ? "DTS" : track.Container.ToUpperInvariant();
                if (track.Quality.Length > 0) player.Format += " \u00B7 " + track.Quality;
                player.ElapsedTime = cast.PositionSec;
                player.Duration = cast.DurationSec > 0 ? cast.DurationSec : track.DurationSec;
                return player;
            }

            var engine = _engine;
            if (_own)
                player.IsPlaying = _ownPlaying;
            else
                player.IsPlaying = session.PlaybackState == MediaPlaybackState.Playing
                    || session.PlaybackState == MediaPlaybackState.Opening
                    || session.PlaybackState == MediaPlaybackState.Buffering;
            player.State = player.IsPlaying ? "playing" : "paused";
            player.Title = track.Title;
            player.Artist = track.Artist;
            player.Album = track.Album;
            player.ImageUrl = _resolveImage(track.Thumb);
            player.Uri = track.RatingKey;
            player.Format = track.Container == "dca" ? "DTS" : track.Container.ToUpperInvariant();
            if (track.Quality.Length > 0) player.Format += " · " + track.Quality;
            if (track.SampleRate == 0 && _qualityAsked != track)
            {
                _qualityAsked = track;
                var ignored = LoadQualityAsync(track);
            }
            player.Converted = track.NeedsConversion;
            player.Downloaded = track.Downloaded;
            player.ElapsedTime = PositionSec;
            double natural = engine != null ? engine.DurationSec : _own && !_viaMediaPlayer ? 0 : session.NaturalDuration.TotalSeconds;
            player.Duration = natural > 0 ? natural : track.DurationSec;
            // LDAC: what the headphones get once the engine reports it, else what is sent to it
            if (engine != null && engine.ViaLdacCast && engine.LinkText.Length > 0) player.ExclusiveFormat = engine.LinkText;
            else if (engine != null && engine.FormatText.Length > 0) player.ExclusiveFormat = engine.FormatText;
            else if (_own && (_notExclusive.Contains(track.RatingKey) || (!_ownPlaying && _lastOutputError.Length > 0)))
                player.ExclusiveNote = _lastOutputError;
            var eq = Eq.Active;
            if (eq != null && (_engine != null || _eqSource != null)) player.EqName = eq.Name;
            return player;
        }
    }
}
