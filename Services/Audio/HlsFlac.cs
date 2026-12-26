using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace PlxFlow.Services.Audio
{
    /// <summary>
    /// Turns the server's FLAC conversion into a plain .flac stream. The server only converts to FLAC
    /// as HLS: a playlist, an MP4 header and one-second MP4 pieces. Neither the phone's player nor the
    /// exclusive output reads that, but the FLAC frames inside the pieces, put end to end after the
    /// stream description from the header, are an ordinary FLAC file.
    /// </summary>
    public static class HlsFlac
    {
        private sealed class Prepared
        {
            public byte[] Start;                 // "fLaC" and the metadata blocks
            public List<string> Pieces;
        }

        // The player may open the same address more than once; the conversion must be started only once.
        private static readonly Dictionary<string, Task<Prepared>> Known = new Dictionary<string, Task<Prepared>>();

        /// <summary>Answers an HTTP request on <paramref name="output"/> with the track as FLAC.</summary>
        /// <param name="startUrl">The server's start.m3u8 address for the conversion.</param>
        /// <param name="fetch">Gets one address from the server; throws when it is not there.</param>
        public static async Task ServeAsync(string startUrl, Stream output, bool headOnly, Func<string, Task<byte[]>> fetch)
        {
            Task<Prepared> preparing;
            lock (Known)
            {
                if (!Known.TryGetValue(startUrl, out preparing) || preparing.IsFaulted)
                {
                    if (Known.Count > 64) Known.Clear();
                    Known[startUrl] = preparing = PrepareAsync(startUrl, fetch);
                }
            }

            Prepared prepared;
            try { prepared = await preparing; }
            catch
            {
                byte[] failed = Encoding.ASCII.GetBytes("HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                await output.WriteAsync(failed, 0, failed.Length);
                return;
            }

            byte[] head = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: audio/flac\r\nConnection: close\r\n\r\n");
            await output.WriteAsync(head, 0, head.Length);
            if (headOnly) return;
            await output.WriteAsync(prepared.Start, 0, prepared.Start.Length);

            foreach (string piece in prepared.Pieces)
            {
                byte[] data = await FetchPatientlyAsync(piece, fetch);
                foreach (var box in Boxes(data, 0, data.Length))
                    if (box.Kind == "mdat") await output.WriteAsync(data, box.Start, box.End - box.Start);
            }
        }

        private static async Task<Prepared> PrepareAsync(string startUrl, Func<string, Task<byte[]>> fetch)
        {
            var start = new Uri(startUrl);
            string token = start.Query.TrimStart('?').Split('&').FirstOrDefault(p => p.StartsWith("X-Plex-Token=", StringComparison.Ordinal)) ?? "";
            Func<Uri, string, string> under = (parent, relative) =>
            {
                string address = new Uri(parent, relative).AbsoluteUri;
                return token.Length == 0 || address.Contains("X-Plex-Token=") ? address : address + (address.Contains("?") ? "&" : "?") + token;
            };

            // The first playlist only points at the real one.
            string master = Text(await fetch(startUrl));
            string playlistUrl = under(start, Lines(master).First(l => !l.StartsWith("#", StringComparison.Ordinal)));
            string playlist = Text(await FetchPatientlyAsync(playlistUrl, fetch));
            var playlistUri = new Uri(playlistUrl);

            const string map = "#EXT-X-MAP:URI=\"";
            int at = playlist.IndexOf(map, StringComparison.Ordinal);
            if (at < 0) throw new InvalidDataException("The playlist names no header");
            string headerName = playlist.Substring(at + map.Length, playlist.IndexOf('"', at + map.Length) - at - map.Length);
            byte[] header = await FetchPatientlyAsync(under(playlistUri, headerName), fetch);

            return new Prepared
            {
                Start = FlacStart(header),
                Pieces = Lines(playlist).Where(l => !l.StartsWith("#", StringComparison.Ordinal)).Select(l => under(playlistUri, l)).ToList()
            };
        }

        /// <summary>The server lists every piece at once but writes them as it converts; one asked for too early is not there yet.</summary>
        private static async Task<byte[]> FetchPatientlyAsync(string url, Func<string, Task<byte[]>> fetch)
        {
            for (int attempt = 0; ; attempt++)
            {
                try { return await fetch(url); }
                catch when (attempt < 40) { await Task.Delay(250); }
            }
        }

        /// <summary>"fLaC" and the metadata blocks, taken from the MP4 header's FLAC description (the dfLa box).</summary>
        public static byte[] FlacStart(byte[] header)
        {
            var mark = new byte[] { (byte)'d', (byte)'f', (byte)'L', (byte)'a' };
            for (int i = 4; i + 8 <= header.Length; i++)
            {
                if (header[i] != mark[0] || header[i + 1] != mark[1] || header[i + 2] != mark[2] || header[i + 3] != mark[3]) continue;
                int size = (header[i - 4] << 24) | (header[i - 3] << 16) | (header[i - 2] << 8) | header[i - 1];
                int blocks = i + 8;                         // past the box's version and flags
                int end = i - 4 + size;
                if (size < 12 + 38 || end > header.Length) continue;
                var start = new byte[4 + end - blocks];
                start[0] = (byte)'f'; start[1] = (byte)'L'; start[2] = (byte)'a'; start[3] = (byte)'C';
                Buffer.BlockCopy(header, blocks, start, 4, end - blocks);
                return start;
            }
            throw new InvalidDataException("The header describes no FLAC stream");
        }

        public struct Box { public string Kind; public int Start, End; }

        /// <summary>The MP4 boxes lying side by side in [from, to); Start and End bound each one's contents.</summary>
        public static IEnumerable<Box> Boxes(byte[] data, int from, int to)
        {
            while (from + 8 <= to)
            {
                long size = ((long)data[from] << 24) | ((long)data[from + 1] << 16) | ((long)data[from + 2] << 8) | data[from + 3];
                int headLength = 8;
                if (size == 1 && from + 16 <= to)
                {
                    size = 0;
                    for (int i = 8; i < 16; i++) size = (size << 8) | data[from + i];
                    headLength = 16;
                }
                else if (size == 0) size = to - from;
                if (size < headLength || from + size > to) yield break;
                yield return new Box { Kind = Encoding.ASCII.GetString(data, from + 4, 4), Start = from + headLength, End = (int)(from + size) };
                from += (int)size;
            }
        }

        private static string Text(byte[] bytes) => Encoding.UTF8.GetString(bytes, 0, bytes.Length);

        private static IEnumerable<string> Lines(string text) =>
            text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0);
    }
}
