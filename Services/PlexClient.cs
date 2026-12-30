using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using PlxFlow.Models;
using Windows.ApplicationModel.Core;
using Windows.Data.Json;
using Windows.Storage;
using Windows.UI.Core;
using Windows.Web;
using Windows.Web.Http;
using Windows.Web.Http.Filters;

namespace PlxFlow.Services
{
    /// <summary>
    /// Talks to plex.tv (sign-in, finding the server) and to the user's Plex Media Server
    /// (music library), and hands tracks to <see cref="PlexPlayer"/>.
    /// </summary>
    public sealed class PlexClient
    {
        public static PlexClient Instance { get; } = new PlexClient();

        private const string PlexTv = "https://plex.tv/api/v2";
        private const int ImageSize = 480;

        private readonly HttpClient _http;
        private readonly ApplicationDataContainer _settings = ApplicationData.Current.LocalSettings;
        private readonly string _clientId;
        private string _userToken;
        private string _serverToken;
        private string _serverId;
        private string _baseUrl;
        private string _musicSection;
        /// <summary>"jellyfin" for a Jellyfin server; empty for Plex.</summary>
        private string _serverKind;
        private string _jellyfinUser;

        public event Action<bool, string> ConnectionStateChanged;
        public event Action<Player> PlayerUpdated;

        public bool IsConnected { get; private set; }
        public string LastError { get; private set; } = "";
        public string ServerName { get; private set; } = "";
        public bool IsLoggedIn => !string.IsNullOrEmpty(_serverToken);
        public Player ActivePlayer => PlexPlayer.Instance.Snapshot();
        public string ServerUrl => _baseUrl ?? "";
        public bool IsJellyfin => _serverKind == "jellyfin";
        /// <summary>Where the active server keeps its downloads and local playlists; empty for the first one.</summary>
        public string Space { get; private set; } = "";

        private PlexClient()
        {
            var filter = new HttpBaseProtocolFilter { AllowUI = false };
            filter.CacheControl.WriteBehavior = HttpCacheWriteBehavior.NoCache;
            _http = new HttpClient(filter);

            _clientId = Setting("client_id");
            if (_clientId.Length == 0) _settings.Values["client_id"] = _clientId = Guid.NewGuid().ToString();
            _userToken = Setting("user_token");
            _serverToken = Setting("server_token");
            _serverId = Setting("server_id");
            _baseUrl = Setting("server_url");
            ServerName = Setting("server_name");
            _serverKind = Setting("server_kind");
            _jellyfinUser = Setting("jellyfin_user");
            Space = Setting("server_space");
            // Before servers were kept in a list, the one signed in to used the storage without a space.
            if (!_settings.Values.ContainsKey("servers") && (_baseUrl.Length > 0 || _userToken.Length > 0))
                SaveServers(new JsonArray { Snapshot() });

            PlexPlayer.Instance.StateChanged += () =>
                _ = DispatchUiAsync(() =>
                {
                    SaveSession(1);
                    var track = PlexPlayer.Instance.CurrentTrack;
                    LiveTile.Show(track, track == null ? "" : ResolveImageUrl(track.Thumb));
                    PlayerUpdated?.Invoke(PlexPlayer.Instance.Snapshot());
                });
        }

        private string Setting(string key) => _settings.Values[key] as string ?? "";

        public static async Task DispatchUiAsync(Action action)
        {
            var dispatcher = CoreApplication.MainView.CoreWindow.Dispatcher;
            if (dispatcher.HasThreadAccess) action();
            else await dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => action());
        }

        // ---------------------------------------------------------------- HTTP

        private sealed class Reply
        {
            public int Status;
            public string Body = "";
            public string Error;
            public bool Ok => Error == null && Status >= 200 && Status < 300;
        }

        private Task<Reply> SendAsync(HttpMethod method, string url, string token, int timeoutSeconds = 20) =>
            SendAsync(method, url, token, timeoutSeconds, null, IsJellyfin);

        private async Task<Reply> SendAsync(HttpMethod method, string url, string token, int timeoutSeconds, string body, bool jellyfin)
        {
            var reply = new Reply();
            try
            {
                var request = new HttpRequestMessage(method, new Uri(WireGuard.WireGuardManager.Instance.ProxyUrl(url)));
                request.Headers.Append("Accept", "application/json");
                if (body != null)
                    request.Content = new HttpStringContent(body, Windows.Storage.Streams.UnicodeEncoding.Utf8, "application/json");
                if (jellyfin)
                    request.Headers.Append("Authorization", Jellyfin.Authorization(_clientId, token));
                else
                {
                    request.Headers.Append("X-Plex-Product", "PlayFlow");
                    request.Headers.Append("X-Plex-Version", "0.1");
                    request.Headers.Append("X-Plex-Platform", "Windows");
                    request.Headers.Append("X-Plex-Device", "Windows phone");
                    request.Headers.Append("X-Plex-Device-Name", "PlayFlow");
                    request.Headers.Append("X-Plex-Client-Identifier", _clientId);
                    if (!string.IsNullOrEmpty(token)) request.Headers.Append("X-Plex-Token", token);
                }

                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds)))
                using (var response = await _http.SendRequestAsync(request).AsTask(cts.Token))
                {
                    reply.Status = (int)response.StatusCode;
                    // Decoded here as UTF-8: the server sends no charset, and the phone then assumes Latin-1.
                    var bytes = await response.Content.ReadAsBufferAsync().AsTask(cts.Token);
                    reply.Body = System.Text.Encoding.UTF8.GetString(bytes.ToArray());
                }
            }
            catch (OperationCanceledException)
            {
                reply.Error = "timed out";
            }
            catch (Exception ex)
            {
                reply.Error = WebError.GetStatus(ex.HResult).ToString();
            }
            return reply;
        }

        /// <summary>GET on the media server; returns the MediaContainer object or null.</summary>
        private async Task<JsonObject> GetAsync(string path)
        {
            if (string.IsNullOrEmpty(_baseUrl)) return null;
            if (IsJellyfin)
            {
                var box = await Jellyfin.ContainerAsync(path, _jellyfinUser, RequestAsync);
                // Objects built in code fail a cast in the shared reading code on the phone (.NET Native);
                // parsed ones, as Plex's are, do not. So the result is handed on as freshly parsed JSON.
                return box == null ? null : JsonObject.Parse(box.Stringify());
            }
            var root = await RequestAsync(path);
            if (root == null || !root.ContainsKey("MediaContainer")) return null;
            return root.GetNamedObject("MediaContainer");
        }

        /// <summary>GET on the media server; the whole reply, or null.</summary>
        private async Task<JsonObject> RequestAsync(string path)
        {
            var reply = await SendAsync(HttpMethod.Get, _baseUrl + path, _serverToken);
            SetConnected(reply.Error == null, reply.Error ?? "");
            if (!reply.Ok || !JsonObject.TryParse(reply.Body, out var root)) return null;
            return root;
        }

        /// <summary>A library listing: from the server, or from the tracks kept on the phone when it cannot be reached.</summary>
        private async Task<JsonObject> LibraryAsync(string path)
        {
            if (path.StartsWith(LocalPlaylists.PathPrefix)) return LocalPlaylists.Instance.Items(path);
            if (IsConnected)
            {
                var box = await GetAsync(path);
                if (box != null || IsConnected) return IsJellyfin ? box : WithAlbumCover(path, box);
            }
            return DownloadStore.Instance.Offline(path);
        }

        private static readonly System.Text.RegularExpressions.Regex AlbumChildren =
            new System.Text.RegularExpressions.Regex(@"^/library/metadata/([^/?]+)/children");

        /// <summary>
        /// In an album's track list every track shows the album's cover. Tracks may arrive without the album
        /// (no parentThumb), or pointing at another album entry with no art of its own, as merged editions do.
        /// </summary>
        private static JsonObject WithAlbumCover(string path, JsonObject box)
        {
            var match = AlbumChildren.Match(path);
            if (!match.Success || box == null) return box;
            string album = match.Groups[1].Value;
            string cover = Json.Str(box, "thumb");
            foreach (var meta in Json.Objects(box, "Metadata"))
            {
                if (Json.Str(meta, "parentRatingKey").Length == 0) meta["parentRatingKey"] = JsonValue.CreateStringValue(album);
                if (cover.Length > 0 && (Json.Str(meta, "parentThumb").Length == 0 || Json.Str(meta, "parentRatingKey") != album))
                    meta["parentThumb"] = JsonValue.CreateStringValue(cover);
            }
            return box;
        }

        private void SetConnected(bool connected, string error)
        {
            if (connected == IsConnected && error == LastError) return;
            IsConnected = connected;
            LastError = error;
            if (connected) Remember();
            _ = DispatchUiAsync(() =>
            {
                ConnectionStateChanged?.Invoke(connected, error);
                if (connected) DownloadStore.Instance.Resume();
            });
        }

        // ------------------------------------------------------------- Sign-in

        public sealed class LinkPin
        {
            public string Id = "";
            public string Code = "";
        }

        /// <summary>Asks plex.tv for a short code the user types in at plex.tv/link. Null when plex.tv is unreachable.</summary>
        public async Task<LinkPin> CreatePinAsync()
        {
            var reply = await SendAsync(HttpMethod.Post, PlexTv + "/pins?strong=false", null);
            LastError = reply.Error ?? (reply.Ok ? "" : $"plex.tv answered {reply.Status}");
            if (!reply.Ok || !JsonObject.TryParse(reply.Body, out var pin)) return null;
            return new LinkPin { Id = Json.Str(pin, "id"), Code = Json.Str(pin, "code") };
        }

        /// <summary>True once the code has been entered; the account token is then stored.</summary>
        public async Task<bool> CheckPinAsync(LinkPin pin)
        {
            var reply = await SendAsync(HttpMethod.Get, PlexTv + "/pins/" + pin.Id, null);
            if (!reply.Ok || !JsonObject.TryParse(reply.Body, out var json)) return false;
            string token = Json.Str(json, "authToken");
            if (token.Length == 0) return false;
            _settings.Values["user_token"] = _userToken = token;
            return true;
        }

        /// <summary>Finds the account's media server and the best address to reach it from here.</summary>
        public async Task<AuthResult> ConnectAsync()
        {
            if (string.IsNullOrEmpty(_userToken)) return Fail("Not signed in");

            var reply = await SendAsync(HttpMethod.Get, PlexTv + "/resources?includeHttps=1&includeRelay=1", _userToken);
            if (reply.Status == 401)
            {
                Logout();
                return Fail("The Plex sign-in has expired");
            }
            if (!reply.Ok || !JsonArray.TryParse(reply.Body, out var resources))
                return Fail(reply.Error != null ? "Could not reach plex.tv" : $"plex.tv answered {reply.Status}");

            var servers = resources.Where(v => v.ValueType == JsonValueType.Object).Select(v => v.GetObject())
                .Where(s => Json.Str(s, "provides").Contains("server"))
                // The server used last time first, then the user's own before shared ones.
                .OrderByDescending(s => Json.Str(s, "clientIdentifier") == _serverId)
                .ThenByDescending(s => Json.Str(s, "owned") == "true")
                .ToList();
            if (servers.Count == 0) return Fail("No Plex Media Server on this account");

            foreach (var server in servers)
            {
                string token = Json.Str(server, "accessToken");
                string url = await FirstReachableAsync(Json.Objects(server, "connections"), token);
                if (url == null) continue;

                _settings.Values["server_url"] = _baseUrl = url;
                _settings.Values["server_token"] = _serverToken = token;
                _settings.Values["server_id"] = _serverId = Json.Str(server, "clientIdentifier");
                _settings.Values["server_name"] = ServerName = Json.Str(server, "name");
                _musicSection = null;
                SetConnected(true, "");
                return new AuthResult { Success = true };
            }
            return Fail($"Could not reach {Json.Str(servers[0], "name")}");
        }

        private AuthResult Fail(string error)
        {
            SetConnected(false, error);
            return new AuthResult { Error = error };
        }

        /// <summary>Probes every advertised address at once and returns the most direct one that answers.</summary>
        private async Task<string> FirstReachableAsync(IEnumerable<JsonObject> connections, string token)
        {
            var all = connections.ToList();
            var candidates = all
                .Select(c => new
                {
                    Uri = Json.Str(c, "uri"),
                    Rank = Json.Str(c, "relay") == "true" ? 3 : Json.Str(c, "local") == "true" ? 0 : 2
                })
                .Where(c => c.Uri.Length > 0)
                .ToList();

            // With the WireGuard tunnel on, the server's address on its own network is reachable from
            // anywhere. It is asked over plain http, which is all the tunnel carries; WireGuard encrypts it.
            var wg = WireGuard.WireGuardManager.Instance;
            if (wg.IsEnabled && await wg.EnsureTunnelUpAsync())
            {
                candidates.AddRange(all
                    .Where(c => Json.Str(c, "local") == "true" && Json.Str(c, "relay") != "true")
                    .Select(c => new { Address = Json.Str(c, "address"), Port = Json.Str(c, "port") })
                    .Where(c => c.Port.Length > 0 && System.Net.IPAddress.TryParse(c.Address, out var ip) &&
                                ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && wg.ShouldTunnel(c.Address))
                    .Select(c => new { Uri = $"http://{c.Address}:{c.Port}", Rank = 1 }));
            }
            var probes = candidates.Select(c => SendAsync(HttpMethod.Get, c.Uri + "/identity", token, 8)).ToList();
            var replies = await Task.WhenAll(probes);
            return candidates.Where((c, i) => replies[i].Ok).OrderBy(c => c.Rank).Select(c => c.Uri).FirstOrDefault();
        }

        /// <summary>Signs in to a Jellyfin server with its address, a user name and a password.</summary>
        public async Task<AuthResult> SignInJellyfinAsync(string address, string user, string password)
        {
            string url = (address ?? "").Trim().TrimEnd('/');
            if (url.Length == 0) return Fail("Enter the server's address");
            if (!url.Contains("://")) url = "http://" + url;
            if (!Uri.TryCreate(url, UriKind.Absolute, out _)) return Fail("That is not a server address");
            var wg = WireGuard.WireGuardManager.Instance;
            if (wg.IsEnabled) await wg.EnsureTunnelUpAsync();
            var reply = await SendAsync(HttpMethod.Post, url + "/Users/AuthenticateByName", null, 20, Jellyfin.SignInBody(user.Trim(), password), true);
            if (reply.Status == 401) return Fail("Wrong user name or password");
            if (!reply.Ok) return Fail(reply.Error != null ? "Could not reach the server" : $"The server answered {reply.Status}. Is this a Jellyfin address?");
            if (!JsonObject.TryParse(reply.Body, out var auth)) return Fail("This does not look like a Jellyfin server");
            string token = Json.Str(auth, "AccessToken");
            string userId = auth.ContainsKey("User") ? Json.Str(auth.GetNamedObject("User"), "Id") : "";
            if (token.Length == 0 || userId.Length == 0) return Fail("This does not look like a Jellyfin server");
            var infoReply = await SendAsync(HttpMethod.Get, url + "/System/Info/Public", null, 8, null, true);
            JsonObject.TryParse(infoReply.Body, out var info);
            string name = Json.Str(info, "ServerName");

            _serverKind = "jellyfin"; _jellyfinUser = userId; _baseUrl = url; _serverToken = token;
            _serverId = Json.Str(auth, "ServerId");
            ServerName = name.Length > 0 ? name : "Jellyfin";
            _settings.Values["server_kind"] = _serverKind;
            _settings.Values["jellyfin_user"] = _jellyfinUser;
            _settings.Values["server_url"] = _baseUrl;
            _settings.Values["server_token"] = _serverToken;
            _settings.Values["server_id"] = _serverId;
            _settings.Values["server_name"] = ServerName;
            _musicSection = null;
            SetConnected(true, "");
            return new AuthResult { Success = true };
        }

        /// <summary>Reconnects at startup or after resume: the saved address first, a fresh lookup if the network changed.</summary>
        public async Task<AuthResult> ConnectWithSavedSessionAsync()
        {
            if (!string.IsNullOrEmpty(_baseUrl) && !string.IsNullOrEmpty(_serverToken))
            {
                var reply = await SendAsync(HttpMethod.Get, _baseUrl + (IsJellyfin ? "/System/Info" : "/identity"), _serverToken, 6);
                if (reply.Ok)
                {
                    SetConnected(true, "");
                    return new AuthResult { Success = true };
                }
            }
            // A Jellyfin server has no directory to look it up in again; it is just unreachable for now.
            if (IsJellyfin) return Fail($"Could not reach {ServerName}");
            return await ConnectAsync();
        }

        /// <summary>Looks the server up again, after the tunnel was switched on, off or reconfigured.</summary>
        public Task<AuthResult> ReconnectAsync() => IsJellyfin ? ConnectWithSavedSessionAsync() : ConnectAsync();

        // ------------------------------------------------------------- Servers

        /// <summary>A server signed in to on this phone; Space names its own downloads and local playlists.</summary>
        public sealed class SavedServer
        {
            public string Space = "";
            public string Name = "";
            public string Kind = "";
            public bool Active;
        }

        private JsonArray Servers() =>
            JsonArray.TryParse(Setting("servers"), out var list) ? list : new JsonArray();

        private void SaveServers(JsonArray list) => _settings.Values["servers"] = list.Stringify();

        private JsonObject Snapshot() => new JsonObject
        {
            ["space"] = JsonValue.CreateStringValue(Space ?? ""),
            ["kind"] = JsonValue.CreateStringValue(_serverKind ?? ""),
            ["name"] = JsonValue.CreateStringValue(ServerName ?? ""),
            ["id"] = JsonValue.CreateStringValue(_serverId ?? ""),
            ["url"] = JsonValue.CreateStringValue(_baseUrl ?? ""),
            ["token"] = JsonValue.CreateStringValue(_serverToken ?? ""),
            ["user_token"] = JsonValue.CreateStringValue(_userToken ?? ""),
            ["jellyfin_user"] = JsonValue.CreateStringValue(_jellyfinUser ?? "")
        };

        private static IEnumerable<JsonObject> Objects(JsonArray list) =>
            list.Where(v => v.ValueType == JsonValueType.Object).Select(v => v.GetObject());

        /// <summary>Keeps the active server's details in the list, once it has a name.</summary>
        private void Remember()
        {
            if (string.IsNullOrEmpty(ServerName)) return;
            var list = Objects(Servers()).ToList();
            var now = Snapshot();
            int at = list.FindIndex(s => Json.Str(s, "space") == Space);
            if (at >= 0 && list[at].Stringify() == now.Stringify()) return;
            if (at >= 0) list[at] = now; else list.Add(now);
            var array = new JsonArray();
            foreach (var s in list) array.Add(s);
            SaveServers(array);
        }

        public List<SavedServer> SavedServers() => Objects(Servers()).Select(s => new SavedServer
        {
            Space = Json.Str(s, "space"),
            Name = Json.Str(s, "name"),
            Kind = Json.Str(s, "kind") == "jellyfin" ? "Jellyfin" : "Plex",
            Active = Json.Str(s, "space") == Space
        }).ToList();

        /// <summary>Makes a saved server the active one. Call ConnectWithSavedSessionAsync afterwards.</summary>
        public async Task SwitchToAsync(string space)
        {
            var entry = Objects(Servers()).FirstOrDefault(s => Json.Str(s, "space") == space);
            if (entry != null) await LoadAsync(entry);
        }

        /// <summary>Leaves the active server saved and starts with no session, to sign in to another one.</summary>
        public Task BeginAddingAsync() =>
            LoadAsync(new JsonObject { ["space"] = JsonValue.CreateStringValue(Guid.NewGuid().ToString("N").Substring(0, 8)) });

        private async Task LoadAsync(JsonObject entry)
        {
            PlexPlayer.Instance.Clear();
            Space = Json.Str(entry, "space"); _serverKind = Json.Str(entry, "kind"); ServerName = Json.Str(entry, "name");
            _serverId = Json.Str(entry, "id"); _baseUrl = Json.Str(entry, "url"); _serverToken = Json.Str(entry, "token");
            _userToken = Json.Str(entry, "user_token"); _jellyfinUser = Json.Str(entry, "jellyfin_user");
            _musicSection = null;
            _settings.Values["server_space"] = Space;
            _settings.Values["server_kind"] = _serverKind;
            _settings.Values["server_name"] = ServerName;
            _settings.Values["server_id"] = _serverId;
            _settings.Values["server_url"] = _baseUrl;
            _settings.Values["server_token"] = _serverToken;
            _settings.Values["user_token"] = _userToken;
            _settings.Values["jellyfin_user"] = _jellyfinUser;
            await DownloadStore.Instance.OpenAsync(Space);
            await LocalPlaylists.Instance.OpenAsync(Space);
            IsConnected = true;
            SetConnected(false, "");
        }

        /// <summary>
        /// Signs out of the active server: forgets it and removes its downloads. Another saved server,
        /// if there is one, becomes active; true when that happened.
        /// </summary>
        public async Task<bool> LogoutAsync()
        {
            PlexPlayer.Instance.Clear();
            await DownloadStore.Instance.RemoveAllAsync();
            await DeleteSessionAsync(SessionFile);
            var rest = Objects(Servers()).Where(s => Json.Str(s, "space") != Space).ToList();
            var array = new JsonArray();
            foreach (var s in rest) array.Add(s);
            SaveServers(array);
            if (rest.Count > 0) { await LoadAsync(rest[0]); return true; }
            await LoadAsync(new JsonObject { ["space"] = JsonValue.CreateStringValue("") });
            return false;
        }

        /// <summary>Signs out of everything, when plex.tv says the sign-in has expired.</summary>
        public void Logout() => _ = LogoutAsync();

        // ------------------------------------------------------------- Library

        private async Task<string> MusicSectionAsync()
        {
            if (_musicSection != null) return _musicSection;
            var box = await GetAsync("/library/sections");
            var music = Json.Objects(box, "Directory").FirstOrDefault(d => Json.Str(d, "type") == "artist");
            return _musicSection = music != null ? Json.Str(music, "key") : null;
        }

        /// <param name="type">Plex metadata type: 8 artist, 9 album, 10 track.</param>
        private async Task<List<MediaListItem>> FetchSectionAsync(int type, string search, int limit)
        {
            string section = IsConnected ? await MusicSectionAsync() : null;
            if (section == null)
            {
                if (IsConnected) return new List<MediaListItem>();
                section = "offline";
            }
            string path = $"/library/sections/{section}/all?type={type}&sort=titleSort" +
                          $"&X-Plex-Container-Start=0&X-Plex-Container-Size={limit}";
            if (string.IsNullOrWhiteSpace(search)) return ToItems(await LibraryAsync(path), null);

            // A search also finds albums by their artist, and songs by their artist or album.
            // Offline, the one "title" request is answered from the saved tracks and covers all of these.
            string term = Uri.EscapeDataString(search.Trim());
            var fields = new List<string> { "title" };
            if (IsConnected && type != 8) fields.Add("artist.title");
            if (IsConnected && type == 10) fields.Add("album.title");
            var found = new List<MediaListItem>();
            foreach (string field in fields)
                foreach (var item in ToItems(await LibraryAsync($"{path}&{field}={term}"), null))
                    if (!found.Any(f => f.Id == item.Id)) found.Add(item);
            return found;
        }

        public Task<List<MediaListItem>> FetchAlbumsAsync(string search = null, int limit = 500) => FetchSectionAsync(9, search, limit);
        public Task<List<MediaListItem>> FetchArtistsAsync(string search = null, int limit = 500) => FetchSectionAsync(8, search, limit);
        public Task<List<MediaListItem>> FetchTracksAsync(string search = null, int limit = 500) => FetchSectionAsync(10, search, limit);

        public async Task<List<MediaListItem>> FetchPlaylistsAsync(string search = null)
        {
            string path = "/playlists?playlistType=audio";
            if (!string.IsNullOrWhiteSpace(search)) path += "&title=" + Uri.EscapeDataString(search.Trim());
            return ToItems(await LibraryAsync(path), null);
        }

        /// <summary>The playlists kept on this phone.</summary>
        public List<MediaListItem> FetchLocalPlaylists(string search = null)
        {
            return ToItems(LocalPlaylists.Instance.Container(string.IsNullOrWhiteSpace(search) ? null : search.Trim()), null);
        }

        public async Task<List<MediaListItem>> FetchAlbumTracksAsync(string albumId)
        {
            string path = $"/library/metadata/{albumId}/children";
            return ToItems(await LibraryAsync(path), path);
        }

        public async Task<List<MediaListItem>> FetchPlaylistTracksAsync(string playlistId)
        {
            string path = LocalPlaylists.IsLocal(playlistId) ? LocalPlaylists.ItemsPath(playlistId) : $"/playlists/{playlistId}/items";
            return ToItems(await LibraryAsync(path), path);
        }

        public async Task<List<MediaListItem>> FetchArtistAlbumsAsync(string artistId)
        {
            return ToItems(await LibraryAsync($"/library/metadata/{artistId}/children"), null);
        }

        /// <param name="containerPath">
        /// For track lists that belong to an album or playlist: tapping a track then plays the whole
        /// list from that track on.
        /// </param>
        private List<MediaListItem> ToItems(JsonObject box, string containerPath)
        {
            var items = new List<MediaListItem>();
            foreach (var meta in Json.Objects(box, "Metadata"))
            {
                string id = Json.Str(meta, "ratingKey");
                var item = new MediaListItem
                {
                    Id = id,
                    Kind = Json.Str(meta, "type"),
                    Title = Json.Str(meta, "title"),
                    Year = Json.Int(meta, "year"),
                    Duration = Json.Int(meta, "duration") / 1000
                };
                string thumb = Json.Str(meta, "thumb");
                switch (item.Kind)
                {
                    case "album":
                        item.Subtitle = Json.Str(meta, "parentTitle");
                        item.Detail = item.Year > 0 ? item.Year.ToString() : "";
                        item.Uri = $"/library/metadata/{id}/children";
                        break;
                    case "artist":
                        item.Subtitle = "Artist";
                        item.Uri = $"/library/metadata/{id}/allLeaves";
                        break;
                    case "playlist":
                        bool local = LocalPlaylists.IsLocal(id);
                        item.Subtitle = local ? "Local playlist" : "Playlist";
                        int count = Json.Int(meta, "leafCount");
                        item.Detail = count == 1 ? "1 track" : $"{count} tracks";
                        item.Uri = local ? LocalPlaylists.ItemsPath(id) : $"/playlists/{id}/items";
                        thumb = Json.Str(meta, "composite");
                        break;
                    default:
                        item.Kind = "track";
                        item.Subtitle = TrackArtist(meta);
                        item.Detail = item.DurationFormatted;
                        item.TrackNumber = Json.Int(meta, "index");
                        item.Uri = containerPath != null ? $"{containerPath}#{id}" : $"/library/metadata/{id}";
                        item.DownloadState = DownloadStore.Instance.TrackState(id);
                        thumb = TrackCover(meta);
                        break;
                }
                item.ImageUrl = thumb;
                item.ResolvedImageUrl = ResolveImageUrl(thumb);
                items.Add(item);
            }
            return items;
        }

        private static string TrackArtist(JsonObject meta)
        {
            string artist = Json.Str(meta, "originalTitle");
            return artist.Length > 0 ? artist : Json.Str(meta, "grandparentTitle");
        }

        /// <summary>Square cover of a fixed size, scaled by the server so lists stay light on mobile data.</summary>
        public string ResolveImageUrl(string thumb)
        {
            if (string.IsNullOrEmpty(thumb)) return "";
            return DownloadStore.Instance.LocalCover(thumb) ?? RemoteImageUrl(thumb);
        }

        public string RemoteImageUrl(string thumb)
        {
            if (string.IsNullOrEmpty(_baseUrl)) return "";
            if (IsJellyfin) return WireGuard.WireGuardManager.Instance.ProxyUrl(Jellyfin.ImageUrl(_baseUrl, thumb, ImageSize, Uri.EscapeDataString(_serverToken)));
            return WireGuard.WireGuardManager.Instance.ProxyUrl(
                   $"{_baseUrl}/photo/:/transcode?width={ImageSize}&height={ImageSize}&minSize=1&upscale=1" +
                   $"&url={Uri.EscapeDataString(thumb)}&X-Plex-Token={Uri.EscapeDataString(_serverToken)}");
        }

        // ------------------------------------------------------------ Playback

        /// <summary>
        /// Plays what <see cref="MediaListItem.Uri"/> points at: a track, or every track of an album,
        /// artist or playlist. "path#ratingKey" starts the list at that track.
        /// </summary>
        /// <summary>
        /// Adds what <see cref="MediaListItem.Uri"/> points at to the end of the queue: every track of an
        /// album, artist or playlist, or for "path#ratingKey" that one track. Returns how many were added.
        /// </summary>
        public async Task<int> EnqueueAsync(string uri, bool next = false)
        {
            var tracks = (await TrackMetasAsync(uri)).Select(ToTrack).ToList();
            if (tracks.Count > 0)
                await DispatchUiAsync(() =>
                {
                    if (next) PlexPlayer.Instance.InsertNext(tracks, StreamUri, ResolveImageUrl);
                    else PlexPlayer.Instance.Append(tracks, StreamUri, ResolveImageUrl);
                });
            return tracks.Count;
        }

        /// <summary>Adds what <see cref="MediaListItem.Uri"/> points at to a playlist on the phone; returns how many tracks were new to it.</summary>
        public async Task<int> AddToLocalPlaylistAsync(string playlistId, string uri)
        {
            var metas = await TrackMetasAsync(uri);
            int added = 0;
            await DispatchUiAsync(() =>
            {
                added = LocalPlaylists.Instance.Add(playlistId, metas);
                if (added > 0) KeepLocalPlaylist(playlistId);
            });
            return added;
        }

        /// <summary>The text of a QR code that shares a local playlist with another device on the same server.</summary>
        public string ShareLocalPlaylist(string playlistId) =>
            Share.PlaylistText(_serverId ?? "", LocalPlaylists.Instance.Name(playlistId),
                LocalPlaylists.Instance.TrackMetas(playlistId).Select(m => Json.Str(m, "ratingKey")));

        /// <summary>
        /// Makes a local playlist from one shared by QR code: the songs are looked up on this server, in
        /// order. Returns how many were found; -1 when the code comes from another server.
        /// </summary>
        public async Task<int> ImportSharedPlaylistAsync(Share.Playlist shared)
        {
            if (shared.Server.Length > 0 && !string.IsNullOrEmpty(_serverId) && shared.Server != _serverId) return -1;
            var byKey = new Dictionary<string, JsonObject>();
            for (int i = 0; i < shared.Keys.Count; i += 100)
                foreach (var m in Json.Objects(await LibraryAsync("/library/metadata/" + string.Join(",", shared.Keys.Skip(i).Take(100))), "Metadata"))
                    if (ToTrack(m).PartKey.Length > 0) byKey[Json.Str(m, "ratingKey")] = m;
            var metas = shared.Keys.Where(byKey.ContainsKey).Select(k => byKey[k]).ToList();
            if (metas.Count == 0) return 0;
            int added = 0;
            await DispatchUiAsync(() => added = LocalPlaylists.Instance.Add(LocalPlaylists.Instance.Create(shared.Name), metas));
            return added;
        }

        /// <summary>The playable tracks' metadata behind a <see cref="MediaListItem.Uri"/>; "path#ratingKey" is that one track.</summary>
        private async Task<List<JsonObject>> TrackMetasAsync(string uri)
        {
            if (string.IsNullOrEmpty(uri)) return new List<JsonObject>();
            string[] parts = uri.Split('#');
            return Json.Objects(await LibraryAsync(parts[0]), "Metadata")
                .Where(m => ToTrack(m).PartKey.Length > 0 && (parts.Length == 1 || Json.Str(m, "ratingKey") == parts[1])).ToList();
        }

        /// <summary>
        /// Brings a downloaded local playlist in line with its songs: new ones download, removed ones
        /// go unless something else saved keeps them. Nothing when the playlist is not downloaded.
        /// </summary>
        public void KeepLocalPlaylist(string playlistId)
        {
            if (DownloadStore.Instance.Status(playlistId) == null) return;
            var metas = LocalPlaylists.Instance.TrackMetas(playlistId);
            if (metas.Count == 0) { _ = DownloadStore.Instance.RemoveAsync(playlistId); return; }
            DownloadStore.Instance.Add(LocalGroup(playlistId), metas);
        }

        private static JsonObject LocalGroup(string playlistId)
        {
            var group = new JsonObject();
            group["ratingKey"] = JsonValue.CreateStringValue(playlistId);
            group["type"] = JsonValue.CreateStringValue("playlist");
            group["title"] = JsonValue.CreateStringValue(LocalPlaylists.Instance.Name(playlistId));
            var row = Json.Objects(LocalPlaylists.Instance.Container(null), "Metadata").FirstOrDefault(m => Json.Str(m, "ratingKey") == playlistId);
            group["composite"] = JsonValue.CreateStringValue(Json.Str(row, "composite"));
            return group;
        }

        /// <summary>The original file of a song, for the hi-res check: the copy on the phone, else the server's.</summary>
        public async Task<OriginalFile> OriginalFileAsync(string ratingKey)
        {
            var meta = Json.Objects(await LibraryAsync("/library/metadata/" + ratingKey), "Metadata").FirstOrDefault();
            if (meta == null) return null;
            var track = ToTrack(meta);
            var local = DownloadStore.Instance.LocalFile(ratingKey);
            if (local != null && !track.NeedsConversion) return new OriginalFile(local, track.Container);
            if (string.IsNullOrEmpty(_baseUrl) || track.PartKey.Length == 0) return null;
            return new OriginalFile(new Uri(WireGuard.WireGuardManager.Instance.ProxyUrl($"{_baseUrl}{track.PartKey}?X-Plex-Token={Uri.EscapeDataString(_serverToken)}")), track.Container);
        }

        public sealed class OriginalFile
        {
            public Uri Uri { get; }
            public string Codec { get; }
            public OriginalFile(Uri uri, string codec) { Uri = uri; Codec = codec ?? ""; }
        }

        public async Task PlayMediaAsync(string uri, bool shuffle = false)
        {
            if (string.IsNullOrEmpty(uri)) return;
            string[] parts = uri.Split('#');
            var box = await LibraryAsync(parts[0]);
            var tracks = Json.Objects(box, "Metadata").Select(ToTrack).Where(t => t.PartKey.Length > 0).ToList();
            if (tracks.Count == 0) return;

            int start = parts.Length > 1 ? Math.Max(0, tracks.FindIndex(t => t.RatingKey == parts[1])) : 0;
            var player = PlexPlayer.Instance;
            await DispatchUiAsync(() =>
            {
                player.Play(tracks, start, StreamUri, ResolveImageUrl);
                if (shuffle) player.SetShuffle(true);
            });
        }

        // ------------------------------------------------------- Last session

        /// <summary>The queue, song and position last played on the active server, kept so the app reopens there.</summary>
        private string SessionFile => string.IsNullOrEmpty(Space) ? "session.json" : $"session_{Space}.json";
        private DateTime _sessionSaved = DateTime.MinValue;
        private Task _sessionWrite = Task.CompletedTask;
        private bool _restoring;

        /// <summary>Saves the queue and position, at most once every <paramref name="minGapSeconds"/>.</summary>
        public void SaveSession(double minGapSeconds)
        {
            var player = PlexPlayer.Instance;
            var queue = player.Queue;
            int index = player.CurrentIndex;
            if (_restoring || queue.Count == 0 || index < 0) return;
            if ((DateTime.UtcNow - _sessionSaved).TotalSeconds < minGapSeconds) return;
            _sessionSaved = DateTime.UtcNow;
            var keys = new JsonArray();
            foreach (var track in queue) keys.Add(JsonValue.CreateStringValue(track.RatingKey));
            string json = new JsonObject
            {
                ["keys"] = keys,
                ["index"] = JsonValue.CreateNumberValue(index),
                ["position"] = JsonValue.CreateNumberValue(Math.Floor(player.PositionSec))
            }.Stringify();
            _sessionWrite = WriteSessionAfterAsync(_sessionWrite, SessionFile, json);
        }

        private static async Task WriteSessionAfterAsync(Task previous, string name, string json)
        {
            await previous;
            try
            {
                var file = await ApplicationData.Current.LocalFolder.CreateFileAsync(name, CreationCollisionOption.ReplaceExisting);
                await FileIO.WriteTextAsync(file, json);
            }
            catch { }
        }

        private async Task DeleteSessionAsync(string name)
        {
            await _sessionWrite;
            try { if (await ApplicationData.Current.LocalFolder.TryGetItemAsync(name) is StorageFile file) await file.DeleteAsync(); }
            catch { }
        }

        /// <summary>
        /// With nothing queued, loads the last session of the active server paused at its position.
        /// True when a queue was restored. Tracks the server no longer has are left out.
        /// </summary>
        public async Task<bool> RestoreSessionAsync()
        {
            if (_restoring || PlexPlayer.Instance.Queue.Count > 0 || !IsLoggedIn) return false;
            _restoring = true;
            try
            {
                if (!(await ApplicationData.Current.LocalFolder.TryGetItemAsync(SessionFile) is StorageFile file)) return false;
                if (!JsonObject.TryParse(await FileIO.ReadTextAsync(file), out var saved)) return false;
                var keys = saved.ContainsKey("keys") && saved.GetNamedValue("keys").ValueType == JsonValueType.Array
                    ? saved.GetNamedArray("keys").Where(v => v.ValueType == JsonValueType.String).Select(v => v.GetString()).ToList()
                    : new List<string>();
                int index = Json.Int(saved, "index");
                if (keys.Count == 0 || index < 0 || index >= keys.Count) return false;
                string current = keys[index];

                var metas = new Dictionary<string, JsonObject>();
                for (int i = 0; i < keys.Count; i += 100)
                {
                    var box = await LibraryAsync("/library/metadata/" + string.Join(",", keys.Skip(i).Take(100)));
                    foreach (var meta in Json.Objects(box, "Metadata")) metas[Json.Str(meta, "ratingKey")] = meta;
                }
                var tracks = keys.Where(metas.ContainsKey).Select(k => ToTrack(metas[k])).Where(t => t.PartKey.Length > 0).ToList();
                int start = tracks.FindIndex(t => t.RatingKey == current);
                if (start < 0) return false;
                double position = Json.Int(saved, "position");
                bool done = false;
                await DispatchUiAsync(() =>
                {
                    if (PlexPlayer.Instance.Queue.Count > 0) return;   // something was started meanwhile
                    PlexPlayer.Instance.Play(tracks, start, StreamUri, ResolveImageUrl, autoPlay: false, startAt: position);
                    done = true;
                });
                return done;
            }
            catch { return false; }
            finally { _restoring = false; }
        }

        /// <summary>
        /// Fills in a track's sample rate and bit depth, which the server leaves out of lists and
        /// only gives when asked about that one track. Once per track; quietly nothing when offline.
        /// </summary>
        public async Task LoadQualityAsync(PlexTrack track)
        {
            if (track == null || track.SampleRate > 0 || !IsConnected) return;
            try
            {
                var meta = Json.Objects(await GetAsync("/library/metadata/" + track.RatingKey), "Metadata").FirstOrDefault();
                var part = Json.Objects(Json.Objects(meta, "Media").FirstOrDefault(), "Part").FirstOrDefault();
                var audio = Json.Objects(part, "Stream").FirstOrDefault(s => Json.Int(s, "streamType") == 2);
                if (audio == null) return;
                track.SampleRate = Json.Int(audio, "samplingRate");
                track.BitDepth = Json.Int(audio, "bitDepth");
                if (track.Bitrate == 0) track.Bitrate = Json.Int(audio, "bitrate");
            }
            catch { }
        }

        /// <summary>
        /// A track's cover: its album's, as on the album page. A track's own "thumb" is art embedded in the
        /// file, which the server may list yet fail to serve, so it is used only for tracks with no album.
        /// </summary>
        private static string TrackCover(JsonObject meta)
        {
            string named = Json.Str(meta, "parentThumb");
            if (named.Length > 0) return named;
            // Newer servers list the cover the album really uses here, even when it is the artist's
            // picture and the track names no parentThumb.
            string poster = Json.CoverPoster(meta);
            if (poster.Length > 0) return poster;
            string album = Json.Str(meta, "parentRatingKey");
            if (album.Length > 0) return $"/library/metadata/{album}/thumb";
            string own = Json.Str(meta, "thumb");
            return own.Length > 0 ? own : Json.Str(meta, "grandparentThumb");
        }

        private static PlexTrack ToTrack(JsonObject meta)
        {
            var media = Json.Objects(meta, "Media").FirstOrDefault();
            string key = Json.Str(meta, "ratingKey");
            return new PlexTrack
            {
                RatingKey = key,
                Title = Json.Str(meta, "title"),
                Artist = TrackArtist(meta),
                Album = Json.Str(meta, "parentTitle"),
                AlbumKey = Json.Str(meta, "parentRatingKey"),
                ArtistKey = Json.Str(meta, "grandparentRatingKey"),
                Thumb = TrackCover(meta),
                DurationSec = Json.Int(meta, "duration") / 1000,
                TrackNumber = Json.Int(meta, "index"),
                PartKey = Json.Str(Json.Objects(media, "Part").FirstOrDefault(), "key"),
                Container = Json.Str(media, "audioCodec"),
                Bitrate = Json.Int(media, "bitrate"),
                Downloaded = DownloadStore.Instance.LocalFile(key) != null
            };
        }

        /// <summary>Keeps an album or playlist on the phone. False when its track list could not be read.</summary>
        public Task<bool> DownloadAsync(MediaListItem item)
        {
            if (!LocalPlaylists.IsLocal(item.Id)) return KeepAsync(item.Id, item.Kind, item, item.Uri);
            var metas = LocalPlaylists.Instance.TrackMetas(item.Id);
            if (metas.Count == 0) return Task.FromResult(false);
            DownloadStore.Instance.Add(LocalGroup(item.Id), metas);
            return Task.FromResult(true);
        }

        /// <summary>Keeps one song on the phone.</summary>
        public Task<bool> DownloadTrackAsync(MediaListItem item)
        {
            return KeepAsync(DownloadStore.SingleId(item.Id), "track", item, $"/library/metadata/{item.Id}");
        }

        private async Task<bool> KeepAsync(string groupId, string kind, MediaListItem item, string tracksPath)
        {
            var tracks = Json.Objects(await GetAsync(tracksPath), "Metadata").Where(m => ToTrack(m).PartKey.Length > 0).ToList();
            if (tracks.Count == 0) return false;

            var group = new JsonObject();
            group["ratingKey"] = JsonValue.CreateStringValue(groupId);
            group["type"] = JsonValue.CreateStringValue(kind);
            group["title"] = JsonValue.CreateStringValue(item.Title);
            if (item.Kind == "playlist") group["composite"] = JsonValue.CreateStringValue(item.ImageUrl);
            DownloadStore.Instance.Add(group, tracks);
            return true;
        }

        /// <summary>Where a track downloads from, and the file extension of what arrives.</summary>
        public Uri DownloadSource(JsonObject meta, out string extension)
        {
            var track = ToTrack(meta);
            extension = track.NeedsConversion ? "flac" : new string(track.PartKey.Substring(track.PartKey.LastIndexOf('.') + 1).Where(char.IsLetterOrDigit).ToArray());
            if (extension.Length == 0 || extension.Length > 5) extension = track.Container;
            return RemoteStreamUri(track);
        }

        private Uri StreamUri(PlexTrack track) => DownloadStore.Instance.LocalFile(track.RatingKey) ?? RemoteStreamUri(track);

        private Uri RemoteStreamUri(PlexTrack track) => RemoteStreamUri(track, track.NeedsConversion);

        private Uri RemoteStreamUri(PlexTrack track, bool convert)
        {
            var wg = WireGuard.WireGuardManager.Instance;
            string server = ServerStreamUri(track, convert).AbsoluteUri;
            // Jellyfin sends converted FLAC as one plain stream; only Plex's HLS needs the relay.
            return new Uri(convert && !IsJellyfin ? wg.FlacRelayUrl(server) : wg.ProxyUrl(server));
        }

        /// <summary>
        /// What the phone decodes for AirPlay: FLAC as it is (a downloaded copy when there is one), and
        /// everything else (MP3, AAC, ...) converted by the server to FLAC, since only FLAC is decoded here.
        /// </summary>
        public Uri AirPlayStreamUri(PlexTrack track) =>
            track.Container == "flac" ? StreamUri(track) : RemoteStreamUri(track, true);

        private Uri ServerStreamUri(PlexTrack track, bool convert)
        {
            string token = Uri.EscapeDataString(_serverToken);
            if (IsJellyfin) return new Uri(convert ? Jellyfin.FlacUrl(_baseUrl, track.RatingKey, token) : Jellyfin.StreamUrl(_baseUrl, track.RatingKey, token));
            if (!convert) return new Uri($"{_baseUrl}{track.PartKey}?X-Plex-Token={token}");

            // Lossless, in stereo. The server only makes FLAC as HLS (over plain HTTP it answers with MP3
            // whatever is asked), so this address is a playlist; HlsFlac turns it back into one .flac stream.
            const string profile = "add-transcode-target(type=musicProfile&context=streaming&protocol=hls&container=mp4&audioCodec=flac)" +
                                   "+add-limitation(scope=musicCodec&scopeName=*&type=upperBound&name=audio.channels&value=2)";
            return new Uri($"{_baseUrl}/music/:/transcode/universal/start.m3u8" +
                           $"?path={Uri.EscapeDataString("/library/metadata/" + track.RatingKey)}&mediaIndex=0&partIndex=0" +
                           "&protocol=hls&directPlay=0&directStream=0&audioChannelCount=2&hasMDE=1" +
                           $"&session={Guid.NewGuid()}&X-Plex-Client-Profile-Extra={Uri.EscapeDataString(profile)}" +
                           $"&X-Plex-Client-Identifier={_clientId}&X-Plex-Product=PlayFlow&X-Plex-Platform=Windows&X-Plex-Token={token}");
        }

        /// <summary>
        /// Why a Cast device could not stream from the server by itself, or null when it can.
        /// The TV fetches the addresses directly, so a server reached only through the in-app WireGuard tunnel is out.
        /// </summary>
        public string CastProblem()
        {
            if (string.IsNullOrEmpty(_baseUrl)) return "Not connected to a server";
            var host = new Uri(_baseUrl).Host;
            if (WireGuard.WireGuardManager.Instance.ShouldTunnel(host))
                return "The server is reached through WireGuard, which the TV cannot use";
            return null;
        }

        /// <summary>
        /// What a Cast receiver plays for a track, straight from the server. Chromecast takes FLAC, MP3
        /// and AAC as they are; anything else (ALAC, DTS, ...) is converted by the server to MP3, as
        /// Plex only converts to lossless over HLS.
        /// </summary>
        public Services.Cast.CastMedia CastMedia(PlexTrack track)
        {
            string token = Uri.EscapeDataString(_serverToken);
            if (IsJellyfin)
            {
                string cover = string.IsNullOrEmpty(track.Thumb) ? "" : Jellyfin.ImageUrl(_baseUrl, track.Thumb, 800, token);
                string type = track.Container == "flac" ? "audio/flac" : track.Container == "mp3" ? "audio/mpeg" : track.Container == "aac" ? "audio/mp4" : null;
                if (type != null)
                    return new Services.Cast.CastMedia { Url = Jellyfin.StreamUrl(_baseUrl, track.RatingKey, token), ContentType = type, Image = cover, Note = "original file" };
                return new Services.Cast.CastMedia { Url = Jellyfin.Mp3Url(_baseUrl, track.RatingKey, token), ContentType = "audio/mpeg", Image = cover, Note = "converted to MP3 320 kbps" };
            }
            string image = string.IsNullOrEmpty(track.Thumb) ? "" :
                $"{_baseUrl}/photo/:/transcode?width=800&height=800&minSize=1&upscale=1&url={Uri.EscapeDataString(track.Thumb)}&X-Plex-Token={token}";
            string direct = track.Container == "flac" ? "audio/flac" : track.Container == "mp3" ? "audio/mpeg" : track.Container == "aac" ? "audio/mp4" : null;
            if (direct != null)
                return new Services.Cast.CastMedia { Url = $"{_baseUrl}{track.PartKey}?X-Plex-Token={token}", ContentType = direct, Image = image, Note = "original file" };
            string url = $"{_baseUrl}/music/:/transcode/universal/start.mp3" +
                         $"?path={Uri.EscapeDataString("/library/metadata/" + track.RatingKey)}&mediaIndex=0&partIndex=0" +
                         "&protocol=http&directPlay=0&directStream=0&audioChannelCount=2&musicBitrate=320" +
                         $"&session={Guid.NewGuid()}&X-Plex-Client-Identifier={_clientId}&X-Plex-Product=PlayFlow&X-Plex-Platform=Chromecast&X-Plex-Token={token}";
            return new Services.Cast.CastMedia { Url = url, ContentType = "audio/mpeg", Image = image, Note = "converted to MP3 320 kbps" };
        }

        public List<MediaListItem> QueueItems()
        {
            return PlexPlayer.Instance.Queue.Select((track, index) => new MediaListItem
            {
                Id = track.RatingKey,
                Kind = "queue",
                Title = track.Title,
                Subtitle = track.Artist,
                Duration = track.DurationSec,
                Detail = track.DurationSec > 0 ? $"{track.DurationSec / 60}:{track.DurationSec % 60:D2}" : "",
                TrackNumber = index + 1,
                QueueItemId = index.ToString(),
                IsCurrent = index == PlexPlayer.Instance.CurrentIndex,
                DownloadState = DownloadStore.Instance.TrackState(track.RatingKey),
                ImageUrl = track.Thumb,
                ResolvedImageUrl = ResolveImageUrl(track.Thumb)
            }).ToList();
        }

        public void JumpToQueueItem(string queueItemId)
        {
            if (int.TryParse(queueItemId, out int index)) PlexPlayer.Instance.JumpTo(index);
        }
    }
}
