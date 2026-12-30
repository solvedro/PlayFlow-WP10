using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using PlxFlow.Models;
using Windows.Data.Json;

namespace PlxFlow.Services
{
    /// <summary>
    /// A Jellyfin server as a music source. The rest of the app speaks in Plex library paths and
    /// MediaContainer JSON (downloads, offline browsing and local playlists store exactly that), so this
    /// answers those same paths from Jellyfin's API and returns the items in the Plex shape.
    ///
    /// Every id is Jellyfin's own (32 hex characters). A track's PartKey is "/Audio/&lt;id&gt;/stream", and
    /// covers are "/Items/&lt;id&gt;/Images/Primary"; <see cref="PlexClient"/> adds the server address, the
    /// token and the size when it turns them into URLs.
    /// </summary>
    public static class Jellyfin
    {

        /// <summary>The header Jellyfin identifies a client by; the token is added once signed in.</summary>
        public static string Authorization(string deviceId, string token)
        {
            var v = Windows.ApplicationModel.Package.Current.Id.Version;
            string head = $"MediaBrowser Client=\"PlayFlow\", Device=\"Windows phone\", DeviceId=\"{deviceId}\", Version=\"{v.Major}.{v.Minor}.{v.Build}\"";
            return string.IsNullOrEmpty(token) ? head : $"{head}, Token=\"{token}\"";
        }

        public static string SignInBody(string user, string password) =>
            new JsonObject { ["Username"] = JsonValue.CreateStringValue(user), ["Pw"] = JsonValue.CreateStringValue(password) }.Stringify();

        public static string StreamUrl(string baseUrl, string id, string token) => $"{baseUrl}/Audio/{id}/stream?static=true&ApiKey={token}";

        /// <summary>Lossless stereo FLAC over plain HTTP, for formats the phone cannot play itself.</summary>
        public static string FlacUrl(string baseUrl, string id, string token) =>
            $"{baseUrl}/Audio/{id}/stream.flac?audioCodec=flac&audioChannels=2&ApiKey={token}";

        public static string Mp3Url(string baseUrl, string id, string token) =>
            $"{baseUrl}/Audio/{id}/stream.mp3?audioCodec=mp3&audioBitRate=320000&ApiKey={token}";

        public static string ImageUrl(string baseUrl, string thumb, int size, string token) =>
            $"{baseUrl}{thumb}?fillWidth={size}&fillHeight={size}&quality=90&ApiKey={token}";

        private const string TrackFields = "Fields=MediaSources";

        /// <summary>
        /// Answers a Plex library path with a MediaContainer object, or null when the server could not
        /// be read. <paramref name="fetch"/> GETs a Jellyfin path and returns the parsed reply.
        /// </summary>
        public static async Task<JsonObject> ContainerAsync(string path, string userId, Func<string, Task<JsonObject>> fetch)
        {
            int q = path.IndexOf('?');
            string route = q < 0 ? path : path.Substring(0, q);
            var query = Query(q < 0 ? "" : path.Substring(q + 1));
            string user = $"/Users/{userId}/Items";

            if (route == "/library/sections")
                return new JsonObject { ["Directory"] = new JsonArray { new JsonObject { ["type"] = JsonValue.CreateStringValue("artist"), ["key"] = JsonValue.CreateStringValue("music") } } };

            if (route.StartsWith("/library/sections/") && route.EndsWith("/all"))
            {
                // Plex searches a second time by artist and album name; Jellyfin's one search covers what it can.
                if (query.ContainsKey("artist.title") || query.ContainsKey("album.title")) return Metadata(new List<JsonObject>());
                string limit = query.TryGetValue("X-Plex-Container-Size", out var l) ? l : "500";
                string search = query.TryGetValue("title", out var t) ? "&SearchTerm=" + Uri.EscapeDataString(t) : "";
                query.TryGetValue("type", out var type);
                switch (type)
                {
                    case "8": return Items(await fetch($"/Artists/AlbumArtists?UserId={userId}&SortBy=SortName&Limit={limit}{search}"));
                    case "9": return Items(await fetch($"{user}?IncludeItemTypes=MusicAlbum&Recursive=true&SortBy=SortName&Limit={limit}{search}"));
                    case "10": return Items(await fetch($"{user}?IncludeItemTypes=Audio&Recursive=true&SortBy=SortName&Limit={limit}&{TrackFields}{search}"));
                    default: return null;
                }
            }

            if (route == "/playlists")
            {
                string search = query.TryGetValue("title", out var t) ? "&SearchTerm=" + Uri.EscapeDataString(t) : "";
                var box = await fetch($"{user}?IncludeItemTypes=Playlist&Recursive=true&SortBy=SortName&Fields=ChildCount{search}");
                if (box == null) return null;
                return Metadata(Json.Objects(box, "Items").Where(i => { string m = Json.Str(i, "MediaType"); return m.Length == 0 || m == "Audio"; })
                                                         .Select(ToMeta).ToList());
            }

            var pl = Regex.Match(route, "^/playlists/([^/]+)/items$");
            if (pl.Success) return Items(await fetch($"/Playlists/{pl.Groups[1].Value}/Items?UserId={userId}&{TrackFields}"));

            var m2 = Regex.Match(route, "^/library/metadata/([^/]+)(/children|/allLeaves)?$");
            if (!m2.Success) return null;
            string id = m2.Groups[1].Value;
            switch (m2.Groups[2].Value)
            {
                case "/allLeaves":
                    return Items(await fetch($"{user}?ArtistIds={id}&IncludeItemTypes=Audio&Recursive=true&SortBy=Album,ParentIndexNumber,IndexNumber&{TrackFields}"));
                case "/children":
                {
                    // An album's children are its songs, an artist's its albums.
                    var item = await fetch($"{user}/{id}");
                    if (item == null) return null;
                    if (Json.Str(item, "Type") != "MusicArtist")
                        return Items(await fetch($"{user}?ParentId={id}&IncludeItemTypes=Audio&Recursive=true&SortBy=ParentIndexNumber,IndexNumber&{TrackFields}"));
                    const string sort = "IncludeItemTypes=MusicAlbum&Recursive=true&SortBy=ProductionYear,SortName";
                    var own = await fetch($"{user}?AlbumArtistIds={id}&{sort}");
                    if (own == null) return null;
                    if (Json.Objects(own, "Items").Any()) return Items(own);
                    // Albums without an album-artist tag still name the artist on their songs.
                    var songs = await fetch($"{user}?ArtistIds={id}&IncludeItemTypes=Audio&Recursive=true");
                    if (songs == null) return null;
                    var albumIds = Json.Objects(songs, "Items").Select(s => Json.Str(s, "AlbumId")).Where(a => a.Length > 0).Distinct().ToList();
                    if (albumIds.Count == 0) return Metadata(new List<JsonObject>());
                    return Items(await fetch($"{user}?Ids={string.Join(",", albumIds)}&{sort}"));
                }
                default:
                    return Items(await fetch($"{user}?Ids={id}&{TrackFields}"));
            }
        }

        private static Dictionary<string, string> Query(string q)
        {
            var output = new Dictionary<string, string>();
            foreach (var pair in q.Split('&'))
            {
                if (pair.Length == 0) continue;
                int eq = pair.IndexOf('=');
                string key = eq < 0 ? pair : pair.Substring(0, eq);
                string value = eq < 0 ? "" : pair.Substring(eq + 1);
                try { output[key] = Uri.UnescapeDataString(value.Replace('+', ' ')); } catch { output[key] = ""; }
            }
            return output;
        }

        private static JsonObject Items(JsonObject box) => box == null ? null : Metadata(Json.Objects(box, "Items").Select(ToMeta).ToList());

        private static JsonObject Metadata(List<JsonObject> list)
        {
            var array = new JsonArray();
            foreach (var o in list) array.Add(o);
            return new JsonObject { ["Metadata"] = array };
        }

        private static JsonValue S(string s) => JsonValue.CreateStringValue(s ?? "");
        private static JsonValue N(double n) => JsonValue.CreateNumberValue(n);

        private static bool HasPrimary(JsonObject item) =>
            item.ContainsKey("ImageTags") && item.GetNamedValue("ImageTags").ValueType == JsonValueType.Object &&
            item.GetNamedObject("ImageTags").ContainsKey("Primary");

        private static string Cover(string id, JsonObject item) => HasPrimary(item) ? $"/Items/{id}/Images/Primary" : "";

        private static string Names(JsonObject item, string field)
        {
            if (!item.ContainsKey(field) || item.GetNamedValue(field).ValueType != JsonValueType.Array) return "";
            return string.Join(", ", item.GetNamedArray(field).Where(v => v.ValueType == JsonValueType.String)
                                         .Select(v => v.GetString()).Where(s => s.Length > 0));
        }

        private static double Num(JsonObject obj, string name) =>
            double.TryParse(Json.Str(obj, name), out var n) ? n : 0;

        /// <summary>One Jellyfin item in the shape of a Plex metadata entry.</summary>
        public static JsonObject ToMeta(JsonObject item)
        {
            string id = Json.Str(item, "Id");
            var meta = new JsonObject { ["ratingKey"] = S(id), ["title"] = S(Json.Str(item, "Name")) };
            int year = Json.Int(item, "ProductionYear");
            if (year > 0) meta["year"] = N(year);
            switch (Json.Str(item, "Type"))
            {
                case "MusicAlbum":
                    meta["type"] = S("album");
                    string artist = Json.Str(item, "AlbumArtist");
                    meta["parentTitle"] = S(artist.Length > 0 ? artist : Names(item, "Artists"));
                    meta["thumb"] = S(Cover(id, item));
                    break;
                case "MusicArtist":
                    meta["type"] = S("artist");
                    meta["thumb"] = S(Cover(id, item));
                    break;
                case "Playlist":
                    meta["type"] = S("playlist");
                    meta["leafCount"] = N(Json.Int(item, "ChildCount"));
                    meta["composite"] = S(Cover(id, item));
                    break;
                default:
                    Track(id, item, meta);
                    break;
            }
            return meta;
        }

        private static void Track(string id, JsonObject item, JsonObject meta)
        {
            string albumId = Json.Str(item, "AlbumId");
            string albumArtist = Json.Str(item, "AlbumArtist");
            string artists = Names(item, "Artists");
            meta["type"] = S("track");
            meta["parentTitle"] = S(Json.Str(item, "Album"));
            meta["grandparentTitle"] = S(albumArtist.Length > 0 ? albumArtist : artists);
            meta["parentRatingKey"] = S(albumId);
            var artistItem = Json.Objects(item, "AlbumArtists").FirstOrDefault() ?? Json.Objects(item, "ArtistItems").FirstOrDefault();
            meta["grandparentRatingKey"] = S(Json.Str(artistItem, "Id"));
            meta["index"] = N(Json.Int(item, "IndexNumber"));
            meta["duration"] = N(Math.Floor(Num(item, "RunTimeTicks") / 10000));
            if (artists.Length > 0 && artists != albumArtist) meta["originalTitle"] = S(artists);
            string cover = albumId.Length > 0 && Json.Str(item, "AlbumPrimaryImageTag").Length > 0 ? $"/Items/{albumId}/Images/Primary" : Cover(id, item);
            meta["parentThumb"] = S(cover);
            meta["thumb"] = S(cover);

            var source = Json.Objects(item, "MediaSources").FirstOrDefault();
            var audio = Json.Objects(source, "MediaStreams").FirstOrDefault(s => Json.Str(s, "Type") == "Audio");
            string codec = Json.Str(audio, "Codec").ToLowerInvariant();
            // The player decides by container: the formats the phone plays itself go by their codec's name.
            string container = codec == "flac" || codec == "mp3" || codec == "aac" || codec == "alac" ? codec
                             : (Json.Str(source, "Container").Length > 0 ? Json.Str(source, "Container") : Json.Str(item, "Container")).Split(',')[0];
            var stream = new JsonObject
            {
                ["streamType"] = N(2),
                ["bitDepth"] = N(Json.Int(audio, "BitDepth")),
                ["samplingRate"] = N(Json.Int(audio, "SampleRate")),
                ["bitrate"] = N(Math.Floor(Num(audio, "BitRate") / 1000))
            };
            var part = new JsonObject { ["key"] = S($"/Audio/{id}/stream"), ["container"] = S(container), ["Stream"] = new JsonArray { stream } };
            meta["Media"] = new JsonArray
            {
                new JsonObject
                {
                    ["container"] = S(container), ["audioCodec"] = S(codec),
                    ["audioChannels"] = N(Math.Max(Json.Int(audio, "Channels"), audio != null ? 1 : 0)),
                    ["bitrate"] = N(Math.Floor(Num(source, "Bitrate") / 1000)),
                    ["Part"] = new JsonArray { part }
                }
            };
        }
    }
}
