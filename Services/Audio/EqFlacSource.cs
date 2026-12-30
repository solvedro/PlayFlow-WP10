using System;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.Media.Core;
using Windows.Media.MediaProperties;

namespace PlxFlow.Services.Audio
{
    /// <summary>
    /// Plays a FLAC file through Windows' normal (shared) output with the parametric EQ applied:
    /// PlayFlow decodes it, <see cref="EqProcessor"/> filters it, and a MediaStreamSource hands the
    /// samples to MediaPlayer at the file's own rate and bit depth. The EQ is picked up per block, so
    /// switching it off or choosing another profile is heard at once.
    /// </summary>
    public sealed class EqFlacSource : IDisposable
    {
        private readonly StreamBuffer _source = new StreamBuffer();
        private readonly CancellationTokenSource _cancel = new CancellationTokenSource();
        private readonly object _gate = new object();
        private FlacDecoder _decoder;
        private EqProcessor _eq;
        private int _rate, _channels, _bits, _container;
        private long _skip, _nextFrame;
        private byte[] _pack = new byte[0];

        private EqFlacSource() { }

        /// <summary>What to give MediaPlayer.</summary>
        public MediaSource Media { get; private set; }

        /// <summary>Starts fetching <paramref name="file"/> and returns once its format is known.</summary>
        public static async Task<EqFlacSource> OpenAsync(Uri file)
        {
            var s = new EqFlacSource();
            var fill = ExclusiveOutput.FillAsync(file, s._source, s._cancel.Token);
            try
            {
                await Task.Run(() =>
                {
                    s._decoder = new FlacDecoder(s._source);
                    s._decoder.ReadHeader();
                });
            }
            catch { s.Dispose(); throw; }
            s.Media = MediaSource.CreateFromMediaStreamSource(s.Create());
            return s;
        }

        private MediaStreamSource Create()
        {
            _rate = _decoder.SampleRate;
            _channels = _decoder.Channels;
            _bits = _decoder.BitsPerSample;
            _container = _bits <= 16 ? 16 : _bits <= 24 ? 24 : 32;
            var props = AudioEncodingProperties.CreatePcm((uint)_rate, (uint)_channels, (uint)_container);
            var mss = new MediaStreamSource(new AudioStreamDescriptor(props))
            {
                CanSeek = _decoder.TotalSamples > 0,
                BufferTime = TimeSpan.FromMilliseconds(500)
            };
            if (_decoder.TotalSamples > 0) mss.Duration = TimeSpan.FromSeconds((double)_decoder.TotalSamples / _rate);
            mss.Starting += (sender, args) =>
            {
                var at = args.Request.StartPosition;
                if (at.HasValue && mss.CanSeek)
                {
                    var deferral = args.Request.GetDeferral();
                    Task.Run(() =>
                    {
                        try
                        {
                            lock (_gate)
                            {
                                long target = (long)(at.Value.TotalSeconds * _rate);
                                target = Math.Max(0, Math.Min(target, _decoder.TotalSamples - 1));
                                long frameStart = _decoder.SeekToSample(target);
                                _skip = target - frameStart;
                                _nextFrame = target;
                                _eq?.Reset();
                            }
                            args.Request.SetActualStartPosition(TimeSpan.FromSeconds((double)_nextFrame / _rate));
                        }
                        catch { }
                        deferral.Complete();
                    });
                }
            };
            mss.SampleRequested += (sender, args) =>
            {
                var deferral = args.Request.GetDeferral();
                Task.Run(() =>
                {
                    try { args.Request.Sample = NextSample(); }
                    catch (OperationCanceledException) { args.Request.Sample = null; }
                    catch { args.Request.Sample = null; sender.NotifyError(MediaStreamSourceErrorStatus.Other); }
                    deferral.Complete();
                });
            };
            mss.Closed += (sender, args) => Dispose();
            return mss;
        }

        /// <summary>About a tenth of a second of filtered audio; null at the end of the file.</summary>
        private MediaStreamSample NextSample()
        {
            lock (_gate)
            {
                int want = Math.Max(1024, _rate / 10);
                int bytesPerFrame = _channels * _container / 8;
                int shift = _container - _bits;
                var output = new byte[want * bytesPerFrame + 65536 * bytesPerFrame];
                int frames = 0;
                long start = _nextFrame;
                while (frames < want)
                {
                    if (!_decoder.ReadFrame()) break;
                    int count = _decoder.BlockSize;
                    int from = 0;
                    if (_skip > 0) { from = (int)Math.Min(_skip, count); _skip -= from; }
                    if (from >= count) continue;

                    var wanted = Eq.Active;
                    if (wanted == null) _eq = null;
                    else if (_eq == null || _eq.Profile != wanted) _eq = new EqProcessor(wanted, _rate, _channels, _bits);
                    _eq?.Process(_decoder.Samples, from, count);

                    int n = count - from;
                    if ((frames + n) * bytesPerFrame > output.Length) Array.Resize(ref output, (frames + n) * bytesPerFrame);
                    if (_pack.Length < n * bytesPerFrame) _pack = new byte[count * bytesPerFrame];
                    ExclusiveOutput.Pack(_decoder.Samples, from, n, _channels, _container, shift, _pack);
                    Buffer.BlockCopy(_pack, 0, output, frames * bytesPerFrame, n * bytesPerFrame);
                    frames += n;
                }
                if (frames == 0) return null;
                _nextFrame = start + frames;
                var sample = MediaStreamSample.CreateFromBuffer(output.AsBuffer(0, frames * bytesPerFrame),
                    TimeSpan.FromSeconds((double)start / _rate));
                sample.Duration = TimeSpan.FromSeconds((double)frames / _rate);
                return sample;
            }
        }

        public void Dispose()
        {
            _cancel.Cancel();
            _source.Close();
        }
    }
}
