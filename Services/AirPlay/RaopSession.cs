using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Enumeration;
using Windows.Networking;
using Windows.Networking.Sockets;
using Windows.Storage.Streams;

namespace PlxFlow.Services.AirPlay
{
    /// <summary>An AirPlay speaker or receiver, as found on the network.</summary>
    public sealed class AirPlayDevice
    {
        public string Id = "";
        public string Name = "";
        public string Model = "";
        public string Host = "";
        public int Port = 5000;
        /// <summary>Why this app cannot play to it (password, encrypted-only), or "" when it can.</summary>
        public string Problem = "";
        /// <summary>
        /// Takes AirPlay 2 with PTP timing: it is spoken to that way (transient pairing, encrypted control
        /// and audio, a PTP clock), since some of these (Samsung soundbars) play silence otherwise.
        /// </summary>
        public bool AirPlay2;
    }

    /// <summary>Finds AirPlay audio receivers on the local network over DNS-SD (_raop._tcp).</summary>
    public static class AirPlayDiscovery
    {
        private const string Aqs =
            "System.Devices.AepService.ProtocolId:=\"{4526e8c1-8aac-4153-9b16-55e86ada0e54}\" AND " +
            "System.Devices.Dnssd.Domain:=\"local\" AND System.Devices.Dnssd.ServiceName:=\"_raop._tcp\"";

        private static readonly string[] Properties =
        {
            "System.Devices.Dnssd.HostName", "System.Devices.Dnssd.InstanceName", "System.Devices.IpAddress",
            "System.Devices.Dnssd.PortNumber", "System.Devices.Dnssd.TextAttributes"
        };

        /// <summary>Everything that answers within <paramref name="milliseconds"/>, by name.</summary>
        public static async Task<List<AirPlayDevice>> FindAsync(int milliseconds)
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

            var devices = new List<AirPlayDevice>();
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

        private static AirPlayDevice ToDevice(DeviceInformation info)
        {
            var props = info.Properties;
            var text = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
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
            int port = 5000;
            if (props.TryGetValue("System.Devices.Dnssd.PortNumber", out object p) && p != null) port = Convert.ToInt32(p);

            // The instance name is "<MAC>@<speaker name>".
            string instance = props.TryGetValue("System.Devices.Dnssd.InstanceName", out object inst) ? inst as string ?? info.Name : info.Name;
            int at = instance.IndexOf('@');
            string id = at > 0 ? instance.Substring(0, at) : host;
            string shown = at > 0 ? instance.Substring(at + 1) : instance;

            text.TryGetValue("am", out string model);
            text.TryGetValue("et", out string et);
            text.TryGetValue("pw", out string pw);
            text.TryGetValue("cn", out string cn);
            // Feature bit 41: PTP timing, which comes with AirPlay 2.
            bool ptp = false;
            if (text.TryGetValue("ft", out string ft) || text.TryGetValue("features", out ft))
            {
                var words = ft.Split(',');
                if (words.Length > 1 && ulong.TryParse(words[1].Trim().Replace("0x", ""), System.Globalization.NumberStyles.HexNumber, null, out ulong high))
                    ptp = (high & (1UL << 9)) != 0;
            }
            string problem = "";
            if (string.Equals(pw, "true", StringComparison.OrdinalIgnoreCase)) problem = "asks for a password";
            else if (et != null && !et.Split(',').Contains("0")) problem = "takes encrypted AirPlay only";
            else if (cn != null && !cn.Split(',').Contains("1")) problem = "does not take Apple Lossless";
            return new AirPlayDevice { Id = id, Name = shown, Model = model ?? "", Host = host, Port = port, Problem = problem, AirPlay2 = ptp };
        }
    }

    /// <summary>
    /// Classic AirPlay audio (RAOP) to one receiver: RTSP over TCP to set up, then 16-bit / 44.1 kHz
    /// stereo as uncompressed Apple Lossless frames in RTP over UDP, unencrypted. The receiver keeps
    /// <see cref="LatencySec"/> of audio before playing it; timing and sync packets tell it when.
    /// The stream runs on across tracks; <see cref="Flush"/> drops what it holds (pause, seek).
    /// </summary>
    public sealed class RaopSession : IDisposable
    {
        public const int Rate = 44100;
        private const int FramesPerPacket = 352;
        private const int BytesPerPacket = FramesPerPacket * 4;     // 16-bit stereo
        private const uint LatencyFrames = 88200;                   // 2 s, what iTunes asks for
        public static double LatencySec => LatencyFrames / (double)Rate;

        public AirPlayDevice Device { get; }
        /// <summary>Raised once when the receiver closes the session or stops answering, with why.</summary>
        public event Action<string> Ended;
        public double Volume { get; private set; } = -1;       // 0..1 as last set

        private readonly StreamSocket _rtsp = new StreamSocket();
        private Stream _rtspIn, _rtspOut;
        private readonly SemaphoreSlim _rtspGate = new SemaphoreSlim(1, 1);
        private int _cseq;
        private string _session = "";
        private string _url = "";
        private readonly string _clientInstance;
        private readonly string _activeRemote;

        private DatagramSocket _control, _timing;
        private IOutputStream _audioOut, _controlOut;
        private int _serverPort, _controlPort;

        private readonly object _gate = new object();
        private uint _ssrc;
        private ushort _seq;
        private uint _timestamp;
        private bool _first = true;                     // next packet starts a stream (after setup or a flush)
        private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        private double _anchorSec;                      // clock time the packet at _anchorTimestamp is sent
        private uint _anchorTimestamp;
        private double _lastSyncSec = -10;
        private readonly byte[] _pending = new byte[BytesPerPacket];
        private int _pendingBytes;
        private readonly Dictionary<ushort, byte[]> _sent = new Dictionary<ushort, byte[]>();
        private readonly Queue<ushort> _sentOrder = new Queue<ushort>();
        private readonly ManualResetEventSlim _never = new ManualResetEventSlim(false);
        private readonly CancellationTokenSource _closing = new CancellationTokenSource();
        private int _ended;
        private bool _ready;                            // set up and streaming

        // AirPlay 2 (PTP) only
        private PtpClock _ptp;
        private AirPlayEventChannel _events;
        private byte[] _shk;                            // the audio key
        private ulong _packetNonce;

        private RaopSession(AirPlayDevice device)
        {
            Device = device;
            var random = new Random();
            _ssrc = (uint)random.Next();
            _seq = (ushort)random.Next(0, 65536);
            _timestamp = (uint)random.Next();
            var bytes = new byte[8];
            random.NextBytes(bytes);
            _clientInstance = BitConverter.ToString(bytes).Replace("-", "");
            _activeRemote = ((uint)random.Next()).ToString();
        }

        /// <summary>Connects and sets up the stream; throws with a readable message when the receiver refuses.</summary>
        public static async Task<RaopSession> ConnectAsync(AirPlayDevice device, double volume)
        {
            if (device.Problem.Length > 0) throw new InvalidOperationException(device.Name + " " + device.Problem);
            var session = new RaopSession(device);
            try
            {
                await session.SetUpAsync();
                await session.SetVolumeAsync(volume);
            }
            catch
            {
                session.Dispose();
                throw;
            }
            return session;
        }

        private async Task SetUpAsync()
        {
            var connect = _rtsp.ConnectAsync(new HostName(Device.Host), Device.Port.ToString()).AsTask();
            if (await Task.WhenAny(connect, Task.Delay(6000)) != connect) throw new TimeoutException("no answer from " + Device.Name);
            await connect;
            _rtspIn = _rtsp.InputStream.AsStreamForRead(0);
            _rtspOut = _rtsp.OutputStream.AsStreamForWrite(0);
            string local = _rtsp.Information.LocalAddress.CanonicalName;
            string remote = _rtsp.Information.RemoteAddress.CanonicalName;
            uint sessionId = (uint)new Random().Next();
            _url = $"rtsp://{local}/{sessionId}";

            if (Device.AirPlay2)
            {
                await SetUpAirPlay2Async(local, sessionId);
                _ready = true;
                var feedback = FeedbackAsync();
                return;
            }

            await RequestAsync("OPTIONS", "*", null, null);

            // Newer receivers (Samsung soundbars, ...) refuse ANNOUNCE until the sender has said hello on
            // /auth-setup: type 1 (no encryption) and a 32-byte key, which they accept without checking.
            // Older ones may not know the request; that is no reason to stop.
            var hello = new byte[33];
            hello[0] = 1;
            using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create())
            {
                var key = new byte[32];
                rng.GetBytes(key);
                System.Buffer.BlockCopy(key, 0, hello, 1, 32);
            }
            try { await RequestBytesAsync("POST", "/auth-setup", "application/octet-stream", hello); }
            catch (InvalidOperationException) { }

            string sdp = "v=0\r\n" +
                         $"o=iTunes {sessionId} 0 IN IP4 {local}\r\n" +
                         "s=iTunes\r\n" +
                         $"c=IN IP4 {remote}\r\n" +
                         "t=0 0\r\n" +
                         "m=audio 0 RTP/AVP 96\r\n" +
                         "a=rtpmap:96 AppleLossless\r\n" +
                         $"a=fmtp:96 {FramesPerPacket} 0 16 40 10 14 2 255 0 0 {Rate}\r\n";
            await RequestAsync("ANNOUNCE", _url, "application/sdp", sdp);

            _control = new DatagramSocket();
            _control.MessageReceived += Control_MessageReceived;
            await _control.BindServiceNameAsync("");
            _timing = new DatagramSocket();
            _timing.MessageReceived += Timing_MessageReceived;
            await _timing.BindServiceNameAsync("");

            var setup = await RequestAsync("SETUP", _url, null, null, new Dictionary<string, string>
            {
                ["Transport"] = "RTP/AVP/UDP;unicast;interleaved=0-1;mode=record;" +
                                $"control_port={_control.Information.LocalPort};timing_port={_timing.Information.LocalPort}"
            });
            setup.Headers.TryGetValue("session", out string sessionHeader);
            _session = (sessionHeader ?? "").Split(';')[0].Trim();
            setup.Headers.TryGetValue("transport", out string transport);
            foreach (var part in (transport ?? "").Split(';'))
            {
                var kv = part.Split('=');
                if (kv.Length != 2) continue;
                if (kv[0] == "server_port") int.TryParse(kv[1], out _serverPort);
                else if (kv[0] == "control_port") int.TryParse(kv[1], out _controlPort);
            }
            if (_serverPort == 0) throw new InvalidOperationException(Device.Name + " gave no audio port");

            var host = new HostName(Device.Host);
            _audioOut = await _control.GetOutputStreamAsync(host, _serverPort.ToString());
            if (_controlPort > 0) _controlOut = await _control.GetOutputStreamAsync(host, _controlPort.ToString());

            await RequestAsync("RECORD", _url, null, null, new Dictionary<string, string>
            {
                ["Range"] = "npt=0-",
                ["RTP-Info"] = $"seq={_seq};rtptime={_timestamp}"
            });

            _ready = true;
            var ignored = KeepAliveAsync();
        }

        /// <summary>
        /// AirPlay 2 as OwnTone sets it up for PTP receivers: transient pairing (PIN 3939, nothing
        /// stored), then everything encrypted: SETUP with PTP timing, RECORD, SETPEERS, SETUP of a
        /// realtime ALAC stream, and the volume last (from <see cref="ConnectAsync"/>).
        /// </summary>
        private async Task SetUpAirPlay2Async(string local, uint sessionId)
        {
            var hkp = new Dictionary<string, string> { ["X-Apple-HKP"] = "4" };
            const string binary = "application/octet-stream";
            await RequestBytesAsync("POST", "/pair-pin-start", binary, new byte[0], hkp, "HTTP/1.1");
            var m2 = await RequestBytesAsync("POST", "/pair-setup", binary,
                AirPlay2Protocol.Tlv(0, new byte[] { 0 }, 6, new byte[] { 1 }, 0x13, new byte[] { 0x10 }), hkp, "HTTP/1.1");
            var answer = AirPlay2Protocol.ReadTlv(m2.Body);
            if (!answer.TryGetValue(2, out byte[] salt) || !answer.TryGetValue(3, out byte[] serverKey))
                throw new InvalidOperationException(Device.Name + " did not accept pairing");
            var secret = new byte[32];
            using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create()) rng.GetBytes(secret);
            AirPlay2Protocol.SrpClient(salt, serverKey, secret, out byte[] clientKey, out byte[] proof, out byte[] sessionKey);
            var m4 = await RequestBytesAsync("POST", "/pair-setup", binary,
                AirPlay2Protocol.Tlv(6, new byte[] { 3 }, 3, clientKey, 4, proof), hkp, "HTTP/1.1");
            if (AirPlay2Protocol.ReadTlv(m4.Body).ContainsKey(7))
                throw new InvalidOperationException(Device.Name + " refused pairing; allow AirPlay from everyone on this network in its settings");

            // From here on the connection is encrypted.
            _rtspIn = new HapStream(_rtspIn, _rtspOut,
                AirPlay2Protocol.Hkdf(sessionKey, "Control-Salt", "Control-Write-Encryption-Key"),
                AirPlay2Protocol.Hkdf(sessionKey, "Control-Salt", "Control-Read-Encryption-Key"));
            _rtspOut = _rtspIn;

            _ptp = await PtpClock.StartAsync();
            const string plist = "application/x-apple-binary-plist";
            var peer = new Dictionary<string, object>
            {
                ["ID"] = Guid.NewGuid().ToString().ToUpperInvariant(),
                ["DeviceType"] = 0,
                ["ClockID"] = unchecked((long)_ptp.ClockId),
                ["SupportsClockPortMatchingOverride"] = false,
                ["Addresses"] = new List<object> { local }
            };
            var random = new byte[14];
            new Random().NextBytes(random);
            var first = await RequestBytesAsync("SETUP", _url, plist, AirPlay2Protocol.WritePlist(new Dictionary<string, object>
            {
                ["name"] = "PlayFlow",
                ["deviceID"] = string.Join(":", random.Take(8).Select(b => b.ToString("X2"))),
                ["sessionUUID"] = Guid.NewGuid().ToString().ToUpperInvariant(),
                ["timingProtocol"] = "PTP",
                ["macAddress"] = string.Join(":", random.Skip(8).Take(6).Select(b => b.ToString("x2"))),
                ["groupUUID"] = Guid.NewGuid().ToString().ToUpperInvariant(),
                ["groupContainsGroupLeader"] = false,
                ["timingPeerInfo"] = peer,
                ["timingPeerList"] = new List<object> { peer }
            }));
            var info = AirPlay2Protocol.ReadPlist(first.Body) as Dictionary<string, object>
                       ?? throw new InvalidOperationException(Device.Name + " gave an unreadable answer to SETUP");

            // The receiver says where its clock is; the PTP messages go there.
            string speaker = Device.Host;
            if (info.TryGetValue("timingPeerInfo", out object timing) && timing is Dictionary<string, object> timingInfo
                && timingInfo.TryGetValue("Addresses", out object list) && list is List<object> addresses)
                speaker = addresses.OfType<string>().FirstOrDefault(a => a.Contains('.') && !a.Contains(':')) ?? speaker;
            _ptp.AddPeer(speaker);

            if (info.TryGetValue("eventPort", out object eventPort) && Convert.ToInt32(eventPort) > 0)
            {
                try { _events = await AirPlayEventChannel.ConnectAsync(Device.Host, Convert.ToInt32(eventPort), sessionKey); }
                catch (Exception) { }           // only some receivers insist on it
            }

            await RequestAsync("RECORD", _url, null, null);
            await RequestBytesAsync("SETPEERS", _url, "/peer-list-changed", AirPlay2Protocol.WritePlist(new List<object> { speaker, local }));

            _control = new DatagramSocket();
            _control.MessageReceived += Control_MessageReceived;
            await _control.BindServiceNameAsync("");
            _shk = new byte[32];
            using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create()) rng.GetBytes(_shk);
            var stream = await RequestBytesAsync("SETUP", _url, plist, AirPlay2Protocol.WritePlist(new Dictionary<string, object>
            {
                ["streams"] = new List<object>
                {
                    new Dictionary<string, object>
                    {
                        ["audioFormat"] = 0x40000,          // ALAC 44.1 kHz 16-bit stereo
                        ["audioMode"] = "default",
                        ["controlPort"] = int.Parse(_control.Information.LocalPort),
                        ["ct"] = 2,
                        ["isMedia"] = true,
                        ["latencyMax"] = 88200,
                        ["latencyMin"] = 11025,
                        ["shk"] = _shk,
                        ["spf"] = FramesPerPacket,
                        ["sr"] = Rate,
                        ["type"] = 0x60,                    // realtime
                        ["supportsDynamicStreamID"] = false,
                        ["streamConnectionID"] = (long)sessionId
                    }
                }
            }));
            var streams = (AirPlay2Protocol.ReadPlist(stream.Body) as Dictionary<string, object>)?["streams"] as List<object>;
            var description = streams?.FirstOrDefault() as Dictionary<string, object>
                              ?? throw new InvalidOperationException(Device.Name + " gave no audio stream");
            _serverPort = Convert.ToInt32(description["dataPort"]);
            _controlPort = Convert.ToInt32(description["controlPort"]);

            var host = new HostName(Device.Host);
            _audioOut = await _control.GetOutputStreamAsync(host, _serverPort.ToString());
            _controlOut = await _control.GetOutputStreamAsync(host, _controlPort.ToString());
            _ssrc = 0;
        }

        /// <summary>AirPlay 2 receivers expect to hear from the sender every couple of seconds.</summary>
        private async Task FeedbackAsync()
        {
            int failures = 0;
            while (!_closing.IsCancellationRequested)
            {
                try { await Task.Delay(2000, _closing.Token); }
                catch (TaskCanceledException) { return; }
                try { await RequestAsync("POST", "/feedback", null, null); failures = 0; }
                catch (Exception ex)
                {
                    if (++failures < 3) continue;
                    Fail("the connection to " + Device.Name + " was lost (" + ex.Message + ")");
                    return;
                }
            }
        }

        // ------------------------------------------------------------ RTSP

        private sealed class Response
        {
            public int Status;
            public byte[] Body = new byte[0];
            public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        private Task<Response> RequestAsync(string method, string url, string contentType, string body,
                                            Dictionary<string, string> extra = null) =>
            RequestBytesAsync(method, url, contentType, body == null ? new byte[0] : Encoding.UTF8.GetBytes(body), extra);

        private async Task<Response> RequestBytesAsync(string method, string url, string contentType, byte[] payload,
                                                  Dictionary<string, string> extra = null, string protocol = "RTSP/1.0")
        {
            await _rtspGate.WaitAsync();
            try
            {
                var text = new StringBuilder();
                text.Append($"{method} {url} {protocol}\r\n");
                text.Append($"CSeq: {++_cseq}\r\n");
                text.Append(Device.AirPlay2 ? "User-Agent: AirPlay/550.10\r\n" : "User-Agent: iTunes/11.0.4 (Windows; N)\r\n");
                text.Append($"Client-Instance: {_clientInstance}\r\n");
                text.Append($"DACP-ID: {_clientInstance}\r\n");
                text.Append($"Active-Remote: {_activeRemote}\r\n");
                if (_session.Length > 0) text.Append($"Session: {_session}\r\n");
                if (extra != null) foreach (var pair in extra) text.Append($"{pair.Key}: {pair.Value}\r\n");
                if (contentType != null) text.Append($"Content-Type: {contentType}\r\n");
                if (payload.Length > 0 || Device.AirPlay2) text.Append($"Content-Length: {payload.Length}\r\n");
                text.Append("\r\n");
                byte[] head = Encoding.UTF8.GetBytes(text.ToString());
                await _rtspOut.WriteAsync(head, 0, head.Length);
                if (payload.Length > 0) await _rtspOut.WriteAsync(payload, 0, payload.Length);
                await _rtspOut.FlushAsync();

                var read = ReadResponseAsync();
                if (await Task.WhenAny(read, Task.Delay(8000)) != read) throw new TimeoutException(Device.Name + " did not answer " + method);
                var response = await read;
                if (response.Status == 401) throw new InvalidOperationException(Device.Name + " asks for a password");
                if (response.Status == 453) throw new InvalidOperationException(Device.Name + " is busy with another sender");
                if (response.Status != 200) throw new InvalidOperationException($"{Device.Name} refused {method} ({response.Status})");
                return response;
            }
            finally
            {
                _rtspGate.Release();
            }
        }

        private async Task<Response> ReadResponseAsync()
        {
            var response = new Response();
            string status = await ReadLineAsync();
            var parts = status.Split(' ');
            if (parts.Length < 2 || !int.TryParse(parts[1], out response.Status)) throw new IOException("not an RTSP answer");
            string line;
            while ((line = await ReadLineAsync()).Length > 0)
            {
                int colon = line.IndexOf(':');
                if (colon > 0) response.Headers[line.Substring(0, colon).Trim()] = line.Substring(colon + 1).Trim();
            }
            if (response.Headers.TryGetValue("content-length", out string length) && int.TryParse(length, out int n) && n > 0)
            {
                var body = new byte[n];
                for (int got = 0; got < n;)
                {
                    int r = await _rtspIn.ReadAsync(body, got, n - got);
                    if (r <= 0) throw new IOException("connection closed");
                    got += r;
                }
                response.Body = body;
            }
            return response;
        }

        private readonly byte[] _one = new byte[1];

        private async Task<string> ReadLineAsync()
        {
            var line = new StringBuilder();
            while (true)
            {
                int r = await _rtspIn.ReadAsync(_one, 0, 1);
                if (r <= 0) throw new IOException("connection closed");
                char c = (char)_one[0];
                if (c == '\n') return line.ToString().TrimEnd('\r');
                line.Append(c);
            }
        }

        /// <summary>Some receivers drop a session whose RTSP connection stays silent (e.g. while paused).</summary>
        private async Task KeepAliveAsync()
        {
            while (!_closing.IsCancellationRequested)
            {
                try { await Task.Delay(15000, _closing.Token); }
                catch (TaskCanceledException) { return; }
                try { await RequestAsync("OPTIONS", "*", null, null); }
                catch (Exception ex) { Fail("the connection to " + Device.Name + " was lost (" + ex.Message + ")"); return; }
            }
        }

        private void Fail(string reason)
        {
            if (_closing.IsCancellationRequested || Interlocked.Exchange(ref _ended, 1) != 0) return;
            Ended?.Invoke(reason);
        }

        /// <summary>0..1; AirPlay takes -30 dB (quietest) to 0 dB, and -144 for silent.</summary>
        public async Task SetVolumeAsync(double level)
        {
            level = Math.Max(0, Math.Min(1, level));
            Volume = level;
            double db = level <= 0 ? -144 : -30 + 30 * level;
            try
            {
                await RequestAsync("SET_PARAMETER", _url, "text/parameters",
                    "volume: " + db.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture) + "\r\n");
            }
            catch (Exception) when (_ready) { }   // once streaming, a refused volume is not worth ending for
        }

        // ------------------------------------------------------------ Audio

        /// <summary>
        /// Takes 16-bit stereo little-endian PCM at 44.1 kHz and sends it as it falls due, so this
        /// blocks for about as long as the audio lasts.
        /// </summary>
        public void Write(byte[] pcm, int count)
        {
            if (_closing.IsCancellationRequested) throw new IOException("the AirPlay session has ended");
            int at = 0;
            while (at < count && !_closing.IsCancellationRequested)
            {
                int n = Math.Min(count - at, BytesPerPacket - _pendingBytes);
                System.Buffer.BlockCopy(pcm, at, _pending, _pendingBytes, n);
                _pendingBytes += n;
                at += n;
                if (_pendingBytes == BytesPerPacket)
                {
                    SendPacket(_pending);
                    _pendingBytes = 0;
                }
            }
        }

        private void SendPacket(byte[] pcm)
        {
            byte[] packet;
            double due;
            lock (_gate)
            {
                double now = _clock.Elapsed.TotalSeconds;
                if (_first)
                {
                    _anchorSec = now;
                    _anchorTimestamp = _timestamp;
                    _lastSyncSec = -10;
                }
                due = _anchorSec + (uint)(_timestamp - _anchorTimestamp) / (double)Rate;
                if (now - due > 0.25)
                {
                    // Fell behind (the next track took a while to open): carry on from now, with a gap.
                    _anchorSec = now;
                    _anchorTimestamp = _timestamp;
                    due = now;
                    _lastSyncSec = -10;
                }
                packet = new byte[12 + AlacSize];
                packet[0] = 0x80;
                packet[1] = (byte)(_first ? 0xE0 : 0x60);
                packet[2] = (byte)(_seq >> 8); packet[3] = (byte)_seq;
                WriteUInt32(packet, 4, _timestamp);
                WriteUInt32(packet, 8, _ssrc);
                EncodeAlac(pcm, packet, 12);
                if (_shk != null) packet = Seal(packet);
            }

            // Wait until it is due.
            while (!_closing.IsCancellationRequested)
            {
                double wait = due - _clock.Elapsed.TotalSeconds;
                if (wait <= 0.002) break;
                _never.Wait(Math.Max(1, (int)(wait * 1000) - 1));
            }
            if (_closing.IsCancellationRequested) return;

            lock (_gate)
            {
                double now = _clock.Elapsed.TotalSeconds;
                if (now - _lastSyncSec >= 1) { SendSync(_first); _lastSyncSec = now; }
                Remember(_seq, packet);
                Send(_audioOut, packet);
                _first = false;
                _seq++;
                _timestamp += FramesPerPacket;
            }
        }

        // AirPlay 2: the ALAC frame encrypted with the stream key, the RTP timestamp and SSRC as
        // authenticated data, then the tag and the 8 counter bytes of the nonce.
        private byte[] Seal(byte[] plain)
        {
            var payload = new byte[plain.Length - 12];
            System.Buffer.BlockCopy(plain, 12, payload, 0, payload.Length);
            var aad = new byte[8];
            System.Buffer.BlockCopy(plain, 4, aad, 0, 8);
            ulong counter = _packetNonce++;
            var sealedPayload = WireGuard.WireGuardCrypto.AeadEncrypt(_shk, counter, payload, aad);
            var packet = new byte[12 + sealedPayload.Length + 8];
            System.Buffer.BlockCopy(plain, 0, packet, 0, 12);
            System.Buffer.BlockCopy(sealedPayload, 0, packet, 12, sealedPayload.Length);
            for (int i = 0; i < 8; i++) packet[12 + sealedPayload.Length + i] = (byte)(counter >> (8 * i));
            return packet;
        }

        /// <summary>Drops what the receiver holds and what is waiting here; the next packet starts afresh.</summary>
        public void Flush()
        {
            ushort seq;
            uint timestamp;
            lock (_gate)
            {
                _pendingBytes = 0;
                _first = true;
                seq = _seq;
                timestamp = _timestamp;
            }
            try
            {
                RequestAsync("FLUSH", _url, null, null, new Dictionary<string, string> { ["RTP-Info"] = $"seq={seq};rtptime={timestamp}" })
                    .Wait(3000);
            }
            catch (Exception) { }
        }

        // "Play the packet with this timestamp at this time": the time is now, and the timestamp is the
        // one being sent minus the latency, which tells the receiver how much to hold.
        private void SendSync(bool first)
        {
            if (_ptp != null)
            {
                // AirPlay 2 / PTP: the timestamp heard now, now on the PTP clock (ns), the one being
                // sent minus the minimum latency, and the clock's identity.
                var ptpSync = new byte[28];
                ptpSync[0] = (byte)(first ? 0x90 : 0x80);
                ptpSync[1] = 0xD7;
                ptpSync[2] = 0x00; ptpSync[3] = 0x06;
                WriteUInt32(ptpSync, 4, _timestamp - LatencyFrames);
                ulong ns = PtpClock.NowNs;
                WriteUInt32(ptpSync, 8, (uint)(ns >> 32));
                WriteUInt32(ptpSync, 12, (uint)ns);
                WriteUInt32(ptpSync, 16, _timestamp - 11025);
                WriteUInt32(ptpSync, 20, (uint)(_ptp.ClockId >> 32));
                WriteUInt32(ptpSync, 24, (uint)_ptp.ClockId);
                Send(_controlOut, ptpSync);
                return;
            }
            if (_controlOut == null) return;
            var sync = new byte[20];
            sync[0] = (byte)(first ? 0x90 : 0x80);
            sync[1] = 0xD4;
            sync[2] = 0x00; sync[3] = 0x07;
            WriteUInt32(sync, 4, _timestamp - LatencyFrames);
            WriteNtp(sync, 8, NtpNow());
            WriteUInt32(sync, 16, _timestamp);
            Send(_controlOut, sync);
        }

        private void Remember(ushort seq, byte[] packet)
        {
            _sent[seq] = packet;
            _sentOrder.Enqueue(seq);
            while (_sentOrder.Count > 1000) _sent.Remove(_sentOrder.Dequeue());
        }

        // The receiver asks again for packets it missed: 0x80 0xD5, seq, first missed seq, count.
        private void Control_MessageReceived(DatagramSocket sender, DatagramSocketMessageReceivedEventArgs args)
        {
            try
            {
                byte[] data;
                using (var reader = args.GetDataReader())
                {
                    data = new byte[reader.UnconsumedBufferLength];
                    reader.ReadBytes(data);
                }
                if (data.Length < 8 || (data[1] & 0x7F) != 0x55) return;
                ushort missed = (ushort)(data[4] << 8 | data[5]);
                int count = data[6] << 8 | data[7];
                lock (_gate)
                {
                    for (int i = 0; i < count && i < 64; i++)
                    {
                        if (!_sent.TryGetValue((ushort)(missed + i), out byte[] packet) || _controlOut == null) continue;
                        var resend = new byte[4 + packet.Length];
                        resend[0] = 0x80; resend[1] = 0xD6; resend[2] = 0x00; resend[3] = 0x01;
                        System.Buffer.BlockCopy(packet, 0, resend, 4, packet.Length);
                        Send(_controlOut, resend);
                    }
                }
            }
            catch (Exception) { }
        }

        // The receiver measures the clocks: 0x80 0xD2 with its send time at byte 24; answer 0x80 0xD3.
        private void Timing_MessageReceived(DatagramSocket sender, DatagramSocketMessageReceivedEventArgs args)
        {
            try
            {
                ulong received = NtpNow();
                byte[] data;
                using (var reader = args.GetDataReader())
                {
                    data = new byte[reader.UnconsumedBufferLength];
                    reader.ReadBytes(data);
                }
                if (data.Length < 32 || (data[1] & 0x7F) != 0x52) return;
                var reply = new byte[32];
                reply[0] = 0x80; reply[1] = 0xD3; reply[2] = 0x00; reply[3] = 0x07;
                System.Buffer.BlockCopy(data, 24, reply, 8, 8);
                WriteNtp(reply, 16, received);
                WriteNtp(reply, 24, NtpNow());
                var ignored = SendToAsync(sender, args.RemoteAddress, args.RemotePort, reply);
            }
            catch (Exception) { }
        }

        private static async Task SendToAsync(DatagramSocket socket, HostName host, string port, byte[] data)
        {
            try
            {
                var output = await socket.GetOutputStreamAsync(host, port);
                await output.WriteAsync(data.AsBuffer());
            }
            catch (Exception) { }
        }

        private void Send(IOutputStream output, byte[] data)
        {
            try { var ignored = output.WriteAsync(data.AsBuffer()); }
            catch (Exception ex) { Fail("could not send to " + Device.Name + " (" + ex.Message + ")"); }
        }

        // Apple Lossless, stored uncompressed: a stereo element with the "not compressed" flag, then
        // the samples as big-endian 16-bit pairs, then the end tag. 23 + 352 x 32 + 3 bits = 1412 bytes.
        public const int AlacSize = (23 + FramesPerPacket * 32 + 3 + 7) / 8;

        public static void EncodeAlac(byte[] pcm, byte[] output, int offset)
        {
            var bits = new BitWriter(output, offset);
            bits.Write(1, 3);       // element: channel pair
            bits.Write(0, 4);       // element instance
            bits.Write(0, 12);      // unused
            bits.Write(0, 1);       // no frame count: a full 352
            bits.Write(0, 2);       // no shift
            bits.Write(1, 1);       // not compressed
            for (int i = 0; i < FramesPerPacket * 4; i += 2)
            {
                bits.Write(pcm[i + 1], 8);
                bits.Write(pcm[i], 8);
            }
            bits.Write(7, 3);       // end
        }

        private struct BitWriter
        {
            private readonly byte[] _data;
            private int _bit;

            public BitWriter(byte[] data, int offset)
            {
                _data = data;
                _bit = offset * 8;
                Array.Clear(data, offset, data.Length - offset);
            }

            public void Write(int value, int count)
            {
                for (int i = count - 1; i >= 0; i--)
                {
                    if (((value >> i) & 1) != 0) _data[_bit >> 3] |= (byte)(0x80 >> (_bit & 7));
                    _bit++;
                }
            }
        }

        private static readonly DateTime NtpEpoch = new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private readonly DateTime _startUtc = DateTime.UtcNow;

        private ulong NtpNow()
        {
            double seconds = (_startUtc - NtpEpoch).TotalSeconds + _clock.Elapsed.TotalSeconds;
            ulong whole = (ulong)seconds;
            ulong fraction = (ulong)((seconds - whole) * 4294967296.0);
            return whole << 32 | fraction;
        }

        private static void WriteUInt32(byte[] data, int at, uint value)
        {
            data[at] = (byte)(value >> 24); data[at + 1] = (byte)(value >> 16);
            data[at + 2] = (byte)(value >> 8); data[at + 3] = (byte)value;
        }

        private static void WriteNtp(byte[] data, int at, ulong value)
        {
            WriteUInt32(data, at, (uint)(value >> 32));
            WriteUInt32(data, at + 4, (uint)value);
        }

        // ------------------------------------------------------------ End

        /// <summary>Ends the session: the receiver stops and lets go.</summary>
        public async Task StopAsync()
        {
            if (_closing.IsCancellationRequested) return;
            try
            {
                var teardown = RequestAsync("TEARDOWN", _url, null, null);
                await Task.WhenAny(teardown, Task.Delay(3000));
            }
            catch (Exception) { }
            Dispose();
        }

        public void Dispose()
        {
            _closing.Cancel();
            try { _events?.Dispose(); } catch { }
            try { _ptp?.Dispose(); } catch { }
            try { _rtsp.Dispose(); } catch { }
            try { _control?.Dispose(); } catch { }
            try { _timing?.Dispose(); } catch { }
        }
    }
}
