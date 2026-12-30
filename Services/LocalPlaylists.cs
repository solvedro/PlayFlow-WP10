using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using PlxFlow.Models;
using Windows.Data.Json;
using Windows.Storage;

namespace PlxFlow.Services
{
    /// <summary>
    /// Playlists kept on the phone, not on the server. Each holds the metadata of its tracks, so it
    /// lists and plays like a server playlist: <see cref="PlexClient"/> answers <see cref="PathPrefix"/>
    /// paths from here. Same file layout as PlayFlow for Android. Used on the UI thread only.
    /// </summary>
    public sealed class LocalPlaylists
    {
        public static LocalPlaylists Instance { get; } = new LocalPlaylists();

        public const string PathPrefix = "/local/playlists/";
        private const string IdPrefix = "local-";
        private const string FileName = "local_playlists.json";

        private static readonly string[] TrackFields =
        {
            "ratingKey", "type", "title", "originalTitle", "duration", "index", "thumb",
            "parentRatingKey", "parentTitle", "parentThumb", "parentYear",
            "grandparentRatingKey", "grandparentTitle", "grandparentThumb"
        };

        /// <summary>[{id, name, tracks: [track metadata]}] in the order they were made.</summary>
        private JsonArray _lists = new JsonArray();
        private Task _loaded;
        private Task _saved = Task.CompletedTask;

        private LocalPlaylists() { }

        /// <summary>Where the active server's playlists live: the app folder for the first server, servers\&lt;space&gt; for others.</summary>
        private StorageFolder _home;

        public Task LoadAsync() => _loaded ?? (_loaded = LoadCoreAsync(PlexClient.Instance.Space));

        /// <summary>Opens another server's playlists, when switching servers.</summary>
        public async Task OpenAsync(string space)
        {
            if (_loaded != null) await _loaded;
            await _saved;
            _lists = new JsonArray();
            _loaded = LoadCoreAsync(space);
            await _loaded;
        }

        private async Task LoadCoreAsync(string space)
        {
            var home = ApplicationData.Current.LocalFolder;
            if (!string.IsNullOrEmpty(space))
                home = await (await home.CreateFolderAsync("servers", CreationCollisionOption.OpenIfExists))
                    .CreateFolderAsync(space, CreationCollisionOption.OpenIfExists);
            _home = home;
            try
            {
                if (await home.TryGetItemAsync(FileName) is StorageFile file &&
                    JsonArray.TryParse(await FileIO.ReadTextAsync(file), out var lists))
                    _lists = lists;
            }
            catch { }
        }

        private void Save()
        {
            string json = _lists.Stringify();
            _saved = WriteAfterAsync(_saved, _home, json);
        }

        private static async Task WriteAfterAsync(Task previous, StorageFolder home, string json)
        {
            await previous;
            try
            {
                var file = await home.CreateFileAsync(FileName, CreationCollisionOption.ReplaceExisting);
                await FileIO.WriteTextAsync(file, json);
            }
            catch { }
        }

        public static bool IsLocal(string id) => id != null && id.StartsWith(IdPrefix);
        public static string ItemsPath(string id) => PathPrefix + id.Substring(IdPrefix.Length) + "/items";

        private IEnumerable<JsonObject> Lists => _lists.Select(v => v.GetObject());
        private JsonObject Find(string id) => Lists.FirstOrDefault(p => Json.Str(p, "id") == id);
        private static List<JsonObject> Tracks(JsonObject p) => p.GetNamedArray("tracks").Select(v => v.GetObject()).ToList();

        /// <summary>The playlists as Plex playlist metadata, so PlexClient turns them into rows like any other.</summary>
        public JsonObject Container(string search)
        {
            var list = new JsonArray();
            foreach (var p in Lists.Where(p => string.IsNullOrEmpty(search) ||
                                               Json.Str(p, "name").IndexOf(search, StringComparison.CurrentCultureIgnoreCase) >= 0))
            {
                var tracks = Tracks(p);
                var first = tracks.FirstOrDefault();
                string cover = first == null ? "" : Json.Str(first, "parentThumb");
                if (cover.Length == 0 && first != null) cover = Json.Str(first, "thumb");
                list.Add(new JsonObject
                {
                    ["ratingKey"] = JsonValue.CreateStringValue(Json.Str(p, "id")),
                    ["type"] = JsonValue.CreateStringValue("playlist"),
                    ["title"] = JsonValue.CreateStringValue(Json.Str(p, "name")),
                    ["leafCount"] = JsonValue.CreateStringValue(tracks.Count.ToString()),
                    ["composite"] = JsonValue.CreateStringValue(cover)
                });
            }
            // Copied through text, as DownloadStore.Offline does.
            return JsonObject.Parse(new JsonObject { ["Metadata"] = list }.Stringify());
        }

        /// <summary>Answers a PathPrefix request in the server's MediaContainer shape.</summary>
        public JsonObject Items(string path)
        {
            string rest = path.Substring(PathPrefix.Length);
            int slash = rest.IndexOf('/');
            var p = Find(IdPrefix + (slash >= 0 ? rest.Substring(0, slash) : rest));
            var list = new JsonArray();
            if (p != null) foreach (var t in Tracks(p)) list.Add(t);
            return JsonObject.Parse(new JsonObject { ["Metadata"] = list }.Stringify());
        }

        /// <summary>The track metadata of a playlist, for downloading it.</summary>
        public List<JsonObject> TrackMetas(string id)
        {
            var p = Find(id);
            return p == null ? new List<JsonObject>() : Tracks(p);
        }

        public string Name(string id) => Json.Str(Find(id), "name");

        public List<KeyValuePair<string, string>> Names() =>
            Lists.Select(p => new KeyValuePair<string, string>(Json.Str(p, "id"), Json.Str(p, "name"))).ToList();

        public string Create(string name)
        {
            int n = 1;
            while (Find(IdPrefix + n) != null) n++;
            string id = IdPrefix + n;
            _lists.Add(JsonObject.Parse(new JsonObject
            {
                ["id"] = JsonValue.CreateStringValue(id),
                ["name"] = JsonValue.CreateStringValue(name),
                ["tracks"] = new JsonArray()
            }.Stringify()));
            Save();
            return id;
        }

        /// <summary>Adds tracks (server metadata) that are not in the playlist yet; returns how many were new.</summary>
        public int Add(string id, IEnumerable<JsonObject> metas)
        {
            var p = Find(id);
            if (p == null) return 0;
            var tracks = p.GetNamedArray("tracks");
            var have = new HashSet<string>(Tracks(p).Select(t => Json.Str(t, "ratingKey")));
            int added = 0;
            foreach (var meta in metas)
                if (have.Add(Json.Str(meta, "ratingKey"))) { tracks.Add(Slim(meta)); added++; }
            if (added > 0) Save();
            return added;
        }

        public void RemoveTrack(string id, string ratingKey)
        {
            var p = Find(id);
            if (p == null) return;
            var tracks = p.GetNamedArray("tracks");
            for (int i = 0; i < tracks.Count; i++)
                if (Json.Str(tracks[i].GetObject(), "ratingKey") == ratingKey) { tracks.RemoveAt(i); Save(); return; }
        }

        public void Delete(string id)
        {
            for (int i = 0; i < _lists.Count; i++)
                if (Json.Str(_lists[i].GetObject(), "id") == id) { _lists.RemoveAt(i); Save(); return; }
        }

        /// <summary>What listing and playing a track needs, without the server's bulk.</summary>
        private static JsonObject Slim(JsonObject meta)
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
            var part = new JsonObject { ["key"] = JsonValue.CreateStringValue(Json.Str(Json.Objects(media, "Part").FirstOrDefault(), "key")) };
            var slimMedia = new JsonObject
            {
                ["audioCodec"] = JsonValue.CreateStringValue(Json.Str(media, "audioCodec")),
                ["bitrate"] = JsonValue.CreateStringValue(Json.Str(media, "bitrate")),
                ["Part"] = new JsonArray { part }
            };
            slim["Media"] = new JsonArray { slimMedia };
            return JsonObject.Parse(slim.Stringify());
        }
    }
}
