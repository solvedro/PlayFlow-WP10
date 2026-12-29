using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PlxFlow.Services.WireGuard;
using Windows.Networking;
using Windows.Networking.Sockets;
using Windows.Storage.Streams;

namespace PlxFlow.Services.AirPlay
{
    /// <summary>
    /// A paired AirPlay 2 connection: frames of up to 1024 bytes, each a 2-byte little-endian length
    /// (also the authenticated data) and the ChaCha20-Poly1305 ciphertext with its tag; the nonce is a
    /// counter per direction.
    /// </summary>
    public sealed class HapStream : Stream
    {
        private readonly Stream _in, _out;
        private readonly byte[] _writeKey, _readKey;
        private ulong _writeCounter, _readCounter;
        private byte[] _plain = new byte[0];
        private int _plainAt;

        public HapStream(Stream input, Stream output, byte[] writeKey, byte[] readKey)
        {
            _in = input; _out = output; _writeKey = writeKey; _readKey = readKey;
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token)
        {
            while (count > 0)
            {
                int n = Math.Min(1024, count);
                var frame = new byte[n];
                System.Buffer.BlockCopy(buffer, offset, frame, 0, n);
                var length = new[] { (byte)n, (byte)(n >> 8) };
                var sealedFrame = WireGuardCrypto.AeadEncrypt(_writeKey, _writeCounter++, frame, length);
                await _out.WriteAsync(length, 0, 2, token);
                await _out.WriteAsync(sealedFrame, 0, sealedFrame.Length, token);
                offset += n;
                count -= n;
            }
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token)
        {
            if (_plainAt >= _plain.Length)
            {
                var length = new byte[2];
                if (!await ReadExactly(length, token)) return 0;
                int n = length[0] | length[1] << 8;
                var sealedFrame = new byte[n + 16];
                if (!await ReadExactly(sealedFrame, token)) return 0;
                if (!WireGuardCrypto.AeadDecrypt(_readKey, _readCounter++, sealedFrame, out byte[] plain, length))
                    throw new IOException("the receiver's reply could not be decrypted");
                _plain = plain;
                _plainAt = 0;
            }
            int take = Math.Min(count, _plain.Length - _plainAt);
            System.Buffer.BlockCopy(_plain, _plainAt, buffer, offset, take);
            _plainAt += take;
            return take;
        }

        private async Task<bool> ReadExactly(byte[] buffer, CancellationToken token)
        {
            for (int got = 0; got < buffer.Length;)
            {
                int r = await _in.ReadAsync(buffer, got, buffer.Length - got, token);
                if (r <= 0) return false;
                got += r;
            }
            return true;
        }

        public override Task FlushAsync(CancellationToken token) => _out.FlushAsync(token);
        public override void Flush() => _out.Flush();
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count).GetAwaiter().GetResult();
        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer, offset, count).GetAwaiter().GetResult();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    /// <summary>
    /// The clock AirPlay 2 receivers with PTP timing lock to (Samsung soundbars play silence without
    /// it). A minimal unicast PTP grandmaster as AirPlay senders run it: Announce and Signaling every
    /// second and Sync + Follow_Up every 125 ms to each receiver, from UDP 319/320 to its 319/320, and
    /// Delay_Resp in answer to Delay_Req. Times are this clock's nanoseconds, the same ones the audio
    /// sync packets carry.
    /// </summary>
    public sealed class PtpClock : IDisposable
    {
        private static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
        public static ulong NowNs => (ulong)(Clock.ElapsedTicks * (1_000_000_000.0 / System.Diagnostics.Stopwatch.Frequency));

        public ulong ClockId { get; }
        private readonly DatagramSocket _event = new DatagramSocket(), _general = new DatagramSocket();
        private readonly List<HostName> _peers = new List<HostName>();
        private readonly Dictionary<string, IOutputStream> _outputs = new Dictionary<string, IOutputStream>();
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private ushort _announceSeq, _signalingSeq, _syncSeq;

        private PtpClock()
        {
            var id = new byte[8];
            new Random().NextBytes(id);
            ClockId = 0xFFFF000000000000UL | (BitConverter.ToUInt64(id, 0) & 0x0000FFFFFFFFFFFFUL);
        }

        /// <summary>Takes UDP 319 and 320; throws when another program holds them.</summary>
        public static async Task<PtpClock> StartAsync()
        {
            var clock = new PtpClock();
            try
            {
                clock._event.MessageReceived += clock.Received;
                clock._general.MessageReceived += clock.Received;
                await clock._event.BindServiceNameAsync("319");
                await clock._general.BindServiceNameAsync("320");
            }
            catch (Exception ex)
            {
                clock.Dispose();
                throw new InvalidOperationException("the AirPlay 2 clock needs UDP ports 319 and 320 (" + ex.Message + ")");
            }
            var ignored = clock.RunAsync();
            return clock;
        }

        public void AddPeer(string address)
        {
            lock (_peers)
            {
                if (_peers.Exists(p => p.CanonicalName == address)) return;
                _peers.Add(new HostName(address));
            }
        }

        private async Task RunAsync()
        {
            int tick = 0;
            while (!_stop.IsCancellationRequested)
            {
                List<HostName> peers;
                lock (_peers) peers = new List<HostName>(_peers);
                foreach (var peer in peers)
                {
                    try
                    {
                        if (tick % 8 == 0)
                        {
                            await SendAsync(_general, peer, "320", Announce(_announceSeq));
                            await SendAsync(_general, peer, "320", Signaling(_signalingSeq));
                        }
                        ulong now = NowNs;
                        await SendAsync(_event, peer, "319", Sync(_syncSeq));
                        await SendAsync(_general, peer, "320", FollowUp(_syncSeq, now));
                    }
                    catch (Exception) { }       // a receiver gone quiet is the session's business
                }
                if (tick % 8 == 0) { _announceSeq++; _signalingSeq++; }
                _syncSeq++;
                tick++;
                try { await Task.Delay(125, _stop.Token); } catch (TaskCanceledException) { return; }
            }
        }

        private async Task SendAsync(DatagramSocket socket, HostName host, string port, byte[] data)
        {
            string key = (socket == _event ? "e" : "g") + host.CanonicalName + ":" + port;
            IOutputStream output;
            lock (_outputs) _outputs.TryGetValue(key, out output);
            if (output == null)
            {
                output = await socket.GetOutputStreamAsync(host, port);
                lock (_outputs) _outputs[key] = output;
            }
            await output.WriteAsync(data.AsBuffer());
        }

        private void Received(DatagramSocket sender, DatagramSocketMessageReceivedEventArgs args)
        {
            try
            {
                byte[] data;
                using (var reader = args.GetDataReader())
                {
                    data = new byte[reader.UnconsumedBufferLength];
                    reader.ReadBytes(data);
                }
                if (data.Length < 44 || (data[0] & 0x0F) != 0x1) return;      // only Delay_Req needs an answer
                var reply = DelayResp(data, NowNs);
                var ignored = SendAsync(_general, args.RemoteAddress, "320", reply);
            }
            catch (Exception) { }
        }

        // ------------------------------------------------------------ Messages

        private byte[] Header(int type, int length, ushort flags, ushort seq, sbyte interval, byte control = 0)
        {
            var h = new byte[length];
            h[0] = (byte)(0x10 | type);
            h[1] = 2;
            h[2] = (byte)(length >> 8); h[3] = (byte)length;
            h[6] = (byte)(flags >> 8); h[7] = (byte)flags;
            for (int i = 0; i < 8; i++) h[20 + i] = (byte)(ClockId >> (56 - 8 * i));
            h[28] = 0x80; h[29] = 0x05;                         // port 0x8005, as iOS uses
            h[30] = (byte)(seq >> 8); h[31] = (byte)seq;
            h[32] = control;
            h[33] = (byte)interval;
            return h;
        }

        private static void Timestamp(byte[] m, int at, ulong ns)
        {
            ulong s = ns / 1_000_000_000, n = ns % 1_000_000_000;
            m[at] = (byte)(s >> 40); m[at + 1] = (byte)(s >> 32);
            for (int i = 0; i < 4; i++) m[at + 2 + i] = (byte)(s >> (24 - 8 * i));
            for (int i = 0; i < 4; i++) m[at + 6 + i] = (byte)(n >> (24 - 8 * i));
        }

        private void PutClockId(byte[] m, int at)
        {
            for (int i = 0; i < 8; i++) m[at + i] = (byte)(ClockId >> (56 - 8 * i));
        }

        private byte[] Announce(ushort seq)
        {
            var m = Header(0xB, 76, 0x0408, seq, 0);
            // origin timestamp 0 (34..43), currentUtcOffset 0, reserved, priority1 128
            m[47] = 128;
            m[48] = 6; m[49] = 0x21; m[50] = 0x43; m[51] = 0x6A;  // clock class, accuracy, variance
            m[52] = 128;                                           // priority2
            PutClockId(m, 53);                                     // grandmaster
            m[63] = 0x20;                                          // time source: GPS (steps removed 0)
            m[64] = 0x00; m[65] = 0x08; m[66] = 0x00; m[67] = 0x08; // path trace TLV
            PutClockId(m, 68);
            return m;
        }

        private byte[] Signaling(ushort seq)
        {
            var m = Header(0xC, 34 + 10 + 26 + 36, 0x0408, seq, -128, 5);
            int at = 44;                                           // target port identity: zeros
            byte[] t1 = { 0x00, 0x03, 0x00, 0x16, 0x00, 0x0D, 0x93, 0x00, 0x00, 0x01, 0x00, 0x00, 0x03, 0x01 };
            System.Buffer.BlockCopy(t1, 0, m, at, t1.Length);
            at += 4 + 22;
            byte[] t2 = { 0x00, 0x03, 0x00, 0x20, 0x00, 0x0D, 0x93, 0x00, 0x00, 0x05, 0x00, 0x00, 0x03, 0x01 };
            System.Buffer.BlockCopy(t2, 0, m, at, t2.Length);
            return m;
        }

        private byte[] Sync(ushort seq) => Header(0x0, 44, 0x0608, seq, -3);

        private byte[] FollowUp(ushort seq, ulong ns)
        {
            var m = Header(0x8, 34 + 10 + 32 + 20, 0x0408, seq, -3);
            Timestamp(m, 34, ns);
            byte[] t1 = { 0x00, 0x03, 0x00, 0x1C, 0x00, 0x80, 0xC2, 0x00, 0x00, 0x01 };
            System.Buffer.BlockCopy(t1, 0, m, 44, t1.Length);
            byte[] t2 = { 0x00, 0x03, 0x00, 0x10, 0x00, 0x0D, 0x93, 0x00, 0x00, 0x04 };
            System.Buffer.BlockCopy(t2, 0, m, 76, t2.Length);
            PutClockId(m, 86);
            return m;
        }

        private byte[] DelayResp(byte[] request, ulong ns)
        {
            ushort seq = (ushort)(request[30] << 8 | request[31]);
            var m = Header(0x9, 54, 0x0608, seq, -3);
            Timestamp(m, 34, ns);
            System.Buffer.BlockCopy(request, 20, m, 44, 10);              // requesting port identity
            return m;
        }

        public void Dispose()
        {
            _stop.Cancel();
            try { _event.Dispose(); } catch { }
            try { _general.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// The receiver's event connection, encrypted like the control one: it sends requests now and then
    /// and only needs a 200 back.
    /// </summary>
    public sealed class AirPlayEventChannel : IDisposable
    {
        private readonly StreamSocket _socket = new StreamSocket();
        private HapStream _stream;
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();

        public static async Task<AirPlayEventChannel> ConnectAsync(string host, int port, byte[] sessionKey)
        {
            var channel = new AirPlayEventChannel();
            await channel._socket.ConnectAsync(new HostName(host), port.ToString());
            channel._stream = new HapStream(channel._socket.InputStream.AsStreamForRead(0), channel._socket.OutputStream.AsStreamForWrite(0),
                AirPlay2Protocol.Hkdf(sessionKey, "Events-Salt", "Events-Read-Encryption-Key"),
                AirPlay2Protocol.Hkdf(sessionKey, "Events-Salt", "Events-Write-Encryption-Key"));
            var ignored = channel.ServeAsync();
            return channel;
        }

        private async Task ServeAsync()
        {
            var buffer = new byte[4096];
            var pending = new StringBuilder();
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    int n = await _stream.ReadAsync(buffer, 0, buffer.Length, _stop.Token);
                    if (n <= 0) return;
                    pending.Append(Encoding.UTF8.GetString(buffer, 0, n));
                    string text = pending.ToString();
                    int end;
                    while ((end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal)) >= 0)
                    {
                        string head = text.Substring(0, end);
                        int length = 0;
                        string cseq = null;
                        foreach (var line in head.Split(new[] { "\r\n" }, StringSplitOptions.None))
                        {
                            int colon = line.IndexOf(':');
                            if (colon <= 0) continue;
                            string name = line.Substring(0, colon).Trim(), value = line.Substring(colon + 1).Trim();
                            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) int.TryParse(value, out length);
                            if (name.Equals("CSeq", StringComparison.OrdinalIgnoreCase)) cseq = value;
                        }
                        if (text.Length < end + 4 + length) break;
                        text = text.Substring(end + 4 + length);
                        string reply = "RTSP/1.0 200 OK\r\nContent-Length: 0\r\nAudio-Latency: 0\r\n" +
                                       (cseq != null ? "CSeq: " + cseq + "\r\n" : "") + "\r\n";
                        var bytes = Encoding.UTF8.GetBytes(reply);
                        await _stream.WriteAsync(bytes, 0, bytes.Length, _stop.Token);
                        await _stream.FlushAsync(_stop.Token);
                    }
                    pending.Clear();
                    pending.Append(text);
                }
            }
            catch (Exception) { }
        }

        public void Dispose()
        {
            _stop.Cancel();
            try { _socket.Dispose(); } catch { }
        }
    }
}
