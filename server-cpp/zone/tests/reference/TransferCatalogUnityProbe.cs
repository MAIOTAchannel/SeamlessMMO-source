#if UNITY_EDITOR
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

// Execute in an isolated Editor project that contains the original ZoneServer assembly.
// Each output row is the original input bytes, acceptance, and cooldown of skill "a" (-1 if absent).
public static class TransferCatalogUnityProbe
{
    public static void Run() => Capture(false);
    public static void RunScalarCases() => Capture(true);

    public static void RunExactScalarCases() => Capture(true, true);

    private static void Capture(bool scalarCases, bool exactEntries = false)
    {
        var type = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("Seamless.ZoneProgress.ZoneTransferSkillCatalogFile")).First(t => t != null);
        var load = type.GetMethod("TryLoad", BindingFlags.Static | BindingFlags.NonPublic);
        string output = Environment.GetEnvironmentVariable("ZONE_CATALOG_VECTOR_OUTPUT") ??
            Path.Combine(Path.GetTempPath(), "zone-transfer-catalog-unity.tsv");
        string file = Path.GetTempFileName();
        try
        {
            using var writer = new StreamWriter(output, false, new UTF8Encoding(false));
            void Raw(string name, byte[] bytes, string lookup = "a")
            {
                File.WriteAllBytes(file, bytes);
                object[] args = { file, null };
                bool ok = (bool)load.Invoke(null, args);
                long cooldown = -1;
                if (ok)
                {
                    if (exactEntries)
                    {
                        var entries = (System.Collections.IEnumerable)args[1].GetType().GetProperty("Entries").GetValue(args[1]);
                        var entry = entries.Cast<object>().Single();
                        lookup = (string)entry.GetType().GetProperty("SkillId").GetValue(entry);
                    }
                    object[] find = { lookup, 0L };
                    if ((bool)args[1].GetType().GetMethod("TryGetMaximumCooldownMilliseconds").Invoke(args[1], find)) cooldown = (long)find[1];
                }
                if (scalarCases) writer.Write(Convert.ToBase64String(Encoding.UTF8.GetBytes(lookup)) + "\t");
                writer.WriteLine($"{name}\t{Convert.ToBase64String(bytes)}\t{(ok?1:0)}\t{cooldown}");
            }
            void Probe(string name,string input,Encoding encoding) => Raw(name,encoding.GetPreamble().Concat(encoding.GetBytes(input)).ToArray());
            var utf8 = new UTF8Encoding(false);
            if (exactEntries)
            {
                foreach (var value in new[] { "7", "7.0", "7.5", "-0.125", "1.23456789012345", "1e-10", "1e20", "-0.0", "9223372036854775808", "false" })
                    Raw("id_" + value, utf8.GetBytes("{\"skills\":[{\"id\":" + value + ",\"cooldownSeconds\":1}]}"));
                foreach (var value in new[] { "1e2", "1e-2", "2.5E+2", ".5", "2.", "-.5", "+-2", "--1", "2.5.5", "0.0001x", "Infinity", "0x10", "1e-999" })
                    Raw("cooldown_" + value, utf8.GetBytes("{\"skills\":[{\"id\":\"a\",\"cooldownSeconds\":\"" + value + "\"}]}"));
                return;
            }
            if (scalarCases)
            {
                foreach (var row in new[] {
                    ("integerId","7","7"), ("decimalId","7.5","7.5"), ("boolId","true","true"),
                    ("nullId","null","null"), ("objectId","{}","{}"), ("arrayId","[]","[]")
                })
                    Raw(row.Item1, utf8.GetBytes("{\"skills\":[{\"id\":" + row.Item2 + ",\"cooldownSeconds\":1}]}"), row.Item3);
                foreach (var row in new[] {
                    ("nonnumeric","\"abc\""), ("emptyText","\"\""), ("spaces","\" 2 \""),
                    ("leadingPlus","\"+2\""), ("suffix","\"2x\""), ("overflow","\"1e999\""),
                    ("nan","\"NaN\""), ("object","{}"), ("array","[]")
                })
                    Raw(row.Item1, utf8.GetBytes("{\"skills\":[{\"id\":\"a\",\"cooldownSeconds\":" + row.Item2 + "}]}"));
                return;
            }
            const string valid = "{\"skills\":[{\"id\":\"a\",\"cooldownSeconds\":0.0011}]}";
            Raw("invalidUtf8InId", utf8.GetBytes(valid.Replace("\"a\"", "\"Z\"")).Select(b => b == 90 ? (byte)255 : b).ToArray());
            Probe("valid", valid, utf8);
            Probe("utf8bom", valid, new UTF8Encoding(true));
            Probe("utf16le", valid, Encoding.Unicode);
            Probe("utf16be", valid, Encoding.BigEndianUnicode);
            Probe("utf32le", valid, new UTF32Encoding(false, true));
            Probe("utf32be", valid, new UTF32Encoding(true, true));
            foreach (var row in new[]{
                ("empty","{}"), ("emptyArray","{\"skills\":[]}"), ("case","{\"Skills\":[]}"),
                ("nullArray","{\"skills\":null}"), ("nullEntry","{\"skills\":[null]}"),
                ("missingCooldown","{\"skills\":[{\"id\":\"a\"}]}"),
                ("stringCooldown","{\"skills\":[{\"id\":\"a\",\"cooldownSeconds\":\"2.5\"}]}"),
                ("boolCooldown","{\"skills\":[{\"id\":\"a\",\"cooldownSeconds\":true}]}"),
                ("nullCooldown","{\"skills\":[{\"id\":\"a\",\"cooldownSeconds\":null}]}"),
                ("numberId","{\"skills\":[{\"id\":7}]}"),
                ("duplicateField","{\"skills\":[{\"id\":\"a\",\"cooldownSeconds\":2,\"cooldownSeconds\":3}]}"),
                ("repeatedId","{\"skills\":[{\"id\":\"a\"},{\"id\":\"a\"}]}"),
                ("unknownField","{\"skills\":[{\"id\":\"a\",\"other\":true}]}"),
                ("trailingComma","{\"skills\":[{\"id\":\"a\"},]}"),
                ("garbage",valid+" garbage"),("floating","{\"skills\":[{\"id\":\"a\",\"cooldownSeconds\":1e-6}]}"),
                ("space","{\"skills\":[{\"id\":\"　\"}]}"),("boundary","{\"skills\":[{\"id\":\"a\",\"cooldownSeconds\":3600}]}"),
                ("negative","{\"skills\":[{\"id\":\"a\",\"cooldownSeconds\":-1}]}")})
                Probe(row.Item1,row.Item2,utf8);
        }
        finally { File.Delete(file); }
        Console.WriteLine("TransferCatalogUnityProbe wrote " + output);
    }
}
#endif
