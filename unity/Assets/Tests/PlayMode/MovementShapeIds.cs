using System;
using System.Collections.Generic;
using System.Text;

internal static class MovementShapeIds
{
    private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

    internal static Dictionary<string, ulong> Pack(IEnumerable<string> keys)
    {
        var entries = new List<KeyValuePair<string, byte[]>>();
        foreach (string key in keys)
        {
            if (string.IsNullOrEmpty(key))
                throw new ArgumentException("Empty pack shape ID");
            entries.Add(new KeyValuePair<string, byte[]>(key, Utf8.GetBytes(key)));
        }
        entries.Sort((a, b) =>
                     {
                         int common = Math.Min(a.Value.Length, b.Value.Length);
                         for (int i = 0; i < common; i++)
                         {
                             int diff = a.Value[i] - b.Value[i];
                             if (diff != 0)
                                 return diff;
                         }
                         return a.Value.Length.CompareTo(b.Value.Length);
                     });
        var table = new Dictionary<string, ulong>(StringComparer.Ordinal);
        foreach (var entry in entries)
            table.Add(entry.Key, (ulong)table.Count + 1);
        return table;
    }

    internal static ulong Runtime(string key)
    {
        if (string.IsNullOrEmpty(key))
            throw new ArgumentException("Empty runtime shape key");
        ulong hash = 14695981039346656037UL;
        foreach (byte value in Utf8.GetBytes(key))
            hash = unchecked((hash ^ value) * 1099511628211UL);
        return hash | (1UL << 63);
    }
}
