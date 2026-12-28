using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LiteNetLib.Utils;

static class DotnetTextVectors
{
    // ASCII representatives match the existing catalog keys.
    private static Rune Fold(Rune value)
    {
        if (value.IsAscii)
            return Rune.ToLowerInvariant(value);
        Rune upper = Rune.ToUpperInvariant(value);
        return upper != value && StringComparer.OrdinalIgnoreCase.Equals(value.ToString(), upper.ToString())
            ? upper : value;
    }

    private static string Fold(string value)
    {
        var folded = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length;) {
            if (Rune.TryGetRuneAt(value, i, out Rune rune)) {
                folded.Append(Fold(rune).ToString());
                i += rune.Utf16SequenceLength;
            } else {
                folded.Append(value[i++]);
            }
        }
        return folded.ToString();
    }

    // JSON cannot round-trip isolated UTF-16 surrogates as JSON strings.
    private static string HexUnits(string value) => string.Concat(value.Select(c => ((int)c).ToString("X4")));

    private static object NetPacket(string value, int maxLength = 0)
    {
        var writer = new NetDataWriter();
        string? error = null;
        try { writer.Put(value, maxLength); }
        catch (EncoderFallbackException exception) { error = exception.GetType().Name; }
        return new { Error = error, Bytes = Convert.ToHexString(writer.AsReadOnlySpan()) };
    }

    private static object SerializedSlice(string value)
    {
        var payload = new { Text = value };
        string redis = JsonSerializer.Serialize(payload);
        byte[] http = JsonSerializer.SerializeToUtf8Bytes(payload, new JsonSerializerOptions { PropertyNamingPolicy = null });
        string decoded = JsonSerializer.Deserialize<JsonElement>(http).GetProperty("Text").GetString()!;
        return new { Units = HexUnits(value), NetPacket = NetPacket(value), Redis = redis,
            Http = Convert.ToHexString(http), Decoded = HexUnits(decoded) };
    }

    private static object[] Slices()
    {
        const string mixed = "A🌿B";
        var cases = new (string Input, int Max, int Start, int Length)[] {
            ("", 0, 0, 0),
            ("", 200, 1, 0),
            ("漢字abc", 3, 1, 2),
            ("漢字abc", 5, 5, 0),
            ("漢字abc", 99, 4, 2),
            (mixed, 0, 1, 0),
            (mixed, 1, 0, 2),
            (mixed, 2, 2, 1),
            (mixed, 3, 1, 2),
            (mixed, 4, 3, 1),
            (mixed, 9, 2, 2),
            ("\ud800X\udc00", 99, 0, 3),
            ("\ud800\ud800\udc00\udc00", int.MaxValue, 1, 2),
            (mixed, 99, 3, int.MaxValue),
            (new string('x', 199) + "🌿!", 200, 199, 1),
            (new string('x', 198) + "🌿!", 200, 198, 2)
        };
        return cases.Select(c => {
            string? substring = null;
            string? error = null;
            try { substring = c.Input.Substring(c.Start, c.Length); }
            catch (ArgumentOutOfRangeException exception) { error = exception.GetType().Name; }
            return (object)new {
                Input = HexUnits(c.Input), c.Max, c.Start, c.Length, Error = error,
                Prefix = SerializedSlice(c.Input[..Math.Min(c.Max, c.Input.Length)]),
                Substring = substring is null ? null : SerializedSlice(substring),
                CappedNetPacket = NetPacket(c.Input, c.Max)
            };
        }).ToArray();
    }

    internal static object Cases()
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        int[] whitespace = Enumerable.Range(0, 0x10000).Where(c => char.IsWhiteSpace((char)c)).ToArray();
        var input = new[] {
            "", "\0", "A\0B", "a\0b", "a", "A", "aa", "aA", "[", "\x0060", "\u007f",
            "i", "I", "\u0130", "\u0131", "\u00df", "\u1e9e", "SS", "Straße", "STRASSE",
            "\u03c3", "\u03c2", "\u03a3", "\u212a", "K", "\u017f", "s",
            "\uff41", "\uff21", "\u00b5", "\u03bc", "\u039c", "\u00e9", "e\u0301",
            "\ud800", "\ud801", "\udbff", "\udc00", "\udfff", "\ufffd", "\ue000", "\uffff",
            "\U00010000", "\U00010400", "\U00010428", "\U000104b0", "\U000104d8", "\U0010ffff",
            "\ud801\ud801\udc28", "\ud801\ud801\udc00", "a\ud800B", "A\ud800b", "a\U00010400", "A\U00010428",
            "\u01c4", "\u01c5", "\u01c6", "\u13a0", "\uab70", "\u10d0", "\u1c90"
        };
        var trimInputs = whitespace.SelectMany(c => new[] { ((char)c).ToString(), $"{(char)c}x{(char)c}" })
            .Concat(new[] {
                "", "\0", "\u180e", "\u200b", "\ufeff", "\u001c", "\u001f", "\u0084",
                "\t　\ud800\n", "  🌿\u00a0", " \0 ", " x ", " x\t　y  ", "x ", "\u3000x", "\u202f\u205f"
            });
        string Order(string value, Func<string, string, int> compare) =>
            string.Concat(input.Select(other => (char)('1' + Math.Sign(compare(value, other)))));
        string Equality(string value) => string.Concat(input.Select(other => {
            bool equal = comparer.Equals(value, other);
            if (equal && comparer.GetHashCode(value) != comparer.GetHashCode(other))
                throw new InvalidOperationException("OrdinalIgnoreCase hashes disagree for equal strings.");
            return equal ? '1' : '0';
        }));

        using var scalarFolds = new MemoryStream();
        using var units = new BinaryWriter(scalarFolds);
        for (int point = 0; point <= 0x10ffff; ++point) {
            int mapped = Rune.TryCreate(point, out Rune rune) ? Fold(rune).Value : point;
            units.Write(mapped);
        }
        return new {
            Whitespace = whitespace,
            NullIsBlank = string.IsNullOrWhiteSpace(null),
            FoldDigest = Convert.ToHexString(SHA256.HashData(scalarFolds.ToArray())),
            Comparisons = input.Select(value => new {
                Input = HexUnits(value), Fold = HexUnits(Fold(value)),
                Ordinal = Order(value, string.CompareOrdinal), IgnoreCase = Order(value, comparer.Compare),
                Equals = Equality(value)
            }),
            Trims = trimInputs.Select(value => new {
                Input = HexUnits(value), value.Length, Blank = string.IsNullOrWhiteSpace(value),
                Trim = HexUnits(value.Trim()), Start = HexUnits(value.TrimStart()), End = HexUnits(value.TrimEnd())
            }),
            InvalidUtf8 = new[] { "80", "C0AF", "E08080", "F0808090", "E282", "F4908080", "E228A1", "41FF" },
            Slices = Slices()
        };
    }
}
