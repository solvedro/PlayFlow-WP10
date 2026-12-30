using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Windows.Data.Json;
using Windows.Storage;

namespace PlxFlow.Services.Audio
{
    /// <summary>
    /// A parametric EQ profile in AutoEq's "ParametricEQ.txt" form (also Equalizer APO's):
    ///     Preamp: -6.3 dB
    ///     Filter 1: ON LSC Fc 105 Hz Gain 5.9 dB Q 0.70
    /// The same reader as PlayFlow for Android, so profiles and QR codes move between the two.
    /// </summary>
    public sealed class EqProfile
    {
        public enum Kind { Peak, LowShelf, HighShelf }

        public sealed class Filter
        {
            public Kind Type; public double Freq, GainDb, Q;
        }

        public string Name { get; }
        public double PreampDb { get; }
        public IReadOnlyList<Filter> Filters { get; }

        private EqProfile(string name, double preampDb, List<Filter> filters)
        {
            Name = name; PreampDb = preampDb; Filters = filters;
        }

        public string Summary =>
            $"{Filters.Count} filters · preamp {PreampDb.ToString("0.0", CultureInfo.InvariantCulture)} dB";

        private static readonly Regex PreampRx = new Regex(@"^\s*Preamp:\s*(-?[\d.]+)\s*dB", RegexOptions.IgnoreCase);
        private static readonly Regex FilterRx = new Regex(@"^\s*Filter\s*\d*\s*:\s*ON\s+(PK|PEQ|LSC|LS|HSC|HS)\b(.*)$", RegexOptions.IgnoreCase);
        private static readonly Regex FcRx = new Regex(@"\bFc\s+([\d.]+)\s*Hz", RegexOptions.IgnoreCase);
        private static readonly Regex GainRx = new Regex(@"\bGain\s+(-?[\d.]+)\s*dB", RegexOptions.IgnoreCase);
        private static readonly Regex QRx = new Regex(@"\bQ\s+([\d.]+)", RegexOptions.IgnoreCase);

        /// <summary>Reads a profile; null when the text holds no enabled filter. "OFF" lines are skipped.</summary>
        public static EqProfile Parse(string name, string text)
        {
            double preamp = 0;
            var filters = new List<Filter>();
            foreach (var raw in (text ?? "").Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                var p = PreampRx.Match(line);
                if (p.Success) preamp = Num(p.Groups[1].Value) ?? 0;
                var m = FilterRx.Match(line);
                if (!m.Success) continue;
                string t = m.Groups[1].Value.ToUpperInvariant();
                var kind = t == "LSC" || t == "LS" ? Kind.LowShelf : t == "HSC" || t == "HS" ? Kind.HighShelf : Kind.Peak;
                string rest = m.Groups[2].Value;
                double? fc = Num(FcRx.Match(rest).Groups[1].Value);
                double? gain = Num(GainRx.Match(rest).Groups[1].Value);
                double q = Num(QRx.Match(rest).Groups[1].Value) ?? 0.707;
                if (fc == null || gain == null || fc <= 0 || q <= 0) continue;
                filters.Add(new Filter { Type = kind, Freq = fc.Value, GainDb = gain.Value, Q = q });
            }
            return filters.Count == 0 ? null : new EqProfile(name, preamp, filters);
        }

        /// <summary>The profile in AutoEq's form, without comments or disabled filters.</summary>
        public string ToText()
        {
            var lines = new List<string> { string.Format(CultureInfo.InvariantCulture, "Preamp: {0:0.0} dB", PreampDb) };
            for (int i = 0; i < Filters.Count; i++)
            {
                var f = Filters[i];
                string type = f.Type == Kind.LowShelf ? "LSC" : f.Type == Kind.HighShelf ? "HSC" : "PK";
                string fc = f.Freq == Math.Floor(f.Freq) ? ((long)f.Freq).ToString(CultureInfo.InvariantCulture)
                                                          : f.Freq.ToString("0.0", CultureInfo.InvariantCulture);
                lines.Add(string.Format(CultureInfo.InvariantCulture, "Filter {0}: ON {1} Fc {2} Hz Gain {3:0.0} dB Q {4:0.00}",
                    i + 1, type, fc, f.GainDb, f.Q));
            }
            return string.Join("\n", lines);
        }

        private static double? Num(string s) =>
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : (double?)null;
    }

    /// <summary>
    /// Applies an <see cref="EqProfile"/> to decoded FLAC samples in place: RBJ biquads in double
    /// precision, then back to the file's bit depth with TPDF dither and clipping at full scale.
    /// One per stream (it keeps filter state); not thread-safe.
    /// </summary>
    public sealed class EqProcessor
    {
        private readonly int _channels;
        private readonly double _full, _preamp;
        private readonly long _max, _min;
        private readonly double[][] _coeffs;
        private readonly double[][][] _state;
        private readonly Random _random = new Random();

        public EqProfile Profile { get; }

        public EqProcessor(EqProfile profile, int rate, int channels, int bits)
        {
            Profile = profile;
            _channels = channels;
            _full = 1L << (bits - 1);
            _max = (1L << (bits - 1)) - 1;
            _min = -(1L << (bits - 1));
            _preamp = Math.Pow(10, profile.PreampDb / 20);
            // A filter at or near Nyquist means nothing at this rate (and is unstable): leave it out.
            _coeffs = profile.Filters.Where(f => f.Freq < rate * 0.49).Select(f => Design(f, rate)).ToArray();
            _state = Enumerable.Range(0, channels).Select(_ => _coeffs.Select(__ => new double[2]).ToArray()).ToArray();
        }

        /// <summary>Filters frames [from, to) of each channel.</summary>
        public void Process(long[][] samples, int from, int to)
        {
            for (int c = 0; c < _channels; c++)
            {
                var s = samples[c];
                var z = _state[c];
                for (int i = from; i < to; i++)
                {
                    double x = s[i] / _full * _preamp;
                    for (int k = 0; k < _coeffs.Length; k++)
                    {
                        var b = _coeffs[k];
                        var st = z[k];
                        double y = b[0] * x + st[0];          // transposed direct form II
                        st[0] = b[1] * x - b[3] * y + st[1];
                        st[1] = b[2] * x - b[4] * y;
                        x = y;
                    }
                    double dither = _random.NextDouble() - _random.NextDouble();   // TPDF, ±1 LSB
                    long v = (long)Math.Round(x * _full + dither);
                    s[i] = v > _max ? _max : v < _min ? _min : v;
                }
            }
        }

        /// <summary>Clears the filters' memory, so a seek does not carry a tail from the old position.</summary>
        public void Reset()
        {
            foreach (var ch in _state) foreach (var st in ch) { st[0] = 0; st[1] = 0; }
        }

        /// <summary>Normalised biquad coefficients {b0, b1, b2, a1, a2}.</summary>
        public static double[] Design(EqProfile.Filter f, int rate)
        {
            double a = Math.Pow(10, f.GainDb / 40);
            double w0 = 2 * Math.PI * f.Freq / rate;
            double cw = Math.Cos(w0);
            double alpha = Math.Sin(w0) / (2 * f.Q);
            double b0, b1, b2, a0, a1, a2;
            double r = 2 * Math.Sqrt(a) * alpha;
            switch (f.Type)
            {
                case EqProfile.Kind.LowShelf:
                    b0 = a * ((a + 1) - (a - 1) * cw + r); b1 = 2 * a * ((a - 1) - (a + 1) * cw); b2 = a * ((a + 1) - (a - 1) * cw - r);
                    a0 = (a + 1) + (a - 1) * cw + r; a1 = -2 * ((a - 1) + (a + 1) * cw); a2 = (a + 1) + (a - 1) * cw - r;
                    break;
                case EqProfile.Kind.HighShelf:
                    b0 = a * ((a + 1) + (a - 1) * cw + r); b1 = -2 * a * ((a - 1) + (a + 1) * cw); b2 = a * ((a + 1) + (a - 1) * cw - r);
                    a0 = (a + 1) - (a - 1) * cw + r; a1 = 2 * ((a - 1) - (a + 1) * cw); a2 = (a + 1) - (a - 1) * cw - r;
                    break;
                default:
                    b0 = 1 + alpha * a; b1 = -2 * cw; b2 = 1 - alpha * a;
                    a0 = 1 + alpha / a; a1 = -2 * cw; a2 = 1 - alpha / a;
                    break;
            }
            return new[] { b0 / a0, b1 / a0, b2 / a0, a1 / a0, a2 / a0 };
        }
    }

    /// <summary>
    /// The saved EQ: imported profiles, the selected one and an on/off switch. Off leaves the samples
    /// untouched. Profiles keep their text and are read again at start.
    /// </summary>
    public static class Eq
    {
        private const string OnKey = "eq_on", SelectedKey = "eq_selected";
        // A file, not a setting: a setting holds at most 8 KB, about a dozen profiles.
        private static string FilePath => System.IO.Path.Combine(ApplicationData.Current.LocalFolder.Path, "eq_profiles.json");
        private static readonly List<KeyValuePair<string, string>> Texts = new List<KeyValuePair<string, string>>();
        private static readonly Dictionary<string, EqProfile> Parsed = new Dictionary<string, EqProfile>();
        private static bool _loaded;

        /// <summary>Raised when the active profile changes (on, off or another one selected).</summary>
        public static event Action Changed;

        private static IDictionary<string, object> Settings => ApplicationData.Current.LocalSettings.Values;

        /// <summary>The profile to apply now, or null when the EQ is off; read by the players per block.</summary>
        public static volatile EqProfile Active;

        public static IReadOnlyList<string> Names { get { Load(); return Texts.Select(t => t.Key).ToList(); } }
        public static EqProfile Profile(string name) { Load(); return Parsed.TryGetValue(name, out var p) ? p : null; }

        public static string Selected
        {
            get { Load(); return Settings.TryGetValue(SelectedKey, out var v) && v is string s && Parsed.ContainsKey(s) ? s : null; }
            set { Settings[SelectedKey] = value; Refresh(); }
        }

        public static bool Enabled
        {
            get => Settings.TryGetValue(OnKey, out var v) && v is bool b && b;
            set { Settings[OnKey] = value; Refresh(); }
        }

        public static void Load()
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                if (System.IO.File.Exists(FilePath))
                    foreach (var o in JsonArray.Parse(System.IO.File.ReadAllText(FilePath)))
                    {
                        var obj = o.GetObject();
                        Put(obj.GetNamedString("name", ""), obj.GetNamedString("text", ""));
                    }
            }
            catch { }
            Refresh();
        }

        /// <summary>Saves <paramref name="text"/> under <paramref name="name"/> (replacing one of that name), selects it and turns the EQ on.</summary>
        public static bool Import(string name, string text)
        {
            Load();
            if (!Put(name, text)) return false;
            Settings[SelectedKey] = name;
            Settings[OnKey] = true;
            Save();
            return true;
        }

        public static void Remove(string name)
        {
            Load();
            Texts.RemoveAll(t => t.Key == name);
            Parsed.Remove(name);
            if (Settings.TryGetValue(SelectedKey, out var v) && v as string == name)
                Settings[SelectedKey] = Texts.Count > 0 ? Texts[0].Key : null;
            Save();
        }

        private static bool Put(string name, string text)
        {
            var p = EqProfile.Parse(name, text);
            if (p == null) return false;
            Texts.RemoveAll(t => t.Key == name);
            Texts.Add(new KeyValuePair<string, string>(name, text));
            Parsed[name] = p;
            return true;
        }

        private static void Save()
        {
            var all = new JsonArray();
            foreach (var t in Texts)
                all.Add(new JsonObject { ["name"] = JsonValue.CreateStringValue(t.Key), ["text"] = JsonValue.CreateStringValue(t.Value) });
            try { System.IO.File.WriteAllText(FilePath, all.Stringify()); } catch { }
            Refresh();
        }

        private static void Refresh()
        {
            string sel = Selected;
            Active = Enabled && sel != null ? Parsed[sel] : null;
            Changed?.Invoke();
        }
    }
}
