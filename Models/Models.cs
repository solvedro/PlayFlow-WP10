using System.Collections.Generic;
using System.Linq;
using System.ComponentModel;
using Windows.Data.Json;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Media;

namespace PlxFlow.Models
{
    public class AuthResult
    {
        public bool Success { get; set; }
        public string Error { get; set; } = "";
    }

    /// <summary>Tolerant readers for Plex JSON, where numbers and strings are used interchangeably.</summary>
    public static class Json
    {
        public static string Str(JsonObject obj, string name)
        {
            if (obj == null || !obj.ContainsKey(name)) return "";
            var value = obj.GetNamedValue(name);
            switch (value.ValueType)
            {
                case JsonValueType.String: return value.GetString();
                case JsonValueType.Number: return value.GetNumber().ToString("0");
                case JsonValueType.Boolean: return value.GetBoolean() ? "true" : "false";
                default: return "";
            }
        }

        public static int Int(JsonObject obj, string name)
        {
            return double.TryParse(Str(obj, name), out var number) ? (int)number : 0;
        }

        /// <summary>The "coverPoster" address in a Plex item's Image list; empty when there is none.</summary>
        public static string CoverPoster(JsonObject obj) =>
            Objects(obj, "Image").Where(i => Str(i, "type") == "coverPoster").Select(i => Str(i, "url")).FirstOrDefault(u => u.Length > 0) ?? "";

        public static IEnumerable<JsonObject> Objects(JsonObject obj, string name)
        {
            if (obj == null || !obj.ContainsKey(name) || obj.GetNamedValue(name).ValueType != JsonValueType.Array) yield break;
            foreach (var value in obj.GetNamedArray(name))
                if (value.ValueType == JsonValueType.Object) yield return value.GetObject();
        }
    }

    /// <summary>One playable track: what the queue holds.</summary>
    public class PlexTrack
    {
        public string RatingKey { get; set; } = "";
        public string Title { get; set; } = "";
        public string Artist { get; set; } = "";
        public string Album { get; set; } = "";
        /// <summary>The album's and the artist's keys, for "go to album / artist"; empty when unknown.</summary>
        public string AlbumKey { get; set; } = "";
        public string ArtistKey { get; set; } = "";
        public string Thumb { get; set; } = "";
        public int DurationSec { get; set; }
        public int TrackNumber { get; set; }
        /// <summary>Server path of the original audio file, e.g. /library/parts/1/2/file.flac.</summary>
        public string PartKey { get; set; } = "";
        public string Container { get; set; } = "";
        /// <summary>Of the original file, in kbps; 0 when the server did not say.</summary>
        public int Bitrate { get; set; }
        /// <summary>Of the original file. The server only gives these for a single track, so they arrive after playback starts; 0 until then.</summary>
        public int SampleRate { get; set; }
        public int BitDepth { get; set; }

        /// <summary>The file's quality in words: "16-bit / 44.1 kHz · 923 kbps", or as much of it as is known.</summary>
        public string Quality
        {
            get
            {
                var parts = new System.Collections.Generic.List<string>();
                double khz = SampleRate / 1000.0;
                string rate = SampleRate > 0 ? (khz == System.Math.Floor(khz) ? khz.ToString("0") : khz.ToString("0.0")) + " kHz" : "";
                // A bit depth only means something for lossless formats.
                if (BitDepth > 0 && Container != "mp3" && Container != "aac") parts.Add(rate.Length > 0 ? $"{BitDepth}-bit / {rate}" : $"{BitDepth}-bit");
                else if (rate.Length > 0) parts.Add(rate);
                if (Bitrate > 0) parts.Add(Bitrate + " kbps");
                return string.Join(" · ", parts);
            }
        }
        /// <summary>Plays from the copy kept on the phone.</summary>
        public bool Downloaded { get; set; }
        /// <summary>Formats the phone cannot decode are converted to FLAC by the server.</summary>
        public bool NeedsConversion => Container != "flac" && Container != "mp3" && Container != "aac" && Container != "alac";
    }

    /// <summary>Playback state of this phone, in the shape the now-playing UI reads.</summary>
    public class Player
    {
        public string State { get; set; } = "idle";
        public bool IsPlaying { get; set; }
        public string Title { get; set; } = "";
        public string Artist { get; set; } = "";
        public string Album { get; set; } = "";
        public string ImageUrl { get; set; } = "";
        public string Uri { get; set; } = "";
        public string Format { get; set; } = "";
        public bool Converted { get; set; }
        public bool Downloaded { get; set; }
        public double ElapsedTime { get; set; }
        public double Duration { get; set; }
        /// <summary>Set while the track goes straight to the sound device: the format sent, e.g. "24-bit / 96 kHz".</summary>
        public string ExclusiveFormat { get; set; } = "";
        /// <summary>Why a track that could have gone straight to the device did not.</summary>
        public string ExclusiveNote { get; set; } = "";
        /// <summary>The EQ profile applied to this track, when one is.</summary>
        public string EqName { get; set; } = "";
        /// <summary>Set while casting, or right after a cast ended: "Casting to Living room TV · original file".</summary>
        public string CastText { get; set; } = "";
        public string RepeatMode { get; set; } = "off";
        public bool ShuffleEnabled { get; set; }
    }

    public class MediaListItem : INotifyPropertyChanged
    {
        public string Id { get; set; } = "";
        public string Kind { get; set; } = "track"; // album, artist, track, playlist, queue
        public string Title { get; set; } = "";
        public string Subtitle { get; set; } = "";
        public string Detail { get; set; } = "";
        public string ImageUrl { get; set; } = "";
        public string ResolvedImageUrl { get; set; }
        /// <summary>What to hand to PlexClient.PlayMediaAsync to play this item.</summary>
        public string Uri { get; set; } = "";
        public int Year { get; set; }
        public int Duration { get; set; }
        public int TrackNumber { get; set; } = 1;
        public string QueueItemId { get; set; } = "";

        public event PropertyChangedEventHandler PropertyChanged;
        private bool _isCurrent;
        /// <summary>The queue row of the track that is playing.</summary>
        public bool IsCurrent
        {
            get => _isCurrent;
            set
            {
                if (_isCurrent == value) return;
                _isCurrent = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentVisibility)));
            }
        }
        public Visibility CurrentVisibility => _isCurrent ? Visibility.Visible : Visibility.Collapsed;

        private string _downloadState = "";
        /// <summary>For a song: "" when it is only on the server, "pending" while it downloads, "done" on the phone.</summary>
        public string DownloadState
        {
            get => _downloadState;
            set
            {
                if (_downloadState == value) return;
                _downloadState = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DownloadGlyph)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DownloadBrush)));
            }
        }
        /// <summary>Everything but a queue row can be added to the queue.</summary>
        public Visibility QueueVisibility => Kind == "queue" ? Visibility.Collapsed : Visibility.Visible;
        /// <summary>Queue rows have a remove button.</summary>
        public Visibility RemoveVisibility => Kind == "queue" ? Visibility.Visible : Visibility.Collapsed;
        /// <summary>A section heading ("header") or the quiet line under one ("note"), not a playable row.</summary>
        public bool IsHeading => Kind == "header" || Kind == "note";
        /// <summary>A line set like a note that does something when tapped ("Scan a shared playlist").</summary>
        public bool IsAction => Kind == "action";
        public double HeadingSize => Kind == "header" ? 13 : 12;
        public Brush HeadingBrush => Kind == "action" ? (Brush)Application.Current.Resources["AccentBrush"]
            : new SolidColorBrush(Kind == "note" ? Color.FromArgb(255, 110, 110, 110) : Color.FromArgb(255, 160, 160, 160));
        public Thickness HeadingMargin => Kind == "header" ? new Thickness(0, 20, 0, 8) : new Thickness(0, 4, 0, 8);
        public Visibility DownloadVisibility => Kind == "track" || Kind == "queue" ? Visibility.Visible : Visibility.Collapsed;
        // Segoe MDL2: Download, Sync, CheckMark.
        public string DownloadGlyph => _downloadState == "done" ? "\uE73E" : _downloadState == "pending" ? "\uE895" : "\uE896";
        public Brush DownloadBrush => _downloadState == "done"
            ? (Brush)Application.Current.Resources["AccentBrush"]
            : new SolidColorBrush(Color.FromArgb(255, 110, 110, 110));

        public string TrackNumText => TrackNumber > 0 ? TrackNumber.ToString() : "•";
        public string DurationFormatted => Duration <= 0 ? "--:--" : $"{Duration / 60}:{Duration % 60:D2}";
    }
}
