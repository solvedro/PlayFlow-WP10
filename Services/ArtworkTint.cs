using System;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.UI;

namespace PlxFlow.Services
{
    /// <summary>
    /// The background colour of the album theme: the cover's main hue, made deep enough that white
    /// text stays readable on it.
    /// </summary>
    public static class ArtworkTint
    {
        private static readonly Windows.Web.Http.HttpClient Http = new Windows.Web.Http.HttpClient();

        /// <summary>A colour for the cover at this address (http or ms-appdata), or null if it cannot be read.</summary>
        public static async Task<Color?> FromUrlAsync(string url)
        {
            if (string.IsNullOrEmpty(url)) return null;
            try
            {
                IRandomAccessStream stream;
                if (url.StartsWith("ms-appdata:", StringComparison.OrdinalIgnoreCase))
                {
                    var file = await StorageFile.GetFileFromApplicationUriAsync(new Uri(url));
                    stream = await file.OpenReadAsync();
                }
                else
                {
                    var buffer = await Http.GetBufferAsync(new Uri(url));
                    var memory = new InMemoryRandomAccessStream();
                    await memory.WriteAsync(buffer);
                    memory.Seek(0);
                    stream = memory;
                }
                using (stream)
                {
                    var decoder = await BitmapDecoder.CreateAsync(stream);
                    var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
                        new BitmapTransform { ScaledWidth = 32, ScaledHeight = 32, InterpolationMode = BitmapInterpolationMode.Linear },
                        ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
                    return Pick(pixels.DetachPixelData());
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// Puts the pixels in twelve hue buckets, weighted by how colourful they are, and takes the
        /// strongest bucket's average; a grey cover gives a dark grey.
        /// </summary>
        public static Color Pick(byte[] bgra)
        {
            const int buckets = 12;
            var weight = new double[buckets];
            var r = new double[buckets];
            var g = new double[buckets];
            var b = new double[buckets];
            double greyWeight = 0, greyL = 0;
            for (int i = 0; i + 3 < bgra.Length; i += 4)
            {
                double pb = bgra[i] / 255.0, pg = bgra[i + 1] / 255.0, pr = bgra[i + 2] / 255.0;
                ToHsl(pr, pg, pb, out double h, out double s, out double l);
                if (l < 0.08 || l > 0.92) continue;             // black borders and white text say little
                double w = s * (1 - Math.Abs(l - 0.5) * 1.6);
                greyWeight += 1;
                greyL += l;
                if (s < 0.15 || w <= 0) continue;
                int k = (int)(h * buckets) % buckets;
                weight[k] += w;
                r[k] += pr * w; g[k] += pg * w; b[k] += pb * w;
            }
            int best = 0;
            for (int k = 1; k < buckets; k++) if (weight[k] > weight[best]) best = k;
            if (weight[best] < 1.5)
            {
                double l = greyWeight > 0 ? greyL / greyWeight : 0.2;
                return FromHsl(0, 0, Clamp(l * 0.35, 0.12, 0.2));
            }
            ToHsl(r[best] / weight[best], g[best] / weight[best], b[best] / weight[best], out double hue, out double sat, out double light);
            return FromHsl(hue, Clamp(sat, 0.25, 0.5), 0.28);
        }

        private static double Clamp(double v, double lo, double hi) => v < lo ? lo : v > hi ? hi : v;

        private static void ToHsl(double r, double g, double b, out double h, out double s, out double l)
        {
            double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
            l = (max + min) / 2;
            double d = max - min;
            if (d < 1e-6) { h = 0; s = 0; return; }
            s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
            if (max == r) h = (g - b) / d + (g < b ? 6 : 0);
            else if (max == g) h = (b - r) / d + 2;
            else h = (r - g) / d + 4;
            h /= 6;
        }

        private static Color FromHsl(double h, double s, double l)
        {
            double q = l < 0.5 ? l * (1 + s) : l + s - l * s, p = 2 * l - q;
            return Color.FromArgb(255, Channel(p, q, h + 1 / 3.0), Channel(p, q, h), Channel(p, q, h - 1 / 3.0));
        }

        private static byte Channel(double p, double q, double t)
        {
            if (t < 0) t += 1;
            if (t > 1) t -= 1;
            double v = t < 1 / 6.0 ? p + (q - p) * 6 * t : t < 0.5 ? q : t < 2 / 3.0 ? p + (q - p) * (2 / 3.0 - t) * 6 : p;
            return (byte)Math.Round(Clamp(v, 0, 1) * 255);
        }
    }
}
