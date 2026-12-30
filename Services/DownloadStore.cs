using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using PlxFlow.Models;
using Windows.ApplicationModel.ExtendedExecution;
using Windows.Data.Json;
using Windows.Storage;
using Windows.Web.Http;

namespace PlxFlow.Services
{
    /// <summary>
    /// Music kept on the phone: the audio files, their covers, and an index holding enough of each
    /// track's Plex metadata to browse and play the saved part of the library with no server.
    /// Everything here runs on the UI thread, so the index needs no locking.
    /// </summary>
    public sealed class DownloadStore
    {
        public static DownloadStore Instance { get; } = new DownloadStore();

        private const string IndexName = "downloads.json";
        private const string AudioFolder = "downloads";
        private const string CoverFolder = "covers";
        private static readonly string[] TrackFields =
        {
            "ratingKey", "type", "title", "originalTitle", "duration", "index", "thumb",
            "parentRatingKey", "parentTitle", "parentThumb", "parentYear",
            "grandparentRatingKey", "grandparentTitle", "grandparentThumb"
        };

        private readonly HttpClient _http = new HttpClient();
        private JsonObject _tracks = new JsonObject();  // ratingKey -> { meta, state, file, size }
        private JsonObject _groups = new JsonObject();  // album or playlist id -> { meta, keys }
        private JsonObject _covers = new JsonObject();  // server thumb path -> file name
        private StorageFolder _audio;
        private StorageFolder _art;
        private Task _loaded;
        private Task _saved = Task.CompletedTask;
        private bool _working;

        /// <summary>Raised when a download is added, removed, finished or stalls.</summary>
        public event Action Changed;

        private DownloadStore() { }

        /// <summary>Where the active server's downloads live: the app folder for the first server, servers\&lt;space&gt; for others.</summary>
        private StorageFolder _home;
        /// <summary>The app-data address of <see cref="_home"/>, for the saved files' URIs.</summary>
        private string _appData = "ms-appdata:///local/";

        public Task LoadAsync() => _loaded ?? (_loaded = LoadCoreAsync(PlexClient.Instance.Space));

        /// <summary>Opens another server's downloads, when switching servers.</summary>
        public async Task OpenAsync(string space)
        {
            if (_loaded != null) await _loaded;
            await _saved;
            _tracks = new JsonObject(); _groups = new JsonObject(); _covers = new JsonObject();
            _loaded = LoadCoreAsync(space);
            await _loaded;
            Changed?.Invoke();
        }

        private async Task LoadCoreAsync(string space)
        {
            var local = ApplicationData.Current.LocalFolder;
            if (!string.IsNullOrEmpty(space))
                local = await (await local.CreateFolderAsync("servers", CreationCollisionOption.OpenIfExists))
                    .CreateFolderAsync(space, CreationCollisionOption.OpenIfExists);
            _home = local;
            _appData = string.IsNullOrEmpty(space) ? "ms-appdata:///local/" : $"ms-appdata:///local/servers/{space}/";
            _audio = await local.CreateFolderAsync(AudioFolder, CreationCollisionOption.OpenIfExists);
            _art = await local.CreateFolderAsync(CoverFolder, CreationCollisionOption.OpenIfExists);
            try
            {
                if (await local.TryGetItemAsync(IndexName) is StorageFile file &&
                    JsonObject.TryParse(await FileIO.ReadTextAsync(file), out var root))
                {
                    _tracks = root.GetNamedObject("tracks", _tracks);
                    _groups = root.GetNamedObject("groups", _groups);
                    _covers = root.GetNamedObject("covers", _covers);
                }
            }
            catch { }

            // Files left behind by an interrupted download or a removal while the file was playing.
            var known = new HashSet<string>(_tracks.Keys.Select(k => Json.Str(_tracks.GetNamedObject(k), "file")));
            foreach (var file in await _audio.GetFilesAsync())
                if (!known.Contains(file.Name)) await TryDeleteAsync(file);
        }

        private Task SaveAsync()
        {
            string json = new JsonObject { ["tracks"] = _tracks, ["groups"] = _groups, ["covers"] = _covers }.Stringify();
            return _saved = WriteAfterAsync(_saved, _home, json);
        }

        private static async Task WriteAfterAsync(Task previous, StorageFolder home, string json)
        {
            await previous;
            try
            {
                var file = await home.CreateFileAsync(IndexName, CreationCollisionOption.ReplaceExisting);
                await FileIO.WriteTextAsync(file, json);
            }
            catch { }
        }

        private static async Task TryDeleteAsync(StorageFile file)
        {
            try { await file.DeleteAsync(StorageDeleteOption.PermanentDelete); } catch { }
        }

        // ------------------------------------------------------------- Lookups

        private string State(string key) => Json.Str(_tracks.GetNamedObject(key, null), "state");

        private IEnumerable<JsonObject> Done()
        {
            return _tracks.Keys.Where(k => State(k) == "done").Select(k => _tracks.GetNamedObject(k).GetNamedObject("meta"));
        }

        /// <summary>The local copy of a track, or null when it is not on the phone.</summary>
        public Uri LocalFile(string ratingKey)
        {
            if (!_tracks.ContainsKey(ratingKey) || State(ratingKey) != "done") return null;
            return new Uri($"{_appData}{AudioFolder}/{Json.Str(_tracks.GetNamedObject(ratingKey), "file")}");
        }

        /// <summary>The saved copy of a cover, or null.</summary>
        public string LocalCover(string thumb)
        {
            return _covers.ContainsKey(thumb) ? $"{_appData}{CoverFolder}/{Json.Str(_covers, thumb)}" : null;
        }

        /// <summary>Whether a song is on the phone, however it got there: "done", "pending" or "".</summary>
        public string TrackState(string ratingKey)
        {
            string state = State(ratingKey);
            return state == "done" ? "done" : state == "pending" ? "pending" : "";
        }

        /// <summary>The id under which a song saved on its own is kept, next to albums and playlists.</summary>
        public static string SingleId(string ratingKey) => "t" + ratingKey;

        public int TrackCount => Done().Count();

        public double TotalBytes => _tracks.Keys.Sum(k => _tracks.GetNamedObject(k).GetNamedNumber("size", 0));

        /// <summary>
        /// Null when the album or playlist is not kept on the phone; otherwise "Saved",
        /// or "done / total" while tracks are still missing.
        /// </summary>
        public string Status(string groupId)
        {
            if (!_groups.ContainsKey(groupId)) return null;
            var keys = GroupKeys(groupId);
            int done = keys.Count(k => State(k) == "done");
            // "total" is the size when it was saved; songs removed one by one since then leave it incomplete.
            int total = Math.Max(keys.Count, (int)_groups.GetNamedObject(groupId).GetNamedNumber("total", 0));
            return done == total ? "Saved" : $"{done} / {total}";
        }

        private List<string> GroupKeys(string groupId)
        {
            return _groups.GetNamedObject(groupId).GetNamedArray("keys").Select(v => v.GetString()).ToList();
        }

        // ------------------------------------------------------ Offline library

        /// <summary>Answers a library request from the saved tracks, in the server's MediaContainer shape.</summary>
        public JsonObject Offline(string path)
        {
            var list = new JsonArray();
            foreach (var meta in OfflineItems(path)) list.Add(meta);
            return JsonObject.Parse(new JsonObject { ["Metadata"] = list }.Stringify()); // see SlimTrack
        }

        private IEnumerable<JsonObject> OfflineItems(string path)
        {
            string search = Uri.UnescapeDataString(Regex.Match(path, @"[?&]title=([^&]*)").Groups[1].Value);
            Func<IEnumerable<JsonObject>, IEnumerable<JsonObject>> byTitle = items => items
                .Where(i => new[] { "title", "parentTitle", "grandparentTitle" }
                    .Any(f => Json.Str(i, f).IndexOf(search, StringComparison.CurrentCultureIgnoreCase) >= 0))
                .OrderBy(i => Json.Str(i, "title"), StringComparer.CurrentCultureIgnoreCase);

            var match = Regex.Match(path, @"^/library/sections/[^/]+/all\?type=(\d+)");
            if (match.Success)
            {
                string type = match.Groups[1].Value;
                return byTitle(type == "10" ? Done() : type == "9" ? Albums(Done()) : Artists());
            }

            if (path.StartsWith("/playlists?"))
            {
                return byTitle(_groups.Keys
                    .Select(g => _groups.GetNamedObject(g).GetNamedObject("meta"))
                    .Where(meta => Json.Str(meta, "type") == "playlist" && !LocalPlaylists.IsLocal(Json.Str(meta, "ratingKey"))));
            }

            match = Regex.Match(path, @"^/playlists/([^/]+)/items");
            if (match.Success && _groups.ContainsKey(match.Groups[1].Value))
            {
                return GroupKeys(match.Groups[1].Value)
                    .Where(k => State(k) == "done")
                    .Select(k => _tracks.GetNamedObject(k).GetNamedObject("meta"));
            }

            match = Regex.Match(path, @"^/library/metadata/([^/]+)(/children|/allLeaves)?$");
            if (!match.Success) return Enumerable.Empty<JsonObject>();
            string id = match.Groups[1].Value;
            var byArtist = Done().Where(t => Json.Str(t, "grandparentRatingKey") == id);
            switch (match.Groups[2].Value)
            {
                case "/allLeaves":
                    return byArtist.OrderBy(t => Json.Str(t, "parentTitle")).ThenBy(t => Json.Int(t, "index"));
                case "/children":
                    var albumTracks = Done().Where(t => Json.Str(t, "parentRatingKey") == id).OrderBy(t => Json.Int(t, "index")).ToList();
                    return albumTracks.Count > 0 ? albumTracks : byTitle(Albums(byArtist));
                default:
                    return Done().Where(t => Json.Str(t, "ratingKey") == id);
            }
        }

        private static IEnumerable<JsonObject> Albums(IEnumerable<JsonObject> tracks)
        {
            return tracks.GroupBy(t => Json.Str(t, "parentRatingKey")).Select(g => Entry(
                "ratingKey", g.Key, "type", "album", "title", Json.Str(g.First(), "parentTitle"),
                "parentTitle", Json.Str(g.First(), "grandparentTitle"),
                "thumb", Json.Str(g.First(), "parentThumb"), "year", Json.Str(g.First(), "parentYear")));
        }

        private IEnumerable<JsonObject> Artists()
        {
            return Done().GroupBy(t => Json.Str(t, "grandparentRatingKey")).Select(g => Entry(
                "ratingKey", g.Key, "type", "artist", "title", Json.Str(g.First(), "grandparentTitle"),
                "thumb", Json.Str(g.First(), "grandparentThumb")));
        }

        private static JsonObject Entry(params string[] namesAndValues)
        {
            var entry = new JsonObject();
            for (int i = 0; i < namesAndValues.Length; i += 2)
                entry[namesAndValues[i]] = JsonValue.CreateStringValue(namesAndValues[i + 1]);
            return entry;
        }

        /// <summary>The fields of a server track the app reads, so the index stays small.</summary>
        private static JsonObject SlimTrack(JsonObject meta)
        {
            var slim = new JsonObject();
            foreach (string field in TrackFields)
            {
                string value = Json.Str(meta, field);
                if (value.Length > 0) slim[field] = JsonValue.CreateStringValue(value);
            }
            // The cover from the Image list, which newer servers send in place of parentThumb.
            if (Json.Str(slim, "parentThumb").Length == 0 && Json.CoverPoster(meta).Length > 0)
                slim["parentThumb"] = JsonValue.CreateStringValue(Json.CoverPoster(meta));
            var media = Json.Objects(meta, "Media").FirstOrDefault();
            var part = Entry("key", Json.Str(Json.Objects(media, "Part").FirstOrDefault(), "key"));
            var slimMedia = Entry("audioCodec", Json.Str(media, "audioCodec"));
            slimMedia["Part"] = new JsonArray { part };
            slim["Media"] = new JsonArray { slimMedia };
            // Arrays built in memory fail when enumerated on this platform; a round trip through text does not.
            return JsonObject.Parse(slim.Stringify());
        }

        // ------------------------------------------------------------ Changes

        /// <summary>Keeps an album or playlist on the phone; its tracks download in the background.</summary>
        /// <param name="groupMeta">The album or playlist in server metadata shape (ratingKey, type, title...).</param>
        public void Add(JsonObject groupMeta, IEnumerable<JsonObject> trackMetas)
        {
            string groupId = Json.Str(groupMeta, "ratingKey");
            var before = _groups.ContainsKey(groupId) ? GroupKeys(groupId) : new List<string>();
            var keys = new JsonArray();
            foreach (var meta in trackMetas)
            {
                string key = Json.Str(meta, "ratingKey");
                keys.Add(JsonValue.CreateStringValue(key));
                if (!_tracks.ContainsKey(key))
                    _tracks[key] = new JsonObject { ["meta"] = SlimTrack(meta), ["state"] = JsonValue.CreateStringValue("pending") };
                else if (State(key) == "failed")
                    _tracks.GetNamedObject(key)["state"] = JsonValue.CreateStringValue("pending");
            }
            groupMeta["leafCount"] = JsonValue.CreateStringValue(keys.Count.ToString());
            _groups[groupId] = new JsonObject
            {
                ["meta"] = groupMeta, ["keys"] = keys, ["total"] = JsonValue.CreateNumberValue(keys.Count)
            };
            // Re-saving a group drops the files of songs it no longer holds, unless another group keeps them.
            var stillWanted = new HashSet<string>(_groups.Keys.SelectMany(GroupKeys));
            foreach (string key in before.Where(k => _tracks.ContainsKey(k) && !stillWanted.Contains(k)).ToList())
                _ = DropTrackFileAsync(key);
            _ = SaveAsync();
            Changed?.Invoke();
            Resume();
        }

        /// <summary>Drops an album or playlist; tracks another saved album or playlist still needs are kept.</summary>
        /// <summary>Takes one song off the phone, also out of the albums and playlists it was saved with.</summary>
        public async Task RemoveTrackAsync(string ratingKey)
        {
            if (!_tracks.ContainsKey(ratingKey)) return;
            foreach (string groupId in _groups.Keys.ToList())
            {
                var keys = GroupKeys(groupId);
                if (!keys.Remove(ratingKey)) continue;
                if (keys.Count == 0)
                {
                    _groups.Remove(groupId);
                    continue;
                }
                var left = new JsonArray();
                foreach (string key in keys) left.Add(JsonValue.CreateStringValue(key));
                var group = _groups.GetNamedObject(groupId);
                group["keys"] = left;
                group.GetNamedObject("meta")["leafCount"] = JsonValue.CreateStringValue(keys.Count.ToString());
            }
            string name = Json.Str(_tracks.GetNamedObject(ratingKey), "file");
            _tracks.Remove(ratingKey);
            if (name.Length > 0 && await _audio.TryGetItemAsync(name) is StorageFile file) await TryDeleteAsync(file);
            await SaveAsync();
            Changed?.Invoke();
        }

        private async Task DropTrackFileAsync(string key)
        {
            string name = Json.Str(_tracks.GetNamedObject(key), "file");
            _tracks.Remove(key);
            if (name.Length > 0 && await _audio.TryGetItemAsync(name) is StorageFile file) await TryDeleteAsync(file);
        }

        public async Task RemoveAsync(string groupId)
        {
            if (!_groups.ContainsKey(groupId)) return;
            var keys = GroupKeys(groupId);
            _groups.Remove(groupId);
            var stillWanted = new HashSet<string>(_groups.Keys.SelectMany(GroupKeys));
            foreach (string key in keys.Where(k => _tracks.ContainsKey(k) && !stillWanted.Contains(k)))
            {
                string name = Json.Str(_tracks.GetNamedObject(key), "file");
                _tracks.Remove(key);
                if (name.Length > 0 && await _audio.TryGetItemAsync(name) is StorageFile file) await TryDeleteAsync(file);
            }
            await SaveAsync();
            Changed?.Invoke();
        }

        public async Task RemoveAllAsync()
        {
            await LoadAsync();
            _tracks = new JsonObject();
            _groups = new JsonObject();
            _covers = new JsonObject();
            foreach (var folder in new[] { _audio, _art })
                foreach (var file in await folder.GetFilesAsync())
                    await TryDeleteAsync(file);
            await SaveAsync();
            Changed?.Invoke();
        }

        // ---------------------------------------------------------- Downloading

        /// <summary>Starts or continues fetching the tracks that are still missing.</summary>
        public void Resume()
        {
            if (!_working && _loaded != null) _ = WorkAsync();
        }

        private async Task WorkAsync()
        {
            _working = true;

            ExtendedExecutionSession session = null;
            try
            {
                await _loaded;

                if (_tracks.Keys.Any(k => State(k) == "pending"))
                {
                    // Lets a download carry on for a while after the screen turns off. Not awaited:
                    // the downloads must not wait on the system's answer.
                    session = new ExtendedExecutionSession { Reason = ExtendedExecutionReason.Unspecified, Description = "Downloading music" };
                    _ = session.RequestExtensionAsync();
                }
                foreach (string id in _groups.Keys.ToList())
                {
                    var meta = _groups.GetNamedObject(id, null)?.GetNamedObject("meta");
                    await FetchCoverAsync(Json.Str(meta, "composite"));
                }
                while (PlexClient.Instance.IsConnected)
                {

                    string key = _tracks.Keys.FirstOrDefault(k => State(k) == "pending");
                    if (key == null || !await FetchTrackAsync(key)) break;
                    await SaveAsync();
                    Changed?.Invoke();
                }
            }
            finally
            {
                session?.Dispose();
                _working = false;
            }
        }

        /// <returns>False when the server could not be reached, which stops the queue until the next connection.</returns>
        private async Task<bool> FetchTrackAsync(string key)
        {
            var entry = _tracks.GetNamedObject(key);
            var meta = entry.GetNamedObject("meta");

            try
            {
                var source = PlexClient.Instance.DownloadSource(meta, out string extension);
                string name = $"{key}.{extension}";
                var response = await _http.GetAsync(source, HttpCompletionOption.ResponseHeadersRead);

                if (!response.IsSuccessStatusCode)
                {
                    entry["state"] = JsonValue.CreateStringValue("failed");
                    return true;
                }

                var file = await _audio.CreateFileAsync(name + ".part", CreationCollisionOption.ReplaceExisting);
                // Off the UI thread: closing the file flushes it synchronously, and on a slow SD card
                // that would freeze the app for as long as the card takes.
                long size = await Task.Run(async () =>
                {
                    using (var input = (await response.Content.ReadAsInputStreamAsync()).AsStreamForRead())
                    using (var output = await file.OpenStreamForWriteAsync().ConfigureAwait(false))
                    {
                        await input.CopyToAsync(output, 256 * 1024).ConfigureAwait(false);
                        await output.FlushAsync().ConfigureAwait(false);
                        return output.Length;
                    }
                });

                if (!_tracks.ContainsKey(key))
                {
                    await TryDeleteAsync(file); // removed while it was downloading
                    return true;
                }
                await file.RenameAsync(name, NameCollisionOption.ReplaceExisting);
                foreach (string field in new[] { "thumb", "parentThumb", "grandparentThumb" })
                    await FetchCoverAsync(Json.Str(meta, field));

                entry["file"] = JsonValue.CreateStringValue(name);
                entry["size"] = JsonValue.CreateNumberValue(size);
                entry["state"] = JsonValue.CreateStringValue("done");
                return true;
            }
            catch
            {
                return false;
            }
        }

        private async Task FetchCoverAsync(string thumb)
        {
            if (string.IsNullOrEmpty(thumb) || _covers.ContainsKey(thumb)) return;
            try
            {
                var response = await _http.GetAsync(new Uri(PlexClient.Instance.RemoteImageUrl(thumb)));
                if (!response.IsSuccessStatusCode) return;
                string name = StableName(thumb) + ".jpg";
                var file = await _art.CreateFileAsync(name, CreationCollisionOption.ReplaceExisting);
                await FileIO.WriteBufferAsync(file, await response.Content.ReadAsBufferAsync());
                _covers[thumb] = JsonValue.CreateStringValue(name);
            }
            catch { }
        }

        /// <summary>FNV-1a, because string.GetHashCode differs between runs.</summary>
        private static string StableName(string text)
        {
            ulong hash = 14695981039346656037;
            foreach (char c in text) hash = (hash ^ c) * 1099511628211;
            return hash.ToString("x16");
        }
    }
}
