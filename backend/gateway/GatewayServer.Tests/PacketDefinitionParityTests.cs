using System.Text.RegularExpressions;

/// <summary>
/// Unity 側と <c>backend/gateway/GatewayServer</c> 側で二重定義されているパケット型が、
/// 一字一句ではなく **ワイヤ形式として** 一致し続けていることを検証します。
///
/// 両者は同じバイト列を読み書きしますが、片方だけを直してももう片方はビルドが通ります。
/// そのときテストも全部通ったまま、Gateway が書いた順にクライアントが読まなくなる。
/// フィールドを 1 つ足しただけなら以降の値が全部ずれ、所持金や装備スロットが
/// 別の数字として表示される。この壊れ方はどの死活指標にも出ないため、
/// <c>NetPeerIdentityTests</c> が NetPeer の前提を監視しているのと同じ扱いで、ここで押さえます。
///
/// 一致を守っているのがソース冒頭のコメントだけだった状態を、
/// 2026-09-07 のパケット型突合（全 80 型・配線欠陥 0 件）で見つけたのが発端です。
/// </summary>
public class PacketDefinitionParityTests
{
    /// <summary>1 つのパケット型の宣言。ワイヤ形式を決める部分だけを持ちます。</summary>
    private sealed record PacketDeclaration(string TypeName, IReadOnlyList<string> Members)
    {
        public string Describe() => $"{TypeName}({string.Join(", ", Members)})";
    }

    [Fact]
    public void GatewayControlPackets_MatchBetweenUnityAndBackend()
    {
        string root = FindRepositoryRoot();

        Dictionary<string, PacketDeclaration> backend = ReadDeclarations(
            Path.Combine(root, "backend", "gateway", "GatewayServer", "GatewayControlPackets.cs"));
        Merge(backend, ReadDeclarations(Path.Combine(root, "backend", "gateway", "GatewayServer", "TradeProofPackets.cs")));

        var unity = new Dictionary<string, PacketDeclaration>();
        Merge(unity, ReadDeclarations(Path.Combine(
            root, "unity", "Assets", "_Server", "Scripts", "Packets", "GatewayControlPackets.cs")));

        foreach (string path in Directory.EnumerateFiles(
                     Path.Combine(root, "unity", "Assets", "_Client", "Scripts"), "*ClientPackets.cs"))
        {
            Merge(unity, ReadDeclarations(path));
        }
        Merge(unity, ReadDeclarations(Path.Combine(root, "unity", "Assets", "_Shared", "Scripts", "Packets", "TradePackets.cs"))
            .Where(pair => pair.Key.EndsWith("Packet", StringComparison.Ordinal))
            .ToDictionary(pair => pair.Key, pair => pair.Value));

        AssertSameDeclarations(unity, backend, "Unity", "backend/gateway/GatewayServer");
    }

    [Fact]
    public void TradeJsonContracts_MatchBetweenUnityFieldsAndProgressProperties()
    {
        string root = FindRepositoryRoot();
        var unity = ReadDeclarations(Path.Combine(root, "unity", "Assets", "_Shared", "Scripts", "Packets", "TradePackets.cs"), true);
        var backend = ReadDeclarations(Path.Combine(root, "backend", "Shared", "TradeContracts.cs"), true);
        foreach (var entry in unity.Where(pair => !pair.Key.EndsWith("Packet", StringComparison.Ordinal)))
        {
            Assert.True(backend.TryGetValue(entry.Key, out var contract), $"Missing Progress JSON contract: {entry.Key}");
            Assert.Equal(entry.Value.Members.OrderBy(member => member),
                contract!.Members.Select(member => member.Replace("?", "")).OrderBy(member => member));
        }
    }

    [Fact]
    public void GameplayPackets_MatchBetweenUnityAndLoadTest()
    {
        string root = FindRepositoryRoot();

        Dictionary<string, PacketDeclaration> loadTest = ReadDeclarations(
            Path.Combine(root, "backend", "gateway", "LoadTest", "UnityGameplayPackets.cs"));

        var unity = new Dictionary<string, PacketDeclaration>();
        foreach (string path in Directory.EnumerateFiles(
                     Path.Combine(root, "unity", "Assets", "_Shared", "Scripts", "Packets"),
                     "*.cs",
                     SearchOption.AllDirectories))
        {
            Merge(unity, ReadDeclarations(path));
        }

        // LoadTest は必要な型だけを写しているので、こちらにある型が Unity 側にあり、
        // かつ中身が一致していることだけを見る（Unity 側の余りは対象外）。
        Assert.NotEmpty(loadTest);
        foreach ((string typeName, PacketDeclaration copy) in loadTest)
        {
            Assert.True(
                unity.TryGetValue(typeName, out PacketDeclaration? original),
                $"{typeName} は backend/gateway/LoadTest にあるが Unity 側に見つからない。");

            Assert.True(
                copy.Members.SequenceEqual(original!.Members),
                $"{typeName} の宣言が食い違っている。\n"
                + $"  Unity            : {original.Describe()}\n"
                + $"  backend/gateway/LoadTest : {copy.Describe()}");
        }
    }

    private static void AssertSameDeclarations(
        Dictionary<string, PacketDeclaration> left,
        Dictionary<string, PacketDeclaration> right,
        string leftName,
        string rightName)
    {
        Assert.NotEmpty(left);
        Assert.NotEmpty(right);

        string[] onlyLeft = left.Keys.Except(right.Keys).OrderBy(x => x).ToArray();
        string[] onlyRight = right.Keys.Except(left.Keys).OrderBy(x => x).ToArray();

        Assert.True(
            onlyLeft.Length == 0 && onlyRight.Length == 0,
            $"パケット型の集合が食い違っている。\n"
            + $"  {leftName} にだけある : {string.Join(", ", onlyLeft)}\n"
            + $"  {rightName} にだけある : {string.Join(", ", onlyRight)}");

        foreach ((string typeName, PacketDeclaration leftDeclaration) in left.OrderBy(pair => pair.Key))
        {
            PacketDeclaration rightDeclaration = right[typeName];
            Assert.True(
                leftDeclaration.Members.SequenceEqual(rightDeclaration.Members),
                $"{typeName} の宣言が食い違っている。順序も型もワイヤ形式の一部なので、"
                + $"どちらか一方だけを直すと以降のフィールドが全部ずれる。\n"
                + $"  {leftName} : {leftDeclaration.Describe()}\n"
                + $"  {rightName} : {rightDeclaration.Describe()}");
        }
    }

    private static void Merge(
        Dictionary<string, PacketDeclaration> destination,
        Dictionary<string, PacketDeclaration> source)
    {
        foreach ((string typeName, PacketDeclaration declaration) in source)
        {
            Assert.False(
                destination.ContainsKey(typeName),
                $"{typeName} が複数のファイルで定義されている。NetPacketProcessor は型名で"
                + " ハッシュを引くため、重複はどちらが使われるか分からなくなる。");
            destination.Add(typeName, declaration);
        }
    }

    /// <summary><c>public sealed class XxxPacket : IMarker { ... }</c> を含め、宣言順のメンバー一覧にします。</summary>
    private static Dictionary<string, PacketDeclaration> ReadDeclarations(string path, bool includeInitializedFields = false)
    {
        Assert.True(File.Exists(path), $"パケット定義が見つからない: {path}");

        string source = File.ReadAllText(path);
        var declarations = new Dictionary<string, PacketDeclaration>();

        // クラス宣言の開き括弧から、対応する閉じ括弧までを本体とみなす。
        var classPattern = new Regex(
            @"public\s+(?:sealed\s+)?class\s+(?<name>\w*Packet)\s*(?::\s*[\w\s,<>\.]+)?\s*\{", RegexOptions.Compiled);

        // ワイヤ形式を決めるのは「型」と「宣言順」。名前も取るのは、取り違えを見つけるため。
        var memberPattern = new Regex(
            @"public\s+(?<type>[\w<>\[\],\.\?]+)\s+(?<name>\w+)\s*(?:\{\s*get;\s*set;\s*\}|" + (includeInitializedFields ? "[;=])" : ";)"),
            RegexOptions.Compiled);

        foreach (Match classMatch in classPattern.Matches(source))
        {
            int bodyStart = classMatch.Index + classMatch.Length;
            int bodyEnd = FindMatchingBrace(source, bodyStart);
            string body = source[bodyStart..bodyEnd];

            string[] members = memberPattern.Matches(body)
                .Select(m => $"{m.Groups["type"].Value} {m.Groups["name"].Value}")
                .ToArray();

            declarations[classMatch.Groups["name"].Value] =
                new PacketDeclaration(classMatch.Groups["name"].Value, members);
        }

        return declarations;
    }

    /// <summary>開き括弧の次の位置から、対応する閉じ括弧の位置を返します。</summary>
    private static int FindMatchingBrace(string source, int bodyStart)
    {
        int depth = 1;
        for (int i = bodyStart; i < source.Length; i++)
        {
            if (source[i] == '{')
                depth++;
            else if (source[i] == '}' && --depth == 0)
                return i;
        }

        Assert.Fail("クラス本体の閉じ括弧が見つからない。");
        return source.Length;
    }

    /// <summary><c>unity/</c> と <c>backend/</c> が並んでいるディレクトリまで遡ります。</summary>
    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "unity")) &&
                Directory.Exists(Path.Combine(directory.FullName, "backend")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        Assert.Fail("リポジトリのルート（unity/ と backend/ が並ぶ場所）が見つからない。");
        return string.Empty;
    }
}
