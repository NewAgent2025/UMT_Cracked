using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace ConsoleNbtConverter
{
    /// <summary>
    /// NBT writer for the object model NBTReader produces: sbyte/byte, short, int, long, float, double, byte[],
    /// string, List&lt;object&gt;, Dictionary&lt;string, object&gt;, int[] and long[]. Thread safe (no shared state).
    /// </summary>
    public static class NbtWriter
    {
        public static byte TypeOf(object v)
        {
            if (v is sbyte || v is byte || v is bool) return 1;
            if (v is short) return 2;
            if (v is int) return 3;
            if (v is long) return 4;
            if (v is float) return 5;
            if (v is double) return 6;
            if (v is byte[]) return 7;
            if (v is string) return 8;
            if (v is List<object>) return 9;
            if (v is Dictionary<string, object>) return 10;
            if (v is int[]) return 11;
            if (v is long[]) return 12;
            return 0;
        }

        public static byte[] Write(string rootName, Dictionary<string, object> root)
        {
            using (MemoryStream ms = new MemoryStream(4096))
            {
                ms.WriteByte(10);
                WriteString(ms, rootName ?? "");
                WriteCompound(ms, root);
                return ms.ToArray();
            }
        }

        public static void WriteCompound(Stream ms, Dictionary<string, object> d)
        {
            foreach (KeyValuePair<string, object> kv in d)
            {
                byte t = TypeOf(kv.Value);
                if (t == 0) continue;
                ms.WriteByte(t);
                WriteString(ms, kv.Key);
                WritePayload(ms, t, kv.Value);
            }
            ms.WriteByte(0);
        }

        private static void WriteString(Stream ms, string s)
        {
            byte[] b = Encoding.UTF8.GetBytes(s ?? "");
            int length = Math.Min(b.Length, 65535);
            ms.WriteByte((byte)(length >> 8)); ms.WriteByte((byte)length);
            ms.Write(b, 0, length);
        }

        private static void I32(Stream ms, int v)
        {
            ms.WriteByte((byte)(v >> 24)); ms.WriteByte((byte)(v >> 16)); ms.WriteByte((byte)(v >> 8)); ms.WriteByte((byte)v);
        }

        private static void I64(Stream ms, long v)
        {
            I32(ms, (int)(v >> 32)); I32(ms, (int)v);
        }

        private static void WritePayload(Stream ms, byte t, object v)
        {
            switch (t)
            {
                case 1:
                    if (v is bool) ms.WriteByte((bool)v ? (byte)1 : (byte)0);
                    else if (v is byte) ms.WriteByte((byte)v);
                    else ms.WriteByte((byte)(sbyte)v);
                    break;
                case 2: { short s = (short)v; ms.WriteByte((byte)(s >> 8)); ms.WriteByte((byte)s); break; }
                case 3: I32(ms, (int)v); break;
                case 4: I64(ms, (long)v); break;
                case 5: { byte[] b = BitConverter.GetBytes((float)v); if (BitConverter.IsLittleEndian) Array.Reverse(b); ms.Write(b, 0, 4); break; }
                case 6: { byte[] b = BitConverter.GetBytes((double)v); if (BitConverter.IsLittleEndian) Array.Reverse(b); ms.Write(b, 0, 8); break; }
                case 7: { byte[] b = (byte[])v; I32(ms, b.Length); ms.Write(b, 0, b.Length); break; }
                case 8: WriteString(ms, (string)v); break;
                case 9:
                    {
                        List<object> list = (List<object>)v;
                        byte et = 0;
                        foreach (object o in list) { et = TypeOf(o); if (et != 0) break; }
                        int count = 0;
                        foreach (object o in list) if (TypeOf(o) == et && et != 0) count++;
                        ms.WriteByte(et);
                        I32(ms, count);
                        foreach (object o in list) if (TypeOf(o) == et && et != 0) WritePayload(ms, et, o);
                        break;
                    }
                case 10: WriteCompound(ms, (Dictionary<string, object>)v); break;
                case 11: { int[] a = (int[])v; I32(ms, a.Length); byte[] b = new byte[a.Length * 4]; for (int i = 0; i < a.Length; i++) BE.Put32(b, i * 4, (uint)a[i]); ms.Write(b, 0, b.Length); break; }
                case 12: { long[] a = (long[])v; I32(ms, a.Length); byte[] b = new byte[a.Length * 8]; for (int i = 0; i < a.Length; i++) BE.Put64(b, i * 8, a[i]); ms.Write(b, 0, b.Length); break; }
            }
        }

        public static byte[] Gzip(byte[] data)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                using (GZipStream gz = new GZipStream(ms, CompressionLevel.Optimal, true)) gz.Write(data, 0, data.Length);
                return ms.ToArray();
            }
        }

        public static byte[] Gunzip(byte[] data)
        {
            using (GZipStream gz = new GZipStream(new MemoryStream(data), CompressionMode.Decompress))
            using (MemoryStream ms = new MemoryStream())
            {
                gz.CopyTo(ms);
                return ms.ToArray();
            }
        }

        /// <summary>Reads an NBT file that may be gzip compressed (Java level.dat) or plain (console level.dat).</summary>
        public static Dictionary<string, object> ReadFile(byte[] bytes)
        {
            if (bytes.Length > 2 && bytes[0] == 0x1F && bytes[1] == 0x8B) bytes = Gunzip(bytes);
            return new NBTReader(bytes).Parse();
        }
    }

    /// <summary>Typed access to NBT compounds that tolerates missing tags and "wrong" number types.</summary>
    internal static class N
    {
        public static Dictionary<string, object> NewCompound() { return new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase); }

        public static object Get(Dictionary<string, object> d, string key)
        {
            object v;
            return d != null && d.TryGetValue(key, out v) ? v : null;
        }

        public static Dictionary<string, object> Comp(Dictionary<string, object> d, string key) { return Get(d, key) as Dictionary<string, object>; }
        public static List<object> List(Dictionary<string, object> d, string key) { return Get(d, key) as List<object>; }
        public static string Str(Dictionary<string, object> d, string key) { return Get(d, key) as string; }

        public static bool IsNumber(object v)
        {
            return v is sbyte || v is byte || v is short || v is int || v is long || v is float || v is double;
        }

        public static long Long(Dictionary<string, object> d, string key, long def)
        {
            object v = Get(d, key);
            if (!IsNumber(v)) return def;
            try { return Convert.ToInt64(v); } catch (Exception) { return def; }
        }

        public static int Int(Dictionary<string, object> d, string key, int def)
        {
            long v = Long(d, key, def);
            return v > int.MaxValue ? int.MaxValue : v < int.MinValue ? int.MinValue : (int)v;
        }

        public static bool Has(Dictionary<string, object> d, string key) { return d != null && d.ContainsKey(key); }
    }
}
