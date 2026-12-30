using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using PlxFlow.Services.Audio;
using ZXing;
using ZXing.Common;
using ZXing.QrCode;
using ZXing.QrCode.Internal;

namespace PlxFlow.Services
{
    /// <summary>
    /// What a PlayFlow QR code carries, the same as in PlayFlow for Android, so codes work across both.
    /// Plain text, so any scanner shows something readable:
    ///
    ///     PLXFLOW-PL1            PLXFLOW-EQ1
    ///     &lt;server id&gt;            &lt;profile name&gt;
    ///     &lt;playlist name&gt;        Preamp: -6.4 dB
    ///     12345,12346,...        Filter 1: ON PK Fc 105 Hz Gain 6.2 dB Q 0.70 ...
    ///
    /// A playlist travels as the songs' ids on its Plex server, so it opens only on that server.
    /// </summary>
    public static class Share
    {
        private const string PlaylistTag = "PLXFLOW-PL1";
        private const string EqTag = "PLXFLOW-EQ1";

        public sealed class Playlist
        {
            public string Server, Name;
            public List<string> Keys;
        }

        public static string PlaylistText(string server, string name, IEnumerable<string> keys) =>
            PlaylistTag + "\n" + server + "\n" + OneLine(name) + "\n" + string.Join(",", keys);

        public static Playlist ParsePlaylist(string text)
        {
            var lines = (text ?? "").Trim().Replace("\r", "").Split(new[] { '\n' }, 4);
            if (lines.Length < 4 || lines[0].Trim() != PlaylistTag) return null;
            var keys = lines[3].Split(',').Select(k => k.Trim()).Where(k => k.Length > 0 && k.All(char.IsLetterOrDigit)).ToList();
            if (keys.Count == 0) return null;
            string name = lines[2].Trim();
            return new Playlist { Server = lines[1].Trim(), Name = name.Length > 0 ? name : "Shared playlist", Keys = keys };
        }

        /// <summary>The profile rewritten in AutoEq's form, without comments or disabled filters, to keep the code small.</summary>
        public static string EqText(EqProfile p)
        {
            var sb = new StringBuilder();
            sb.Append(EqTag).Append('\n').Append(OneLine(p.Name)).Append('\n');
            sb.Append(string.Format(CultureInfo.InvariantCulture, "Preamp: {0:0.0} dB", p.PreampDb));
            for (int i = 0; i < p.Filters.Count; i++)
            {
                var f = p.Filters[i];
                string type = f.Type == EqProfile.Kind.Peak ? "PK" : f.Type == EqProfile.Kind.LowShelf ? "LSC" : "HSC";
                sb.Append(string.Format(CultureInfo.InvariantCulture, "\nFilter {0}: ON {1} Fc {2} Hz Gain {3:0.0} dB Q {4:0.00}",
                    i + 1, type, Number(f.Freq), f.GainDb, f.Q));
            }
            return sb.ToString();
        }

        /// <summary>The name and the AutoEq text of a shared profile; false when <paramref name="text"/> is not one.</summary>
        public static bool ParseEq(string text, out string name, out string profileText)
        {
            name = profileText = null;
            var lines = (text ?? "").Trim().Replace("\r", "").Split(new[] { '\n' }, 3);
            if (lines.Length < 3 || lines[0].Trim() != EqTag) return false;
            name = lines[1].Trim();
            if (name.Length == 0) name = "Shared EQ";
            profileText = lines[2];
            return EqProfile.Parse(name, profileText) != null;
        }

        /// <summary>
        /// The QR code for <paramref name="text"/>, or null when it does not fit in the largest one (about
        /// 2,900 bytes). Low error correction leaves the most room; a code shown on a screen needs little.
        /// </summary>
        public static BitMatrix Qr(string text)
        {
            try
            {
                var hints = new Dictionary<EncodeHintType, object>
                {
                    { EncodeHintType.ERROR_CORRECTION, ErrorCorrectionLevel.L },
                    { EncodeHintType.CHARACTER_SET, "UTF-8" },
                    { EncodeHintType.MARGIN, 2 }
                };
                return new QRCodeWriter().encode(text, BarcodeFormat.QR_CODE, 0, 0, hints);
            }
            catch (WriterException) { return null; }
            catch (ArgumentException) { return null; }
        }

        private static string OneLine(string s) => (s ?? "").Replace('\n', ' ').Replace('\r', ' ').Trim();

        private static string Number(double v) =>
            v == Math.Floor(v) ? ((long)v).ToString(CultureInfo.InvariantCulture) : v.ToString("0.0", CultureInfo.InvariantCulture);
    }
}
