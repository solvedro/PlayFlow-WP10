using System;
using System.Threading.Tasks;
using PlxFlow.Models;
using Windows.Data.Xml.Dom;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.UI.Notifications;

namespace PlxFlow.Services
{
    /// <summary>
    /// The Start tile shows the song playing: its cover with the title and artist. The cover is copied
    /// into the app's own storage first, because the tile cannot fetch from the server itself (it may
    /// need a token, the WireGuard tunnel or the local network) and takes images of 200 KB at most.
    /// </summary>
    public static class LiveTile
    {
        private const int Size = 512;
        private static readonly Windows.Web.Http.HttpClient Http = new Windows.Web.Http.HttpClient();
        private static string _shown = "";
        private static int _generation;

        /// <summary>Shows <paramref name="track"/> on the tile, or the plain logo when null. Repeated calls for the same song do nothing.</summary>
        public static async void Show(PlexTrack track, string coverUrl)
        {
            string key = track == null ? "" : track.RatingKey + "|" + coverUrl;
            if (key == _shown) return;
            _shown = key;
            int generation = ++_generation;
            try
            {
                var updater = TileUpdateManager.CreateTileUpdaterForApplication();
                if (track == null) { updater.Clear(); return; }

                string image = string.IsNullOrEmpty(coverUrl) ? null : await CopyCoverAsync(coverUrl, generation);
                if (generation != _generation) return;   // another song started meanwhile
                var xml = new XmlDocument();
                xml.LoadXml(Template(track.Title, track.Artist, track.Album, image));
                updater.Update(new TileNotification(xml));
            }
            catch { }
        }

        private static async Task<string> CopyCoverAsync(string url, int generation)
        {
            try
            {
                IRandomAccessStream source;
                if (url.StartsWith("ms-appdata:") || url.StartsWith("ms-appx:"))
                    source = await (await StorageFile.GetFileFromApplicationUriAsync(new Uri(url))).OpenReadAsync();
                else
                {
                    var buffer = await Http.GetBufferAsync(new Uri(url));
                    var memory = new InMemoryRandomAccessStream();
                    await memory.WriteAsync(buffer);
                    memory.Seek(0);
                    source = memory;
                }

                using (source)
                {
                    var decoder = await BitmapDecoder.CreateAsync(source);
                    double scale = Math.Min(1.0, (double)Size / Math.Max(decoder.PixelWidth, decoder.PixelHeight));
                    var pixels = await decoder.GetPixelDataAsync(
                        BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
                        new BitmapTransform
                        {
                            ScaledWidth = (uint)Math.Max(1, decoder.PixelWidth * scale),
                            ScaledHeight = (uint)Math.Max(1, decoder.PixelHeight * scale),
                            InterpolationMode = BitmapInterpolationMode.Fant
                        },
                        ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);

                    // A new name for every song: the Start screen keeps images by address.
                    var folder = await ApplicationData.Current.LocalFolder.CreateFolderAsync("tile", CreationCollisionOption.OpenIfExists);
                    foreach (var old in await folder.GetFilesAsync())
                        try { await old.DeleteAsync(); } catch { }
                    string name = $"cover{generation}.jpg";
                    var file = await folder.CreateFileAsync(name, CreationCollisionOption.ReplaceExisting);
                    using (var output = await file.OpenAsync(FileAccessMode.ReadWrite))
                    {
                        var options = new BitmapPropertySet { ["ImageQuality"] = new BitmapTypedValue(0.85, Windows.Foundation.PropertyType.Single) };
                        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, output, options);
                        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
                            (uint)Math.Max(1, decoder.PixelWidth * scale), (uint)Math.Max(1, decoder.PixelHeight * scale),
                            96, 96, pixels.DetachPixelData());
                        await encoder.FlushAsync();
                    }
                    return "ms-appdata:///local/tile/" + name;
                }
            }
            catch { return null; }
        }

        private static string Template(string title, string artist, string album, string image)
        {
            string t = Escape(title), a = Escape(artist), al = Escape(album);
            string background = image == null ? "" : $"<image placement=\"background\" src=\"{image}\" hint-overlay=\"40\"/>";
            return "<tile><visual branding=\"name\">" +
                   $"<binding template=\"TileSmall\">{background}</binding>" +
                   $"<binding template=\"TileMedium\" hint-textStacking=\"bottom\">{background}" +
                   $"<text hint-style=\"caption\" hint-wrap=\"true\" hint-maxLines=\"2\">{t}</text>" +
                   $"<text hint-style=\"captionSubtle\">{a}</text></binding>" +
                   $"<binding template=\"TileWide\" hint-textStacking=\"bottom\">{background}" +
                   $"<text hint-style=\"body\">{t}</text>" +
                   $"<text hint-style=\"captionSubtle\">{a}</text></binding>" +
                   $"<binding template=\"TileLarge\" hint-textStacking=\"bottom\">{background}" +
                   $"<text hint-style=\"subtitle\" hint-wrap=\"true\" hint-maxLines=\"2\">{t}</text>" +
                   $"<text hint-style=\"bodySubtle\">{a}</text>" +
                   $"<text hint-style=\"captionSubtle\">{al}</text></binding>" +
                   "</visual></tile>";
        }

        private static string Escape(string s) =>
            (s ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
    }
}
