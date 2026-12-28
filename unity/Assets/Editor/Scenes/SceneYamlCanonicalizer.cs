using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;

/// <summary>
/// scene YAML を local fileID に依存しない形へ正規化し、生成 scene の「意味上の同一性」を判定します。
/// Unity は scene 保存時に新規 object へ乱数の local fileID を振るため、決定的に生成した scene でも
/// バイト列は毎回変わります。生成結果が既存ファイルと正規化後に一致する場合は既存バイト列を
/// 書き戻し、コミット済み scene に無意味な差分が出ないようにします。
/// </summary>
public static class SceneYamlCanonicalizer
{
    private const string DocumentSeparator = "\n--- !u!";
    private static readonly Regex DocumentHeader = new(@"^(\d+) &-?\d+( stripped)?$", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex LocalReference = new(@"\{fileID: -?\d+\}", RegexOptions.Compiled);

    /// <summary>
    /// local fileID（document の <c>&amp;id</c> と guid を伴わない <c>{fileID: id}</c>）を潰し、
    /// document を並べ替えたうえで SHA-256 を返します。guid 付きの外部参照は変更しません。
    /// </summary>
    public static string ComputeCanonicalHash(string yaml)
    {
        string normalized = yaml.Replace("\r\n", "\n");
        List<string> documents = normalized.Split(new[] { DocumentSeparator }, StringSplitOptions.None)
            .Select(document => LocalReference.Replace(DocumentHeader.Replace(document, "$1 &ID$2"), "{fileID: ID}"))
            .ToList();
        documents.Sort(StringComparer.Ordinal);
        using SHA256 sha = SHA256.Create();
        return string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(string.Join("\n", documents)))
            .Select(value => value.ToString("X2")));
    }

    public static bool AreEquivalent(byte[] left, byte[] right)
        => ComputeCanonicalHash(Encoding.UTF8.GetString(left)) == ComputeCanonicalHash(Encoding.UTF8.GetString(right));

    /// <summary>生成前の scene バイト列を読みます。未生成なら null。</summary>
    public static byte[] ReadIfExists(string assetPath)
    {
        string absolute = ToAbsolutePath(assetPath);
        return File.Exists(absolute) ? File.ReadAllBytes(absolute) : null;
    }

    /// <summary>
    /// 保存済み scene が <paramref name="previous"/> と正規化後に一致するなら以前のバイト列を書き戻し、
    /// <c>true</c> を返します。内容が変わっている場合は何もしません。
    /// </summary>
    public static bool RestoreIfEquivalent(string assetPath, byte[] previous)
    {
        if (previous == null)
            return false;
        string absolute = ToAbsolutePath(assetPath);
        byte[] current = File.ReadAllBytes(absolute);
        if (current.AsSpan().SequenceEqual(previous) || !AreEquivalent(previous, current))
            return false;
        File.WriteAllBytes(absolute, previous);
        AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceUpdate);
        return true;
    }

    private static string ToAbsolutePath(string assetPath)
        => Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), assetPath));
}
