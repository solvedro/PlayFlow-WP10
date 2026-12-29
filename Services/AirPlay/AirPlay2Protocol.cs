using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace PlxFlow.Services.AirPlay
{
    /// <summary>
    /// The pieces of AirPlay 2 that are plain computation, kept free of WinRT: transient pairing
    /// (SRP-6a with the fixed PIN 3939), HKDF key derivation, HAP TLV8 and binary property lists.
    /// </summary>
    public static class AirPlay2Protocol
    {
        // ------------------------------------------------------------ Transient pairing (SRP-6a)

        // RFC 5054 3072-bit group, generator 5, SHA-512, user "Pair-Setup", password "3939".
        private const string Prime3072 =
            "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74020BBEA63B139B22514A08798E3404DD" +
            "EF9519B3CD3A431B302B0A6DF25F14374FE1356D6D51C245E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7ED" +
            "EE386BFB5A899FA5AE9F24117C4B1FE649286651ECE45B3DC2007CB8A163BF0598DA48361C55D39A69163FA8FD24CF5F" +
            "83655D23DCA3AD961C62F356208552BB9ED529077096966D670C354E4ABC9804F1746C08CA18217C32905E462E36CE3B" +
            "E39E772C180E86039B2783A2EC07A28FB5C55DF06F4C52C9DE2BCBF6955817183995497CEA956AE515D2261898FA0510" +
            "15728E5A8AAAC42DAD33170D04507A33A85521ABDF1CBA64ECFB850458DBEF0A8AEA71575D060C7DB3970F85A6E1E4C7" +
            "ABF5AE8CDB0933D71E8C94E04A25619DCEE3D2261AD2EE6BF12FFA06D98A0864D87602733EC86A64521F2B18177B200C" +
            "BBE117577A615D6C770988C0BAD946E208E24FA074E5AB3143DB5BFCE0FD108E4B82D120A93AD2CAFFFFFFFFFFFFFFFF";

        public const string TransientPin = "3939";

        /// <summary>
        /// The client half of a transient pair-setup: from the receiver's salt and public key, the
        /// public key and proof to send back, and the shared session key both ends then derive from.
        /// <paramref name="privateKey"/> is random per pairing (fixed only in tests).
        /// </summary>
        public static void SrpClient(byte[] salt, byte[] serverPublic, byte[] privateKey,
                                     out byte[] clientPublic, out byte[] proof, out byte[] sessionKey)
        {
            var n = FromHex(Prime3072);
            var g = new BigInteger(5);
            var a = FromBytes(privateKey);
            var b = FromBytes(serverPublic);
            if (b % n == 0) throw new InvalidOperationException("the receiver sent an invalid pairing key");

            // The values are hashed as their shortest big-endian form, as the pairing peers do.
            var k = HashInt(ToBytes(n), Pad(g, n));
            var A = BigInteger.ModPow(g, a, n);
            var u = HashInt(Pad(A, n), Pad(b, n));
            var x = HashInt(salt, Sha512(Encoding.UTF8.GetBytes("Pair-Setup:" + TransientPin)));
            var v = BigInteger.ModPow(g, x, n);
            var baseValue = Mod(b - k * v, n);
            var s = BigInteger.ModPow(baseValue, a + u * x, n);
            sessionKey = Sha512(ToBytes(s));
            var hn = HashInt(ToBytes(n));
            var hg = HashInt(ToBytes(g));
            var hi = HashInt(Encoding.UTF8.GetBytes("Pair-Setup"));
            proof = Sha512(ToBytes(hn ^ hg), ToBytes(hi), salt, ToBytes(A), ToBytes(b), sessionKey);
            clientPublic = ToBytes(A);
        }

        private static BigInteger Mod(BigInteger value, BigInteger n)
        {
            var r = value % n;
            return r.Sign < 0 ? r + n : r;
        }

        private static BigInteger FromHex(string hex)
        {
            var bytes = new byte[hex.Length / 2];
            for (int i = 0; i < bytes.Length; i++) bytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            return FromBytes(bytes);
        }

        /// <summary>Big-endian unsigned bytes to a number.</summary>
        public static BigInteger FromBytes(byte[] bigEndian)
        {
            var little = new byte[bigEndian.Length + 1];
            for (int i = 0; i < bigEndian.Length; i++) little[i] = bigEndian[bigEndian.Length - 1 - i];
            return new BigInteger(little);
        }

        /// <summary>A non-negative number as its shortest big-endian bytes.</summary>
        public static byte[] ToBytes(BigInteger value)
        {
            var little = value.ToByteArray();
            int length = little.Length;
            while (length > 1 && little[length - 1] == 0) length--;
            var big = new byte[length];
            for (int i = 0; i < length; i++) big[i] = little[length - 1 - i];
            return big;
        }

        private static byte[] Pad(BigInteger value, BigInteger n)
        {
            var bytes = ToBytes(value);
            int size = ToBytes(n).Length;
            if (bytes.Length >= size) return bytes;
            var padded = new byte[size];
            Buffer.BlockCopy(bytes, 0, padded, size - bytes.Length, bytes.Length);
            return padded;
        }

        private static byte[] Sha512(params byte[][] parts)
        {
            using (var sha = SHA512.Create())
            {
                var all = parts.SelectMany(p => p).ToArray();
                return sha.ComputeHash(all);
            }
        }

        private static BigInteger HashInt(params byte[][] parts) => FromBytes(Sha512(parts));

        // ------------------------------------------------------------ HKDF-SHA512

        public static byte[] Hkdf(byte[] secret, string salt, string info, int length = 32)
        {
            byte[] prk;
            using (var extract = new HMACSHA512(Encoding.UTF8.GetBytes(salt))) prk = extract.ComputeHash(secret);
            var output = new byte[length];
            var previous = new byte[0];
            using (var expand = new HMACSHA512(prk))
            {
                for (int done = 0, block = 1; done < length; block++)
                {
                    var input = previous.Concat(Encoding.UTF8.GetBytes(info)).Concat(new[] { (byte)block }).ToArray();
                    previous = expand.ComputeHash(input);
                    int n = Math.Min(previous.Length, length - done);
                    Buffer.BlockCopy(previous, 0, output, done, n);
                    done += n;
                }
            }
            return output;
        }

        // ------------------------------------------------------------ TLV8

        /// <summary>Tag, value, tag, value, ...: each tag a byte, each value a byte array.</summary>
        public static byte[] Tlv(params object[] tagsAndValues)
        {
            var output = new List<byte>();
            for (int k = 0; k + 1 < tagsAndValues.Length; k += 2)
            {
                byte tag = Convert.ToByte(tagsAndValues[k]);
                var value = (byte[])tagsAndValues[k + 1];
                int at = 0;
                do
                {
                    int n = Math.Min(255, value.Length - at);
                    output.Add(tag);
                    output.Add((byte)n);
                    for (int i = 0; i < n; i++) output.Add(value[at + i]);
                    at += n;
                } while (at < value.Length);
            }
            return output.ToArray();
        }

        /// <summary>Tags to values; a value longer than 255 bytes arrives in pieces and is joined again.</summary>
        public static Dictionary<byte, byte[]> ReadTlv(byte[] data)
        {
            var values = new Dictionary<byte, List<byte>>();
            for (int at = 0; at + 2 <= data.Length;)
            {
                byte tag = data[at];
                int n = data[at + 1];
                if (at + 2 + n > data.Length) break;
                if (!values.TryGetValue(tag, out var list)) values[tag] = list = new List<byte>();
                for (int i = 0; i < n; i++) list.Add(data[at + 2 + i]);
                at += 2 + n;
            }
            return values.ToDictionary(p => p.Key, p => p.Value.ToArray());
        }

        // ------------------------------------------------------------ Binary property lists

        /// <summary>
        /// Writes a binary plist from dictionaries (string keys), lists, strings, booleans, integers
        /// (int, long, ulong) and byte arrays.
        /// </summary>
        public static byte[] WritePlist(object root)
        {
            var objects = new List<byte[]>();
            int Add(object value)
            {
                int index = objects.Count;
                objects.Add(null);
                objects[index] = Encode(value);
                return index;
            }
            byte[] Encode(object value)
            {
                var o = new List<byte>();
                switch (value)
                {
                    case bool flag:
                        o.Add(flag ? (byte)0x09 : (byte)0x08);
                        break;
                    case int i: return EncodeInt(i);
                    case long l: return EncodeInt(l);
                    case ulong ul: return EncodeInt(unchecked((long)ul));
                    case string text:
                        bool ascii = text.All(c => c < 128);
                        var bytes = ascii ? Encoding.ASCII.GetBytes(text) : Encoding.BigEndianUnicode.GetBytes(text);
                        o.AddRange(Marker(ascii ? 0x50 : 0x60, text.Length));
                        o.AddRange(bytes);
                        break;
                    case byte[] data:
                        o.AddRange(Marker(0x40, data.Length));
                        o.AddRange(data);
                        break;
                    case IDictionary<string, object> dict:
                    {
                        var keys = dict.Keys.Select(k => Add(k)).ToList();
                        var vals = dict.Values.Select(v => Add(v)).ToList();
                        o.AddRange(Marker(0xD0, dict.Count));
                        foreach (int r in keys.Concat(vals)) { o.Add((byte)(r >> 8)); o.Add((byte)r); }
                        break;
                    }
                    case System.Collections.IEnumerable list:
                    {
                        var refs = list.Cast<object>().Select(v => Add(v)).ToList();
                        o.AddRange(Marker(0xA0, refs.Count));
                        foreach (int r in refs) { o.Add((byte)(r >> 8)); o.Add((byte)r); }
                        break;
                    }
                    default:
                        throw new ArgumentException("cannot write " + value?.GetType().Name + " to a plist");
                }
                return o.ToArray();
            }
            Add(root);

            // Object references are two bytes, offsets four.
            var output = new List<byte>(Encoding.ASCII.GetBytes("bplist00"));
            var offsets = new List<int>();
            foreach (var item in objects) { offsets.Add(output.Count); output.AddRange(item); }
            int tableAt = output.Count;
            foreach (int off in offsets) output.AddRange(BigEndian(off, 4));
            output.AddRange(new byte[6]);
            output.Add(4);                              // offset size
            output.Add(2);                              // reference size
            output.AddRange(BigEndian(objects.Count, 8));
            output.AddRange(BigEndian(0, 8));            // root object
            output.AddRange(BigEndian(tableAt, 8));
            return output.ToArray();
        }

        private static byte[] EncodeInt(long value)
        {
            if (value >= 0 && value < 256) return new byte[] { 0x10, (byte)value };
            if (value >= 0 && value < 65536) return new byte[] { 0x11, (byte)(value >> 8), (byte)value };
            if (value >= 0 && value <= uint.MaxValue) return new[] { (byte)0x12 }.Concat(BigEndian(value, 4)).ToArray();
            return new[] { (byte)0x13 }.Concat(BigEndian(value, 8)).ToArray();
        }

        private static byte[] Marker(int type, int count)
        {
            if (count < 15) return new[] { (byte)(type | count) };
            return new[] { (byte)(type | 0x0F) }.Concat(EncodeInt(count)).ToArray();
        }

        private static byte[] BigEndian(long value, int size)
        {
            var bytes = new byte[size];
            for (int i = 0; i < size; i++) bytes[size - 1 - i] = (byte)(value >> (8 * i));
            return bytes;
        }

        /// <summary>
        /// Reads a binary plist into dictionaries (string keys), lists, strings, booleans, longs,
        /// doubles and byte arrays.
        /// </summary>
        public static object ReadPlist(byte[] data)
        {
            if (data.Length < 40 || Encoding.ASCII.GetString(data, 0, 6) != "bplist")
                throw new InvalidDataException("not a binary plist");
            int t = data.Length - 32;
            int offsetSize = data[t + 6], refSize = data[t + 7];
            long count = ReadBig(data, t + 8, 8), root = ReadBig(data, t + 16, 8), table = ReadBig(data, t + 24, 8);
            long Offset(long index) => ReadBig(data, (int)(table + index * offsetSize), offsetSize);

            object Read(long index, int depth)
            {
                if (depth > 32 || index >= count) throw new InvalidDataException("bad plist");
                int at = (int)Offset(index);
                int marker = data[at];
                int type = marker >> 4, info = marker & 0x0F;
                int Length(out int start)
                {
                    start = at + 1;
                    if (info != 0x0F) return info;
                    int size = 1 << (data[start] & 0x0F);
                    int n = (int)ReadBig(data, start + 1, size);
                    start += 1 + size;
                    return n;
                }
                switch (type)
                {
                    case 0x0: return info == 0x09 ? true : info == 0x08 ? (object)false : null;
                    case 0x1:
                    {
                        int size = 1 << info;
                        long v = ReadBig(data, at + 1, size);
                        if (size == 8) return v;                       // stored as two's complement
                        return v;
                    }
                    case 0x2:
                    {
                        int size = 1 << info;
                        var bytes = data.Skip(at + 1).Take(size).Reverse().ToArray();
                        return size == 4 ? BitConverter.ToSingle(bytes, 0) : BitConverter.ToDouble(bytes, 0);
                    }
                    case 0x4: { int n = Length(out int s); return data.Skip(s).Take(n).ToArray(); }
                    case 0x5: { int n = Length(out int s); return Encoding.ASCII.GetString(data, s, n); }
                    case 0x6: { int n = Length(out int s); return Encoding.BigEndianUnicode.GetString(data, s, n * 2); }
                    case 0xA:
                    {
                        int n = Length(out int s);
                        var list = new List<object>();
                        for (int i = 0; i < n; i++) list.Add(Read(ReadBig(data, s + i * refSize, refSize), depth + 1));
                        return list;
                    }
                    case 0xD:
                    {
                        int n = Length(out int s);
                        var dict = new Dictionary<string, object>();
                        for (int i = 0; i < n; i++)
                        {
                            var key = Read(ReadBig(data, s + i * refSize, refSize), depth + 1) as string ?? "";
                            dict[key] = Read(ReadBig(data, s + (n + i) * refSize, refSize), depth + 1);
                        }
                        return dict;
                    }
                    default: return null;                          // dates, UIDs, sets: not used here
                }
            }
            return Read(root, 0);
        }

        private static long ReadBig(byte[] data, int at, int size)
        {
            long v = 0;
            for (int i = 0; i < size; i++) v = (v << 8) | data[at + i];
            return v;
        }
    }
}
