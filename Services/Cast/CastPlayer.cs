using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using PlxFlow.Models;
using Windows.Data.Json;

namespace PlxFlow.Services.Cast
{
    /// <summary>What the receiver is told to play for a track: an address it can reach itself.</summary>
    public sealed class CastMedia
    {
        public string Url = "";
        public string ContentType = "";
        public string Image = "";
        /// <summary>The words for the output line, e.g. "original file" or "converted to MP3".</summary>
        public string Note = "";
    }

    /// <summary>
    /// The play queue run on a Cast receiver. The queue is handed to the TV, which plays it on its
    /// own (also while the phone sleeps); the phone steers it and mirrors its state.
    /// Receiver queue items are matched back to tracks by their stream address.
    /// </summary>
    public sealed class CastPlayer
    {
        private const int Chunk = 25;   // items per message, well under the 64 KB message limit

        private readonly object _gate = new object();
        private readonly Func<PlexTrack, CastMedia> _mediaFor;
        private readonly Dictionary<PlexTrack, CastMedia> _media = new Dictionary<PlexTrack, CastMedia>();
        private readonly Dictionary<string, PlexTrack> _byUrl = new Dictionary<string, PlexTrack>();
        private List<int> _ids = new List<int>();                                   // receiver queue, in its order
        private readonly Dictionary<int, PlexTrack> _itemTrack = new Dictionary<int, PlexTrack>();
        private CastSession _session;
        private int _mediaSessionId;
        private string _state = "IDLE";
        private double _time;
        private DateTime _timeAt = DateTime.UtcNow;
        private double _duration;
        private int _currentItemId;
        private PlexTrack _current;
        private bool _loading;
        private bool _stopping;
        private bool _refreshing, _refreshAgain;

        public CastDevice Device { get; }
        /// <summary>Why the last track or command failed on the TV; empty when all is well.</summary>
        public string Error { get; private set; } = "";
        public bool Reconnecting { get; private set; }

        /// <summary>Anything in the state may have changed (on a background thread).</summary>
        public event Action Changed;
        /// <summary>The cast is over without the user ending it: the reason.</summary>
        public event Action<string> Ended;

        private CastPlayer(CastDevice device, Func<PlexTrack, CastMedia> mediaFor)
        {
            Device = device;
            _mediaFor = mediaFor;
        }

        public static async Task<CastPlayer> ConnectAsync(CastDevice device, Func<PlexTrack, CastMedia> mediaFor)
        {
            var player = new CastPlayer(device, mediaFor);
            player.Attach(await CastSession.ConnectAsync(device, false));
            return player;
        }

        private void Attach(CastSession session)
        {
            session.MediaStatus += status => OnStatus(session, status);
            session.QueueChanged += () => { var ignored = RefreshQueueAsync(); };
            session.Closed += reason => OnClosed(session, reason);
            lock (_gate) _session = session;
        }

        // ------------------------------------------------------------ State

        public PlexTrack CurrentTrack { get { lock (_gate) return _current; } }

        public bool IsPlaying
        {
            get { lock (_gate) return _loading || _state == "PLAYING" || _state == "BUFFERING" || _state == "LOADING"; }
        }

        public bool IsBuffering { get { lock (_gate) return _loading || _state == "BUFFERING" || _state == "LOADING"; } }

        public double PositionSec
        {
            get
            {
                lock (_gate)
                {
                    double at = _state == "PLAYING" ? _time + (DateTime.UtcNow - _timeAt).TotalSeconds : _time;
                    return _duration > 0 ? Math.Min(at, _duration) : at;
                }
            }
        }

        public double DurationSec { get { lock (_gate) return _duration; } }

        /// <summary>How the current track reaches the TV, e.g. "original file".</summary>
        public string Note
        {
            get { lock (_gate) return _current != null && _media.TryGetValue(_current, out var m) ? m.Note : ""; }
        }

        private void OnStatus(CastSession from, JsonObject status)
        {
            bool queueChanged = false;
            lock (_gate)
            {
                if (from != _session) return;
                if (status == null)
                {
                    // No media session: nothing loaded, or the queue was stopped.
                    if (!_loading) { _mediaSessionId = 0; _state = "IDLE"; }
                }
                else
                {
                    _mediaSessionId = (int)status.GetNamedNumber("mediaSessionId", _mediaSessionId);
                    string state = CastSession.Json(status, "playerState");
                    if (state.Length > 0) { _state = state; if (state != "IDLE") _loading = false; }
                    if (status.ContainsKey("currentTime")) { _time = status.GetNamedNumber("currentTime", 0); _timeAt = DateTime.UtcNow; }
                    var media = status.GetNamedObject("media", null);
                    if (media != null && media.ContainsKey("duration") && media.GetNamedValue("duration").ValueType == JsonValueType.Number)
                        _duration = media.GetNamedNumber("duration", 0);
                    int itemId = (int)status.GetNamedNumber("currentItemId", 0);
                    if (itemId != 0 && itemId != _currentItemId) { _currentItemId = itemId; _duration = media != null ? _duration : 0; }

                    PlexTrack track = null;
                    string contentId = CastSession.Json(media, "contentId");
                    if (contentId.Length > 0) _byUrl.TryGetValue(contentId, out track);
                    if (track == null && _currentItemId != 0) _itemTrack.TryGetValue(_currentItemId, out track);
                    if (track != null && track != _current) { _current = track; Error = ""; if (media == null) _duration = 0; }
                    if (track != null && itemId != 0) _itemTrack[itemId] = track;

                    foreach (var item in Objects(status, "items")) queueChanged |= Learn(item);

                    string idle = CastSession.Json(status, "idleReason");
                    if (_state == "IDLE" && idle == "ERROR") { Error = "The TV could not play this track"; _loading = false; }
                    if (_state == "IDLE" && idle == "FINISHED" && itemId == 0) { _time = 0; _loading = false; }   // the end of the queue
                }
            }
            Changed?.Invoke();
        }

        /// <summary>Records which track a receiver item is; true when it was not known.</summary>
        private bool Learn(JsonObject item)
        {
            int id = (int)item.GetNamedNumber("itemId", 0);
            string url = CastSession.Json(item.GetNamedObject("media", null), "contentId");
            if (id == 0 || url.Length == 0 || !_byUrl.TryGetValue(url, out var track)) return false;
            bool known = _itemTrack.ContainsKey(id);
            _itemTrack[id] = track;
            return !known;
        }

        private static IEnumerable<JsonObject> Objects(JsonObject obj, string name)
        {
            var array = obj?.GetNamedArray(name, null);
            if (array == null) yield break;
            foreach (var value in array) if (value.ValueType == JsonValueType.Object) yield return value.GetObject();
        }

        // ------------------------------------------------------------ The queue

        private JsonObject Item(PlexTrack track)
        {
            CastMedia media;
            lock (_gate)
            {
                if (!_media.TryGetValue(track, out media))
                {
                    media = _mediaFor(track);
                    _media[track] = media;
                    _byUrl[media.Url] = track;
                }
            }
            var metadata = new JsonObject
            {
                ["metadataType"] = JsonValue.CreateNumberValue(3),     // music track
                ["title"] = JsonValue.CreateStringValue(track.Title ?? ""),
                ["artist"] = JsonValue.CreateStringValue(track.Artist ?? ""),
                ["albumName"] = JsonValue.CreateStringValue(track.Album ?? "")
            };
            if (track.TrackNumber > 0) metadata["trackNumber"] = JsonValue.CreateNumberValue(track.TrackNumber);
            if (media.Image.Length > 0)
                metadata["images"] = new JsonArray { new JsonObject { ["url"] = JsonValue.CreateStringValue(media.Image) } };
            var info = new JsonObject
            {
                ["contentId"] = JsonValue.CreateStringValue(media.Url),
                ["contentUrl"] = JsonValue.CreateStringValue(media.Url),
                ["contentType"] = JsonValue.CreateStringValue(media.ContentType),
                ["streamType"] = JsonValue.CreateStringValue("BUFFERED"),
                ["metadata"] = metadata
            };
            if (track.DurationSec > 0) info["duration"] = JsonValue.CreateNumberValue(track.DurationSec);
            return new JsonObject
            {
                ["media"] = info,
                ["autoplay"] = JsonValue.CreateBooleanValue(true),
                ["preloadTime"] = JsonValue.CreateNumberValue(10)
            };
        }

        private static JsonArray Items(IEnumerable<JsonObject> items)
        {
            var array = new JsonArray();
            foreach (var item in items) array.Add(item);
            return array;
        }

        private static string RepeatMode(string mode) => mode == "one" ? "REPEAT_SINGLE" : mode == "all" ? "REPEAT_ALL" : "REPEAT_OFF";

        /// <summary>
        /// Hands <paramref name="tracks"/> (in play order) to the TV and starts at <paramref name="start"/>,
        /// <paramref name="position"/> seconds in. Long queues go in parts, the start first.
        /// </summary>
        public async Task LoadAsync(IList<PlexTrack> tracks, int start, double position, bool play, string repeat)
        {
            if (tracks.Count == 0) return;
            start = Math.Max(0, Math.Min(start, tracks.Count - 1));
            var session = Session;
            lock (_gate)
            {
                _loading = true;
                _current = tracks[start];
                _time = position; _timeAt = DateTime.UtcNow;
                _duration = 0;
                _currentItemId = 0;
                _ids = new List<int>();
                _itemTrack.Clear();
                Error = "";
            }
            Changed?.Invoke();

            int end = Math.Min(tracks.Count, start + Chunk);
            var load = CastSession.Message("QUEUE_LOAD");
            load["items"] = Items(tracks.Skip(start).Take(end - start).Select(Item));
            load["startIndex"] = JsonValue.CreateNumberValue(0);
            load["repeatMode"] = JsonValue.CreateStringValue(RepeatMode(repeat));
            if (position > 0) load["currentTime"] = JsonValue.CreateNumberValue(position);
            var answer = await session.MediaAsync(load, 20000);
            string type = CastSession.Json(answer, "type");
            if (answer == null || type != "MEDIA_STATUS")
            {
                lock (_gate)
                {
                    _loading = false;
                    Error = answer == null ? Device.Name + " did not answer" : "The TV could not play this track";
                }
                Changed?.Invoke();
                return;
            }
            if (!play) Command("PAUSE");

            // The rest of the queue: what follows at the end, then what came before in front.
            for (int at = end; at < tracks.Count; at += Chunk)
                await InsertAsync(tracks.Skip(at).Take(Chunk).ToList(), 0);
            if (start > 0)
            {
                await RefreshQueueAsync();
                int first;
                lock (_gate) first = _ids.FirstOrDefault(id => _itemTrack.TryGetValue(id, out var t) && t == tracks[start]);
                if (first != 0)
                    for (int at = 0; at < start; at += Chunk)
                        await InsertAsync(tracks.Skip(at).Take(Math.Min(Chunk, start - at)).ToList(), first);
            }
            await RefreshQueueAsync();
        }

        /// <summary>Adds tracks before receiver item <paramref name="before"/>, or at the end with 0.</summary>
        private async Task InsertAsync(IList<PlexTrack> tracks, int before)
        {
            if (tracks.Count == 0) return;
            var insert = MediaMessage("QUEUE_INSERT");
            if (insert == null) return;
            insert["items"] = Items(tracks.Select(Item));
            if (before != 0) insert["insertBefore"] = JsonValue.CreateNumberValue(before);
            await Session.MediaAsync(insert);
        }

        /// <summary>Asks the receiver for its queue and learns the items it does not know yet.</summary>
        private async Task RefreshQueueAsync()
        {
            lock (_gate)
            {
                if (_refreshing) { _refreshAgain = true; return; }
                _refreshing = true;
            }
            try
            {
                do
                {
                    lock (_gate) _refreshAgain = false;
                    var ask = MediaMessage("QUEUE_GET_ITEM_IDS");
                    if (ask == null) return;
                    var answer = await Session.MediaAsync(ask);
                    var array = answer?.GetNamedArray("itemIds", null);
                    if (array == null) return;
                    var ids = array.Select(v => (int)v.GetNumber()).ToList();
                    List<int> unknown;
                    lock (_gate)
                    {
                        _ids = ids;
                        unknown = ids.Where(id => !_itemTrack.ContainsKey(id)).ToList();
                    }
                    for (int at = 0; at < unknown.Count; at += 20)
                    {
                        var get = MediaMessage("QUEUE_GET_ITEMS");
                        if (get == null) return;
                        var wanted = new JsonArray();
                        foreach (int id in unknown.Skip(at).Take(20)) wanted.Add(JsonValue.CreateNumberValue(id));
                        get["itemIds"] = wanted;
                        var items = await Session.MediaAsync(get);
                        lock (_gate) foreach (var item in Objects(items, "items")) Learn(item);
                    }
                    lock (_gate)
                    {
                        if (_current == null && _currentItemId != 0 && _itemTrack.TryGetValue(_currentItemId, out var t)) _current = t;
                    }
                } while (_refreshAgain);
            }
            catch (Exception) { }
            finally
            {
                lock (_gate) _refreshing = false;
            }
            Changed?.Invoke();
        }

        private int IdOf(PlexTrack track)
        {
            lock (_gate)
            {
                foreach (int id in _ids)
                    if (_itemTrack.TryGetValue(id, out var t) && t == track) return id;
                return 0;
            }
        }

        // ------------------------------------------------------------ Commands

        private CastSession Session { get { lock (_gate) return _session ?? throw new InvalidOperationException("Reconnecting to the TV"); } }

        /// <summary>A media message for the current session, or null when nothing is loaded.</summary>
        private JsonObject MediaMessage(string type)
        {
            int id;
            lock (_gate) id = _mediaSessionId;
            if (id == 0) return null;
            var message = CastSession.Message(type);
            message["mediaSessionId"] = JsonValue.CreateNumberValue(id);
            return message;
        }

        private void Command(string type, Action<JsonObject> fill = null)
        {
            var ignored = CommandAsync(type, fill);
        }

        private async Task CommandAsync(string type, Action<JsonObject> fill)
        {
            try
            {
                var message = MediaMessage(type);
                if (message == null) return;
                fill?.Invoke(message);
                var answer = await Session.MediaAsync(message);
                string kind = CastSession.Json(answer, "type");
                if (kind == "INVALID_REQUEST" || kind == "LOAD_FAILED")
                {
                    lock (_gate) Error = "The TV refused: " + CastSession.Json(answer, "reason").ToLowerInvariant().Replace('_', ' ');
                    Changed?.Invoke();
                }
            }
            catch (Exception ex)
            {
                lock (_gate) Error = ex.Message;
                Changed?.Invoke();
            }
        }

        public void PlayPause()
        {
            bool idle, playing;
            lock (_gate) { idle = _mediaSessionId == 0 || _state == "IDLE"; playing = IsPlaying; }
            if (playing && !idle) { lock (_gate) { _time = PositionSec; _timeAt = DateTime.UtcNow; _state = "PAUSED"; } Command("PAUSE"); }
            else if (!idle) { lock (_gate) { _state = "PLAYING"; _timeAt = DateTime.UtcNow; } Command("PLAY"); }
            else Restart?.Invoke();     // the queue ran out or was stopped: the owner loads it again
            Changed?.Invoke();
        }

        /// <summary>Raised when play is pressed with nothing loaded on the TV.</summary>
        public event Action Restart;

        public void Seek(double seconds)
        {
            lock (_gate) { _time = seconds; _timeAt = DateTime.UtcNow; }
            Command("SEEK", m => m["currentTime"] = JsonValue.CreateNumberValue(seconds));
            Changed?.Invoke();
        }

        /// <summary>Next (+1) or previous (-1) in the receiver's order.</summary>
        public void Jump(int delta)
        {
            Command("QUEUE_UPDATE", m => m["jump"] = JsonValue.CreateNumberValue(delta));
        }

        /// <returns>False when the TV does not have the track (the caller loads the queue again).</returns>
        public bool JumpTo(PlexTrack track)
        {
            int id = IdOf(track);
            if (id == 0) return false;
            lock (_gate) { _current = track; _time = 0; _timeAt = DateTime.UtcNow; _duration = 0; }
            Command("QUEUE_UPDATE", m => m["currentItemId"] = JsonValue.CreateNumberValue(id));
            Changed?.Invoke();
            return true;
        }

        public bool HasQueue { get { lock (_gate) return _mediaSessionId != 0 && _state != "IDLE" || _loading; } }

        public void Append(IList<PlexTrack> tracks) => Run(async () =>
        {
            for (int at = 0; at < tracks.Count; at += Chunk) await InsertAsync(tracks.Skip(at).Take(Chunk).ToList(), 0);
            await RefreshQueueAsync();
        });

        public void InsertNext(IList<PlexTrack> tracks) => Run(async () =>
        {
            int before;
            lock (_gate)
            {
                int at = _ids.IndexOf(_currentItemId);
                before = at >= 0 && at + 1 < _ids.Count ? _ids[at + 1] : 0;
            }
            await InsertAsync(tracks, before);
            await RefreshQueueAsync();
        });

        public void Remove(PlexTrack track)
        {
            int id = IdOf(track);
            if (id == 0) return;
            Command("QUEUE_REMOVE", m => m["itemIds"] = new JsonArray { JsonValue.CreateNumberValue(id) });
        }

        /// <summary>Moves a track before <paramref name="before"/> (null: to the end).</summary>
        public void Move(PlexTrack track, PlexTrack before)
        {
            int id = IdOf(track), beforeId = before != null ? IdOf(before) : 0;
            if (id == 0) return;
            Command("QUEUE_REORDER", m =>
            {
                m["itemIds"] = new JsonArray { JsonValue.CreateNumberValue(id) };
                if (beforeId != 0) m["insertBefore"] = JsonValue.CreateNumberValue(beforeId);
            });
        }

        /// <summary>Shuffle on lets the TV mix its queue; off puts it back in <paramref name="order"/>.</summary>
        public void SetShuffle(bool enabled, IList<PlexTrack> order)
        {
            if (enabled) { Command("QUEUE_UPDATE", m => m["shuffle"] = JsonValue.CreateBooleanValue(true)); return; }
            var ids = order.Select(IdOf).Where(id => id != 0).ToList();
            if (ids.Count == 0) return;
            Command("QUEUE_REORDER", m =>
            {
                var array = new JsonArray();
                foreach (int id in ids) array.Add(JsonValue.CreateNumberValue(id));
                m["itemIds"] = array;
            });
        }

        public void SetRepeat(string mode) => Command("QUEUE_UPDATE", m => m["repeatMode"] = JsonValue.CreateStringValue(RepeatMode(mode)));

        /// <summary>Stops playback and empties the TV's queue; the cast stays connected.</summary>
        public void Clear()
        {
            Command("STOP");
            lock (_gate) { _current = null; _ids = new List<int>(); _itemTrack.Clear(); _state = "IDLE"; _time = 0; _duration = 0; }
            Changed?.Invoke();
        }

        /// <summary>The TV's volume, 0-1, or -1 when not known.</summary>
        public double Volume { get { lock (_gate) return _session?.Volume ?? -1; } }

        public void SetVolume(double level)
        {
            Run(async () =>
            {
                var message = CastSession.Message("SET_VOLUME");
                message["volume"] = new JsonObject { ["level"] = JsonValue.CreateNumberValue(Math.Max(0, Math.Min(1, level))) };
                await Session.ReceiverAsync(message);
            });
        }

        private void Run(Func<Task> work)
        {
            var ignored = Task.Run(async () =>
            {
                try { await work(); }
                catch (Exception ex) { lock (_gate) Error = ex.Message; Changed?.Invoke(); }
            });
        }

        // ------------------------------------------------------------ Connection

        /// <summary>Ends the cast: the TV stops and its screen goes back to idle.</summary>
        public async Task StopAsync()
        {
            CastSession session;
            lock (_gate) { _stopping = true; session = _session; _session = null; }
            if (session != null) await session.StopAsync();
        }

        /// <summary>After the phone slept: reconnects if the connection was lost.</summary>
        public void EnsureConnected()
        {
            bool lost;
            lock (_gate) lost = _session == null && !_stopping && !Reconnecting;
            if (lost) StartReconnect("");
        }

        private void OnClosed(CastSession session, string reason)
        {
            lock (_gate)
            {
                if (session != _session || _stopping) return;
                _session = null;
            }
            StartReconnect(reason);
        }

        private void StartReconnect(string reason)
        {
            lock (_gate) { if (Reconnecting) return; Reconnecting = true; }
            Changed?.Invoke();
            var ignored = Task.Run(async () =>
            {
                // The TV keeps playing its queue while the phone is away; join it again.
                for (int attempt = 0; attempt < 5; attempt++)
                {
                    if (attempt > 0) await Task.Delay(2000);
                    lock (_gate) if (_stopping) return;
                    try
                    {
                        var session = await CastSession.ConnectAsync(Device, true);
                        if (session == null) break;     // the media player is no longer running there
                        Attach(session);
                        lock (_gate) Reconnecting = false;
                        await session.MediaAsync(CastSession.Message("GET_STATUS"));
                        await RefreshQueueAsync();
                        Changed?.Invoke();
                        return;
                    }
                    catch (Exception) { }
                }
                lock (_gate) { Reconnecting = false; _stopping = true; }
                Ended?.Invoke(reason.Length > 0 ? reason : "Lost the connection to " + Device.Name);
            });
        }
    }
}
