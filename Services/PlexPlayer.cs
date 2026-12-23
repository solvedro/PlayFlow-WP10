using System;
using System.Collections.Generic;
using PlxFlow.Models;
using Windows.Media;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;

namespace PlxFlow.Services
{
    /// <summary>
    /// Plays a queue of tracks on this phone. The queue lives here, not on the server.
    /// MediaPlaybackList gives background playback, the lock-screen controls and track advance for free.
    /// </summary>
    public sealed class PlexPlayer
    {
        public static PlexPlayer Instance { get; } = new PlexPlayer();

        private readonly MediaPlayer _player = new MediaPlayer { AutoPlay = false };
        private readonly List<PlexTrack> _tracks = new List<PlexTrack>();
        private MediaPlaybackList _list;
        private Func<string, string> _resolveImage = thumb => "";
        private string _repeat = "off";

        /// <summary>Raised on a background thread whenever anything in <see cref="Snapshot"/> may have changed.</summary>
        public event Action StateChanged;

        private PlexPlayer()
        {
            _player.AudioCategory = MediaPlayerAudioCategory.Media;
            _player.PlaybackSession.PlaybackStateChanged += (s, e) => StateChanged?.Invoke();
            _player.MediaFailed += (s, e) => StateChanged?.Invoke();
        }

        public IReadOnlyList<PlexTrack> Queue => _tracks;

        public int CurrentIndex
        {
            get
            {
                if (_list == null) return -1;
                uint index = _list.CurrentItemIndex;
                return index < _tracks.Count ? (int)index : -1;
            }
        }

        public PlexTrack CurrentTrack => CurrentIndex >= 0 ? _tracks[CurrentIndex] : null;
        public bool IsPlaying => _player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing;
        public double PositionSec => _player.PlaybackSession.Position.TotalSeconds;

        /// <summary>Replaces the queue and starts playing at <paramref name="startIndex"/>.</summary>
        public void Play(IList<PlexTrack> tracks, int startIndex, Func<PlexTrack, Uri> streamUri, Func<string, string> resolveImage)
        {
            Clear();
            if (tracks.Count == 0) return;
            _resolveImage = resolveImage;

            var list = new MediaPlaybackList
            {
                AutoRepeatEnabled = _repeat == "all",
                MaxPlayedItemsToKeepOpen = 1
            };
            foreach (var track in tracks) list.Items.Add(ToItem(track, streamUri));
            _tracks.AddRange(tracks);
            list.StartingItem = list.Items[Math.Max(0, Math.Min(startIndex, tracks.Count - 1))];
            list.CurrentItemChanged += List_CurrentItemChanged;
            list.ItemFailed += (s, e) => StateChanged?.Invoke();

            _list = list;
            _player.Source = list;
            _player.Play();
            StateChanged?.Invoke();
        }

        /// <summary>Adds tracks to the end of the queue; with nothing queued it starts playing them.</summary>
        public void Append(IList<PlexTrack> tracks, Func<PlexTrack, Uri> streamUri, Func<string, string> resolveImage)
        {
            if (_list == null)
            {
                Play(tracks, 0, streamUri, resolveImage);
                return;
            }
            foreach (var track in tracks) _list.Items.Add(ToItem(track, streamUri));
            _tracks.AddRange(tracks);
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

        public void Clear()
        {
            _player.Pause();
            _player.Source = null;
            if (_list != null) _list.CurrentItemChanged -= List_CurrentItemChanged;
            _list = null;
            _tracks.Clear();
            StateChanged?.Invoke();
        }

        public void PlayPause()
        {
            if (_list == null) return;
            if (IsPlaying) _player.Pause();
            else _player.Play();
        }

        public void Next()
        {
            _list?.MoveNext();
        }

        /// <summary>Restarts the track when more than a few seconds in, otherwise goes to the previous one.</summary>
        public void Previous()
        {
            if (_list == null) return;
            if (PositionSec > 4) Seek(0);
            else _list.MovePrevious();
        }

        public void JumpTo(int index)
        {
            if (_list == null || index < 0 || index >= _tracks.Count) return;
            _list.MoveTo((uint)index);
            _player.Play();
        }

        public void Seek(double seconds)
        {
            if (_list != null) _player.PlaybackSession.Position = TimeSpan.FromSeconds(Math.Max(0, seconds));
        }

        public void SetShuffle(bool enabled)
        {
            if (_list != null) _list.ShuffleEnabled = enabled;
            StateChanged?.Invoke();
        }

        /// <param name="mode">off, all or one.</param>
        public void SetRepeat(string mode)
        {
            _repeat = mode;
            if (_list != null) _list.AutoRepeatEnabled = mode == "all";
            StateChanged?.Invoke();
        }

        public Player Snapshot()
        {
            var session = _player.PlaybackSession;
            var track = CurrentTrack;
            var player = new Player
            {
                RepeatMode = _repeat,
                ShuffleEnabled = _list?.ShuffleEnabled ?? false
            };
            if (track == null) return player;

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
            player.Converted = track.NeedsConversion;
            player.Downloaded = track.Downloaded;
            player.ElapsedTime = session.Position.TotalSeconds;
            double natural = session.NaturalDuration.TotalSeconds;
            player.Duration = natural > 0 ? natural : track.DurationSec;
            return player;
        }
    }
}
