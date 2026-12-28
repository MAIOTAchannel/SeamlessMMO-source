using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

// Shared verbatim by the Editor and the standalone reference producer.
public static class ZoneWorldExporterFormat
{
    public static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    public static string Digest(byte[] bytes)
    {
        using (var hash = SHA256.Create())
            return BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
    }

    public const string AdminCatalogFile = "admin-catalog.json";

    public static byte[] AdminCatalog(IEnumerable<(string EnemyId, string AssetId)> definitions,
                                     IEnumerable<(string ZoneName, string ClientScene, string ServerScene)> scenes)
    {
        // Lookup uses the first matching serialized entry. Keep duplicates and their original order.
        return Utf8.GetBytes(Json(new {
            version = 1,
            enemies = definitions.Select(v => new { enemyId = v.EnemyId, assetId = v.AssetId }).ToArray(),
            scenes = scenes.Select(v => new { zoneName = v.ZoneName, clientScene = v.ClientScene,
                                              serverScene = v.ServerScene }).ToArray()
        }));
    }

    public static string StableId(string guid, ulong local, string path)
        => guid + "/" + local.ToString(CultureInfo.InvariantCulture) + "/" + path;

    public static object ReferenceField(string stableId, bool unresolved, bool requiredByGameplay,
                                        string field, Action<string> warn)
    {
        if(unresolved)
        {
            string message="Unresolved reference: "+field;
            if(requiredByGameplay) throw new InvalidDataException(message);
            warn(message+" (not used by server gameplay)");
            return null;
        }
        return stableId==null ? null : new {reference=stableId};
    }

    public static string Json(object value)
    {
        if (value == null) return "null";
        if (value is string s)
        {
            var b = new StringBuilder("\"");
            foreach (char c in s)
                if (c == '"' || c == '\\') b.Append('\\').Append(c);
                else if (c < 32) b.Append("\\u").Append(((int)c).ToString("x4"));
                else b.Append(c);
            return b.Append('"').ToString();
        }
        if (value is bool flag) return flag ? "true" : "false";
        if (value is float f)
        {
            if (float.IsNaN(f) || float.IsInfinity(f)) throw new InvalidDataException("Nonfinite float");
            return f.ToString("R", CultureInfo.InvariantCulture);
        }
        if (value is double d)
        {
            if (double.IsNaN(d) || double.IsInfinity(d)) throw new InvalidDataException("Nonfinite double");
            return d.ToString("R", CultureInfo.InvariantCulture);
        }
        if (value is IDictionary dict)
            return "{" + string.Join(",", dict.Keys.Cast<string>().OrderBy(k => k, StringComparer.Ordinal)
                .Select(k => Json(k) + ":" + Json(dict[k]))) + "}";
        if (value is IEnumerable items) return "[" + string.Join(",", items.Cast<object>().Select(Json)) + "]";
        if (value is IFormattable n) return n.ToString(null, CultureInfo.InvariantCulture);
        return "{" + string.Join(",", value.GetType().GetProperties().OrderBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => Json(p.Name) + ":" + Json(p.GetValue(value)))) + "}";
    }

    public sealed class Geometry
    {
        private readonly List<(uint kind, uint count, uint stride, byte[] bytes)> chunks =
            new List<(uint, uint, uint, byte[])>();
        public int Count => chunks.Count;
        public long PayloadSize(int index) => chunks[index].bytes.LongLength;
        public int Add(uint kind, int count, uint stride, Action<BinaryWriter> write)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                write(writer);
                if (count < 0 || stream.Length != (long)count * stride) throw new InvalidDataException("Chunk size");
                chunks.Add((kind, (uint)count, stride, stream.ToArray()));
                return chunks.Count - 1;
            }
        }
        public byte[] Bytes()
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(Encoding.ASCII.GetBytes("SZWD"));
                writer.Write((ushort)1);
                writer.Write((ushort)0);
                writer.Write(Count);
                long offset = 12L + 28L * Count;
                foreach (var c in chunks)
                {
                    writer.Write(c.kind);
                    writer.Write(offset);
                    writer.Write(c.bytes.LongLength);
                    writer.Write(c.count);
                    writer.Write(c.stride);
                    offset = checked(offset + c.bytes.LongLength);
                }
                foreach (var c in chunks) writer.Write(c.bytes);
                return stream.ToArray();
            }
        }
    }
}
