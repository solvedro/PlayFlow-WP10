using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Data.Json;
using Windows.Devices.Enumeration;
using Windows.Networking;
using Windows.Networking.Sockets;
using Windows.Security.Cryptography.Certificates;

namespace PlxFlow.Services.Cast
{
    /// <summary>A Chromecast or a TV with Chromecast built in, as found on the network.</summary>
    public sealed class CastDevice
    {
        public string Id = "";
        public string Name = "";
        public string Model = "";
        public string Host = "";
        public int Port = 8009;
    }

    /// <summary>Finds Cast devices on the local network over DNS-SD (_googlecast._tcp).</summary>
    public static class CastDiscovery
    {
        private const string Aqs =
            "System.Devices.AepService.ProtocolId:=\"{4526e8c1-8aac-4153-9b16-55e86ada0e54}\" AND " +
            "System.Devices.Dnssd.Domain:=\"local\" AND System.Devices.Dnssd.ServiceName:=\"_googlecast._tcp\"";

        private static readonly string[] Properties =
        {
            "System.Devices.Dnssd.HostName", "System.Devices.Dnssd.InstanceName", "System.Devices.IpAddress",
            "System.Devices.Dnssd.PortNumber", "System.Devices.Dnssd.TextAttributes"
        };

        /// <summary>Everything that answers within <paramref name="milliseconds"/>, by name.</summary>
        public static async Task<List<CastDevice>> FindAsync(int milliseconds)
        {
            var seen = new Dictionary<string, DeviceInformation>();
            var watcher = DeviceInformation.CreateWatcher(Aqs, Properties, DeviceInformationKind.AssociationEndpointService);
            watcher.Added += (s, info) => { lock (seen) seen[info.Id] = info; };
            watcher.Updated += (s, update) =>
            {
                lock (seen) if (seen.TryGetValue(update.Id, out var info)) info.Update(update);
            };
            watcher.Removed += (s, update) => { lock (seen) seen.Remove(update.Id); };
            watcher.Start();
            await Task.Delay(milliseconds);
            try { watcher.Stop(); } catch { }

            var devices = new List<CastDevice>();
            lock (seen)
            {
                foreach (var info in seen.Values)
                {
                    var device = ToDevice(info);
                    if (device != null && devices.All(d => d.Id != device.Id)) devices.Add(device);
                }
            }
            return devices.OrderBy(d => d.Name).ToList();
        }

        private static CastDevice ToDevice(DeviceInformation info)
        {
            var props = info.Properties;
            var text = new Dictionary<string, string>();
            if (props.TryGetValue("System.Devices.Dnssd.TextAttributes", out object attributes) && attributes is string[] pairs)
            {
                foreach (var pair in pairs)
                {
                    int eq = pair.IndexOf('=');
                    if (eq > 0) text[pair.Substring(0, eq)] = pair.Substring(eq + 1);
                }
            }
            string host = "";
            if (props.TryGetValue("System.Devices.IpAddress", out object addresses) && addresses is string[] ips)
                host = ips.FirstOrDefault(a => a.Contains('.')) ?? ips.FirstOrDefault() ?? "";
            if (host.Length == 0 && props.TryGetValue("System.Devices.Dnssd.HostName", out object name)) host = name as string ?? "";
            if (host.Length == 0) return null;
            int port = 8009;
            if (props.TryGetValue("System.Devices.Dnssd.PortNumber", out object p) && p != null) port = Convert.ToInt32(p);
            text.TryGetValue("fn", out string friendly);
            text.TryGetValue("md", out string model);
            text.TryGetValue("id", out string id);
            return new CastDevice
            {
                Id = string.IsNullOrEmpty(id) ? host : id,
                Name = string.IsNullOrEmpty(friendly) ? info.Name : friendly,
                Model = model ?? "",
                Host = host,
                Port = port
            };
        }
    }

    /// <summary>
    /// One connection to a Cast device, running Google's Default Media Receiver: the Cast v2
    /// protocol (length-prefixed protobuf CastMessage over TLS on port 8009, JSON payloads).
    /// The receiver streams from the address it is given, so the phone only steers it.
    /// </summary>
    public sealed class CastSession : IDisposable
    {
        public const string NsConnection = "urn:x-cast:com.google.cast.tp.connection";
        public const string NsHeartbeat = "urn:x-cast:com.google.cast.tp.heartbeat";
        public const string NsReceiver = "urn:x-cast:com.google.cast.receiver";
        public const string NsMedia = "urn:x-cast:com.google.cast.media";
        private const string DefaultMediaReceiver = "CC1AD845";

        private readonly StreamSocket _socket = new StreamSocket();
        private Stream _in, _out;
        private readonly SemaphoreSlim _writeLock = new SemaphoreSlim(1, 1);
        private readonly string _sender = "sender-" + Guid.NewGuid().ToString("N").Substring(0, 8);
        private readonly Dictionary<int, TaskCompletionSource<JsonObject>> _pending = new Dictionary<int, TaskCompletionSource<JsonObject>>();
        private int _requestId;
        private string _transport;
        private Timer _heartbeat;
        private DateTime _lastHeard = DateTime.UtcNow;
        private int _closed;

        public CastDevice Device { get; }
        public string SessionId { get; private set; } = "";
        /// <summary>The receiver's volume, 0-1; -1 until known.</summary>
        public double Volume { get; private set; } = -1;

        /// <summary>A media status (the first of "status"), on the reading thread.</summary>
        public event Action<JsonObject> MediaStatus;
        /// <summary>The receiver's queue changed (items inserted, removed, reordered).</summary>
        public event Action QueueChanged;
        /// <summary>The connection is gone: the reason, empty when closed from here.</summary>
        public event Action<string> Closed;

        private CastSession(CastDevice device) { Device = device; }

        /// <summary>
        /// Connects and starts the Default Media Receiver, or with <paramref name="joinOnly"/> joins it
        /// when it already runs (after the phone slept) and returns null when it does not.
        /// </summary>
        public static async Task<CastSession> ConnectAsync(CastDevice device, bool joinOnly)
        {
            var session = new CastSession(device);
            try
            {
                if (!await session.OpenAsync(joinOnly)) { session.Dispose(); return null; }
                return session;
            }
            catch
            {
                session.Dispose();
                throw;
            }
        }

        private async Task<bool> OpenAsync(bool joinOnly)
        {
            // Cast devices present a certificate of their own, not one from a public authority.
            foreach (var error in new[] { ChainValidationResult.Untrusted, ChainValidationResult.InvalidName, ChainValidationResult.Expired,
                                          ChainValidationResult.IncompleteChain, ChainValidationResult.RevocationInformationMissing,
                                          ChainValidationResult.RevocationFailure, ChainValidationResult.WrongUsage })
            {
                try { _socket.Control.IgnorableServerCertificateErrors.Add(error); } catch { }
            }
            _socket.Control.KeepAlive = true;
            var connect = _socket.ConnectAsync(new HostName(Device.Host), Device.Port.ToString(), SocketProtectionLevel.Tls12).AsTask();
            if (await Task.WhenAny(connect, Task.Delay(8000)) != connect) throw new TimeoutException($"{Device.Name} did not answer");
            await connect;
            _in = _socket.InputStream.AsStreamForRead(0);
            _out = _socket.OutputStream.AsStreamForWrite(0);
            var ignored = Task.Run(ReadLoopAsync);

            await SendAsync("receiver-0", NsConnection, new JsonObject { ["type"] = JsonValue.CreateStringValue("CONNECT") });
            _heartbeat = new Timer(_ => Beat(), null, 5000, 5000);

            var status = await RequestAsync("receiver-0", NsReceiver, Message("GET_STATUS"), 8000);
            var app = RunningApp(status);
            if (app == null)
            {
                if (joinOnly) return false;
                var launch = Message("LAUNCH");
                launch["appId"] = JsonValue.CreateStringValue(DefaultMediaReceiver);
                status = await RequestAsync("receiver-0", NsReceiver, launch, 25000);
                app = RunningApp(status);
                for (int i = 0; app == null && i < 10; i++)
                {
                    // Some TVs answer the launch before the app is up; ask again.
                    await Task.Delay(1000);
                    app = RunningApp(await RequestAsync("receiver-0", NsReceiver, Message("GET_STATUS"), 8000));
                }
                if (app == null) throw new IOException($"{Device.Name} did not start its media player");
            }
            _transport = Json(app, "transportId");
            SessionId = Json(app, "sessionId");
            await SendAsync(_transport, NsConnection, new JsonObject { ["type"] = JsonValue.CreateStringValue("CONNECT") });
            return true;
        }

        private JsonObject RunningApp(JsonObject receiverStatus)
        {
            var status = receiverStatus?.GetNamedObject("status", null);
            if (status == null) return null;
            UpdateVolume(status);
            var apps = status.GetNamedArray("applications", null);
            if (apps == null) return null;
            foreach (var value in apps)
            {
                if (value.ValueType != JsonValueType.Object) continue;
                var app = value.GetObject();
                if (Json(app, "appId") == DefaultMediaReceiver && Json(app, "transportId").Length > 0) return app;
            }
            return null;
        }

        private void UpdateVolume(JsonObject status)
        {
            var volume = status.GetNamedObject("volume", null);
            if (volume != null && volume.ContainsKey("level")) Volume = volume.GetNamedNumber("level", -1);
        }

        // ------------------------------------------------------------ Requests

        public static JsonObject Message(string type) => new JsonObject { ["type"] = JsonValue.CreateStringValue(type) };

        /// <summary>A request on the media channel; the answer (a status or an error), or null after the timeout.</summary>
        public Task<JsonObject> MediaAsync(JsonObject message, int timeoutMs = 10000) => RequestAsync(_transport, NsMedia, message, timeoutMs);

        /// <summary>A request on the receiver channel (volume, stop).</summary>
        public Task<JsonObject> ReceiverAsync(JsonObject message, int timeoutMs = 8000) => RequestAsync("receiver-0", NsReceiver, message, timeoutMs);

        private async Task<JsonObject> RequestAsync(string destination, string ns, JsonObject message, int timeoutMs)
        {
            int id = Interlocked.Increment(ref _requestId);
            message["requestId"] = JsonValue.CreateNumberValue(id);
            var answer = new TaskCompletionSource<JsonObject>();
            lock (_pending) _pending[id] = answer;
            try
            {
                await SendAsync(destination, ns, message);
                return await Task.WhenAny(answer.Task, Task.Delay(timeoutMs)) == answer.Task ? answer.Task.Result : null;
            }
            finally
            {
                lock (_pending) _pending.Remove(id);
            }
        }

        private async Task SendAsync(string destination, string ns, JsonObject payload)
        {
            if (_closed != 0) throw new IOException("The cast connection is closed");
            byte[] body = Encode(_sender, destination, ns, payload.Stringify());
            byte[] frame = new byte[4 + body.Length];
            frame[0] = (byte)(body.Length >> 24); frame[1] = (byte)(body.Length >> 16);
            frame[2] = (byte)(body.Length >> 8); frame[3] = (byte)body.Length;
            Buffer.BlockCopy(body, 0, frame, 4, body.Length);
            await _writeLock.WaitAsync();
            try
            {
                await _out.WriteAsync(frame, 0, frame.Length);
                await _out.FlushAsync();
            }
            catch (Exception ex)
            {
                Close("Lost the connection to " + Device.Name);
                throw new IOException("Lost the connection to " + Device.Name, ex);
            }
            finally { _writeLock.Release(); }
        }

        private void Beat()
        {
            if ((DateTime.UtcNow - _lastHeard).TotalSeconds > 20) { Close(Device.Name + " stopped answering"); return; }
            var ignored = SendAsync("receiver-0", NsHeartbeat, Message("PING")).ContinueWith(t => { var e = t.Exception; });
        }

        // ------------------------------------------------------------ Reading

        private async Task ReadLoopAsync()
        {
            var header = new byte[4];
            try
            {
                while (_closed == 0)
                {
                    await ReadExactlyAsync(header);
                    int length = header[0] << 24 | header[1] << 16 | header[2] << 8 | header[3];
                    if (length <= 0 || length > 1 << 20) throw new IOException("Not a Cast message");
                    var body = new byte[length];
                    await ReadExactlyAsync(body);
                    _lastHeard = DateTime.UtcNow;
                    Decode(body, out string source, out string ns, out string payload);
                    if (payload != null) Handle(source, ns, payload);
                }
            }
            catch (Exception)
            {
                Close("Lost the connection to " + Device.Name);
            }
        }

        private async Task ReadExactlyAsync(byte[] buffer)
        {
            int read = 0;
            while (read < buffer.Length)
            {
                int n = await _in.ReadAsync(buffer, read, buffer.Length - read);
                if (n <= 0) throw new EndOfStreamException();
                read += n;
            }
        }

        private void Handle(string source, string ns, string payload)
        {
            if (!JsonObject.TryParse(payload, out JsonObject message)) return;
            string type = Json(message, "type");
            if (ns == NsHeartbeat)
            {
                if (type == "PING") { var ignored = SendAsync(source, NsHeartbeat, Message("PONG")).ContinueWith(t => { var e = t.Exception; }); }
                return;
            }
            if (ns == NsConnection)
            {
                if (type == "CLOSE" && source == _transport) Close(Device.Name + " ended the cast");
                return;
            }

            int id = (int)message.GetNamedNumber("requestId", 0);
            if (id != 0)
            {
                TaskCompletionSource<JsonObject> answer;
                lock (_pending) _pending.TryGetValue(id, out answer);
                answer?.TrySetResult(message);
            }

            if (ns == NsReceiver && type == "RECEIVER_STATUS")
            {
                var status = message.GetNamedObject("status", null);
                if (status != null)
                {
                    UpdateVolume(status);
                    // The media player was closed on the TV (another app took over, or its remote stopped it).
                    if (_transport != null && RunningApp(message) == null) Close(Device.Name + " closed the player");
                }
            }
            else if (ns == NsMedia)
            {
                if (type == "MEDIA_STATUS")
                {
                    var list = message.GetNamedArray("status", null);
                    var first = list != null && list.Count > 0 && list[0].ValueType == JsonValueType.Object ? list[0].GetObject() : null;
                    MediaStatus?.Invoke(first);
                }
                else if (type == "QUEUE_CHANGE") QueueChanged?.Invoke();
            }
        }

        // ------------------------------------------------------------ Closing

        private void Close(string reason)
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            _heartbeat?.Dispose();
            lock (_pending) foreach (var answer in _pending.Values) answer.TrySetResult(null);
            try { _socket.Dispose(); } catch { }
            Closed?.Invoke(reason);
        }

        /// <summary>Stops the media player on the TV (its screen goes back to idle) and closes.</summary>
        public async Task StopAsync()
        {
            if (_closed != 0) return;
            try
            {
                var stop = Message("STOP");
                stop["sessionId"] = JsonValue.CreateStringValue(SessionId);
                await ReceiverAsync(stop, 3000);
            }
            catch { }
            Close("");
        }

        public void Dispose() => Close("");

        // ------------------------------------------------------------ CastMessage (protobuf)

        // CastMessage: 1 protocol_version (0), 2 source_id, 3 destination_id, 4 namespace, 5 payload_type (0, string), 6 payload_utf8
        private static byte[] Encode(string source, string destination, string ns, string payload)
        {
            var buffer = new MemoryStream();
            WriteVarint(buffer, 1 << 3); WriteVarint(buffer, 0);
            WriteString(buffer, 2, source);
            WriteString(buffer, 3, destination);
            WriteString(buffer, 4, ns);
            WriteVarint(buffer, 5 << 3); WriteVarint(buffer, 0);
            WriteString(buffer, 6, payload);
            return buffer.ToArray();
        }

        private static void WriteString(Stream s, int field, string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            WriteVarint(s, (ulong)(field << 3 | 2));
            WriteVarint(s, (ulong)bytes.Length);
            s.Write(bytes, 0, bytes.Length);
        }

        private static void WriteVarint(Stream s, ulong value)
        {
            while (value >= 0x80) { s.WriteByte((byte)(value | 0x80)); value >>= 7; }
            s.WriteByte((byte)value);
        }

        private static void Decode(byte[] data, out string source, out string ns, out string payload)
        {
            source = ns = payload = null;
            int at = 0;
            while (at < data.Length)
            {
                ulong key = ReadVarint(data, ref at);
                int field = (int)(key >> 3), wire = (int)(key & 7);
                if (wire == 0) ReadVarint(data, ref at);
                else if (wire == 2)
                {
                    int length = (int)ReadVarint(data, ref at);
                    if (length < 0 || at + length > data.Length) return;
                    if (field == 2) source = Encoding.UTF8.GetString(data, at, length);
                    else if (field == 4) ns = Encoding.UTF8.GetString(data, at, length);
                    else if (field == 6) payload = Encoding.UTF8.GetString(data, at, length);
                    at += length;
                }
                else if (wire == 1) at += 8;
                else if (wire == 5) at += 4;
                else return;
            }
        }

        private static ulong ReadVarint(byte[] data, ref int at)
        {
            ulong value = 0;
            for (int shift = 0; at < data.Length && shift < 64; shift += 7)
            {
                byte b = data[at++];
                value |= (ulong)(b & 0x7F) << shift;
                if (b < 0x80) break;
            }
            return value;
        }

        public static string Json(JsonObject obj, string name)
        {
            if (obj == null || !obj.ContainsKey(name)) return "";
            var value = obj.GetNamedValue(name);
            return value.ValueType == JsonValueType.String ? value.GetString()
                 : value.ValueType == JsonValueType.Number ? value.GetNumber().ToString("0") : "";
        }
    }
}
