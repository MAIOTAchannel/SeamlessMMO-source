using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using TMPro;
using UnityEditor;
using UnityEngine;
using UnityEngine.TextCore.LowLevel;

/// <summary>
/// TextMesh Pro の Essential Resources インポートおよび Noto Sans JP の SDF フォントアセット生成を行うユーティリティ。
/// CLI (batchmode) および Unity Editor メニューから実行可能。
/// </summary>
public static class TextMeshProSetupUtility
{
    private const string FontFilePath = "Assets/_Client/Fonts/NotoSansJP-Regular.otf";
    private const string FontAssetPath = "Assets/_Client/Resources/Fonts/NotoSansJP-Regular SDF.asset";

    [MenuItem("SeamlessMMO/Tools/Setup TextMeshPro & Fonts")]
    public static void SetupAll()
    {
        Debug.Log("[TextMeshProSetupUtility] TMP セットアップを開始します...");
        ImportEssentialResources();
        CreateNotoSansJpFontAsset();
        AssetDatabase.SaveAssets();
        AssetDatabase.Refresh();
        Debug.Log("[TextMeshProSetupUtility] TMP セットアップが完了しました。");
    }

    /// <summary>
    /// TMP Essential Resources (Assets/TextMesh Pro) を非対話型でインポートします。
    /// </summary>
    public static void ImportEssentialResources()
    {
        if (Directory.Exists("Assets/TextMesh Pro"))
        {
            Debug.Log("[TextMeshProSetupUtility] Assets/TextMesh Pro は既に存在します。");
            return;
        }

        Debug.Log("[TextMeshProSetupUtility] TMP Essential Resources をインポートしています...");
        TMP_PackageResourceImporter.ImportResources(importEssentials: true, importExamples: false, interactive: false);
        AssetDatabase.Refresh();
        Debug.Log("[TextMeshProSetupUtility] TMP Essential Resources のインポートが完了しました。");
    }

    /// <summary>
    /// Noto Sans JP フォントから Dynamic SDF フォントアセットを生成し、
    /// JIS 第1水準および基本文字を事前ベイクして保存します。
    /// </summary>
    public static void CreateNotoSansJpFontAsset()
    {
        Font font = AssetDatabase.LoadAssetAtPath<Font>(FontFilePath);
        if (font == null)
        {
            Debug.LogError($"[TextMeshProSetupUtility] フォントファイルが見つかりません: {FontFilePath}");
            return;
        }

        Debug.Log("[TextMeshProSetupUtility] NotoSansJP-Regular SDF アセットを生成中...");

        // Dynamic SDF フォントアセットを作成
        // samplingPointSize: 90, atlasPadding: 9, atlas: 2048x2048, Dynamic, multiAtlas: true
        TMP_FontAsset fontAsset = TMP_FontAsset.CreateFontAsset(
            font,
            samplingPointSize: 90,
            atlasPadding: 9,
            renderMode: GlyphRenderMode.SDFAA,
            atlasWidth: 2048,
            atlasHeight: 2048,
            atlasPopulationMode: AtlasPopulationMode.Dynamic,
            enableMultiAtlasSupport: true);

        if (fontAsset == null)
        {
            Debug.LogError("[TextMeshProSetupUtility] TMP_FontAsset の生成に失敗しました。");
            return;
        }

        // 事前ベイク文字（ASCII + ひらがな + カタカナ + 基本記号 + JIS 第1水準漢字）
        string prebakeCharacters = GetPrebakeCharacters();
        Debug.Log($"[TextMeshProSetupUtility] 事前ベイク対象文字数: {prebakeCharacters.Length}");

        fontAsset.TryAddCharacters(prebakeCharacters, out string missingCharacters);
        if (!string.IsNullOrEmpty(missingCharacters))
        {
            Debug.LogWarning($"[TextMeshProSetupUtility] フォントに含まれなかった文字数: {missingCharacters.Length}");
        }

        // 既存アセットがあれば上書き、無ければ新規保存
        TMP_FontAsset existing = AssetDatabase.LoadAssetAtPath<TMP_FontAsset>(FontAssetPath);
        if (existing != null)
        {
            EditorUtility.CopySerialized(fontAsset, existing);
            EditorUtility.SetDirty(existing);
            Debug.Log($"[TextMeshProSetupUtility] 既存の {FontAssetPath} を更新しました。");
        }
        else
        {
            AssetDatabase.CreateAsset(fontAsset, FontAssetPath);
            // マテリアルとテクスチャもサブアセットとして保存
            if (fontAsset.material != null)
                AssetDatabase.AddObjectToAsset(fontAsset.material, fontAsset);
            if (fontAsset.atlasTextures != null)
            {
                foreach (Texture2D tex in fontAsset.atlasTextures)
                {
                    if (tex != null)
                        AssetDatabase.AddObjectToAsset(tex, fontAsset);
                }
            }
            EditorUtility.SetDirty(fontAsset);
            Debug.Log($"[TextMeshProSetupUtility] {FontAssetPath} を新規作成しました。");
        }
    }

    /// <summary>
    /// JIS 第1水準漢字 + ASCII + ひらがな + カタカナ + 一般記号の文字セットを取得します。
    /// </summary>
    public static string GetPrebakeCharacters()
    {
        var chars = new HashSet<char>();

        // ASCII Printable (0x20 - 0x7E)
        for (int i = 0x20; i <= 0x7E; i++)
            chars.Add((char)i);

        // ひらがな (0x3041 - 0x3096)
        for (int i = 0x3041; i <= 0x3096; i++)
            chars.Add((char)i);

        // カタカナ (0x30A1 - 0x30FA)
        for (int i = 0x30A1; i <= 0x30FA; i++)
            chars.Add((char)i);

        // 基本句読点・記号・全角英数など
        string symbols = "、。，．・：；？！゛゜´｀¨＾‾＿ー／＼〜‖｜…‥‘’“”〔〕［］｛｝〈〉《》「」『』【】＋−±×÷＝≠＜＞≦≧∞∴♂♀°′″℃￥＄¢£％＃＆＊＠§☆★○●◎◇◆□■△▲▽▼※〒→←↑↓〓";
        foreach (char c in symbols)
            chars.Add(c);

        // JIS 第1水準漢字
        string kanjiPath = "Assets/_Client/Fonts/jis_level1_kanji.txt";
        if (File.Exists(kanjiPath))
        {
            string kanjiText = File.ReadAllText(kanjiPath, Encoding.UTF8);
            foreach (char c in kanjiText)
                chars.Add(c);
        }
        else
        {
            try
            {
                Encoding sjis = Encoding.GetEncoding("shift_jis");
                byte[] bytes = new byte[2];

                for (byte b1 = 0x88; b1 <= 0x98; b1++)
                {
                    for (byte b2 = 0x40; b2 <= 0xFC; b2++)
                    {
                        if (b2 == 0x7F) continue;
                        if (b1 == 0x88 && b2 < 0x9F) continue;
                        if (b1 == 0x98 && b2 > 0x72) break;

                        bytes[0] = b1;
                        bytes[1] = b2;
                        string s = sjis.GetString(bytes);
                        if (s.Length == 1 && s[0] != '・' && s[0] != '?')
                        {
                            chars.Add(s[0]);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[TextMeshProSetupUtility] JIS 第1水準の生成で警告: {ex.Message}");
            }
        }

        var sb = new StringBuilder(chars.Count);
        foreach (char c in chars)
            sb.Append(c);

        return sb.ToString();
    }
}
