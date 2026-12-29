using System;

namespace PlxFlow.Services.Audio
{
    /// <summary>
    /// Converts decoded samples to 16-bit stereo at another rate (AirPlay takes 44.1 kHz only):
    /// a polyphase windowed-sinc filter for the rate (cut just below the lower Nyquist), then TPDF
    /// dither down to 16 bits. Mono is sent on both sides.
    /// </summary>
    public sealed class Resampler
    {
        private const int ZeroCrossings = 16;

        private readonly int _up, _down;          // output rate / input rate = _up / _down
        private readonly int _half, _taps;
        private readonly float[][] _phases;       // [_up][_taps]
        private readonly int _channels;
        private readonly double _scale;           // input sample -> -1..1
        private readonly float[][] _history;      // per channel, input samples not yet used up
        private int _held;                         // samples in _history
        private long _consumed;                    // input samples dropped from the front so far
        private long _next;                        // next output sample, in output samples
        private readonly Random _random = new Random();
        private readonly bool _passThrough;
        private readonly bool _dither;            // 16-bit music at 44.1 kHz goes through untouched

        public Resampler(int inRate, int outRate, int channels, int bitsPerSample)
        {
            _channels = channels;
            _scale = 1.0 / (1L << (bitsPerSample - 1));
            int g = Gcd(inRate, outRate);
            _up = outRate / g;
            _down = inRate / g;
            _passThrough = _up == _down;
            _dither = !_passThrough || bitsPerSample > 16;
            _history = new float[channels][];
            for (int c = 0; c < channels; c++) _history[c] = new float[8192];
            if (_passThrough) return;

            double ratio = Math.Max(1.0, _down / (double)_up);      // how much the band shrinks
            double cutoff = 0.95 / ratio;                            // of the input Nyquist
            _half = (int)Math.Ceiling(ZeroCrossings * ratio);
            _taps = 2 * _half;
            _phases = new float[_up][];
            for (int p = 0; p < _up; p++)
            {
                var h = new float[_taps];
                double sum = 0;
                for (int k = 0; k < _taps; k++)
                {
                    // Tap k reads input sample (base - half + 1 + k); the output sits at base + p / up.
                    double t = k - _half + 1 - p / (double)_up;
                    double x = t * cutoff;
                    double sinc = Math.Abs(x) < 1e-9 ? 1 : Math.Sin(Math.PI * x) / (Math.PI * x);
                    double w = t / _half;
                    double window = Math.Abs(w) >= 1 ? 0 : 0.42 + 0.5 * Math.Cos(Math.PI * w) + 0.08 * Math.Cos(2 * Math.PI * w);
                    double v = sinc * window;
                    h[k] = (float)v;
                    sum += v;
                }
                for (int k = 0; k < _taps; k++) h[k] = (float)(h[k] / sum);
                _phases[p] = h;
            }
        }

        private static int Gcd(int a, int b) { while (b != 0) { int t = a % b; a = b; b = t; } return a; }

        /// <summary>
        /// Adds samples[c][from .. from+count) and writes what can be produced as 16-bit stereo LE
        /// into <paramref name="output"/> (grown when needed). Returns the bytes written.
        /// </summary>
        public int Process(long[][] samples, int from, int count, ref byte[] output)
        {
            Append(samples, from, count);
            int frames = 0;
            int at = 0;
            int maxFrames = _passThrough ? _held : (int)((((long)(_consumed + _held - _half) * _up) / _down) - _next + 2);
            if (maxFrames < 0) maxFrames = 0;
            if (output.Length < maxFrames * 4) output = new byte[maxFrames * 4 + 64];

            if (_passThrough)
            {
                for (int i = 0; i < _held; i++)
                {
                    Put(output, at, _history[0][i], _history[_channels > 1 ? 1 : 0][i]);
                    at += 4;
                }
                frames = _held;
                Drop(_held);
                return frames * 4;
            }

            while (true)
            {
                long position = _next * _down;              // in input samples x _up
                long baseIndex = position / _up;
                int phase = (int)(position % _up);
                long first = baseIndex - _half + 1;          // first input sample the filter reads
                long last = baseIndex + _half;               // last one
                if (last >= _consumed + _held) break;        // needs more input
                int start = (int)(first - _consumed);
                var h = _phases[phase];
                float left = 0, right = 0;
                var l = _history[0];
                var r = _history[_channels > 1 ? 1 : 0];
                for (int k = 0; k < _taps; k++)
                {
                    int i = start + k;
                    if (i < 0) continue;                     // before the start of the track: silence
                    left += l[i] * h[k];
                    right += r[i] * h[k];
                }
                if (at + 4 > output.Length) Array.Resize(ref output, output.Length * 2);
                Put(output, at, left, right);
                at += 4;
                _next++;
            }
            long keepFrom = (_next * _down) / _up - _half + 1;
            if (keepFrom > _consumed) Drop((int)Math.Min(_held, keepFrom - _consumed));
            return at;
        }

        /// <summary>Forgets everything held (after a seek).</summary>
        public void Reset()
        {
            _held = 0;
            _consumed = 0;
            _next = 0;
        }

        private void Append(long[][] samples, int from, int count)
        {
            if (_held + count > _history[0].Length)
            {
                int size = Math.Max(_history[0].Length * 2, _held + count);
                for (int c = 0; c < _channels; c++) Array.Resize(ref _history[c], size);
            }
            for (int c = 0; c < _channels; c++)
            {
                var src = samples[c];
                var dst = _history[c];
                for (int i = 0; i < count; i++) dst[_held + i] = (float)(src[from + i] * _scale);
            }
            _held += count;
        }

        private void Drop(int n)
        {
            if (n <= 0) return;
            for (int c = 0; c < _channels; c++) Array.Copy(_history[c], n, _history[c], 0, _held - n);
            _held -= n;
            _consumed += n;
        }

        private void Put(byte[] output, int at, float left, float right)
        {
            short a = Dither(left), b = Dither(right);
            output[at] = (byte)a; output[at + 1] = (byte)(a >> 8);
            output[at + 2] = (byte)b; output[at + 3] = (byte)(b >> 8);
        }

        // Triangular dither of one 16-bit step, then rounding and clipping.
        private short Dither(float value)
        {
            double noise = _dither ? _random.NextDouble() - _random.NextDouble() : 0;
            double v = Math.Round(value * 32767.0 + noise);
            return (short)Math.Max(-32768, Math.Min(32767, v));
        }
    }
}
