using System;
using UnityEditor;
using UnityEngine;
using UnityEngine.TextCore.LowLevel;
using UnityEngine.TextCore.Text;

/// <summary>Seamless UI Toolkit 用の動的 Noto Sans JP FontAsset を生成する。</summary>
public static class SeamlessFontAssetBuilder
{
    private const string RegularFontPath = "Assets/_Client/Fonts/NotoSansJP-Regular.otf";
    private const string BoldFontPath = "Assets/_Client/Fonts/NotoSansJP-Bold.otf";
    private const string RegularAssetPath = "Assets/_Client/Fonts/NotoSansJP-Regular UITK.asset";
    private const string BoldAssetPath = "Assets/_Client/Fonts/NotoSansJP-Bold UITK.asset";

    /// <summary>UI Toolkit 用 FontAsset を Editor メニューから生成する。</summary>
    [MenuItem("SeamlessMMO/UI/Build Seamless Font Assets")]
    public static void Build()
    {
        BuildAssets();
    }

    /// <summary>batchmode から UI Toolkit 用 FontAsset を生成する。</summary>
    public static void BuildFromCommandLine()
    {
        BuildAssets();
    }

    private static void BuildAssets()
    {
        Font regular = LoadFont(RegularFontPath);
        Font bold = LoadFont(BoldFontPath);

        CreateOrReplaceFontAsset(regular, RegularAssetPath);
        CreateOrReplaceFontAsset(bold, BoldAssetPath);
        AssetDatabase.SaveAssets();
        AssetDatabase.Refresh();
        Debug.Log("[SeamlessFontAssetBuilder] Seamless UI Toolkit 用 FontAsset を生成しました。");
    }

    private static Font LoadFont(string assetPath)
    {
        Font font = AssetDatabase.LoadAssetAtPath<Font>(assetPath);
        if (font == null)
            throw new InvalidOperationException($"フォントファイルを読み込めません: {assetPath}");

        return font;
    }

    private static void CreateOrReplaceFontAsset(Font sourceFont, string assetPath)
    {
        if (AssetDatabase.LoadMainAssetAtPath(assetPath) != null && !AssetDatabase.DeleteAsset(assetPath))
            throw new InvalidOperationException($"既存の FontAsset を更新できません: {assetPath}");

        FontAsset fontAsset = FontAsset.CreateFontAsset(
            sourceFont,
            samplingPointSize: 90,
            atlasPadding: 9,
            renderMode: GlyphRenderMode.SDFAA,
            atlasWidth: 2048,
            atlasHeight: 2048,
            atlasPopulationMode: AtlasPopulationMode.Dynamic,
            enableMultiAtlasSupport: true);
        if (fontAsset == null)
            throw new InvalidOperationException($"FontAsset の生成に失敗しました: {assetPath}");

        fontAsset.name = System.IO.Path.GetFileNameWithoutExtension(assetPath);
        // 動的に追加済みのグリフを残さず、実行時に必要な日本語だけを atlas へ追加する。
        fontAsset.ClearFontAssetData();

        AssetDatabase.CreateAsset(fontAsset, assetPath);
        AddSubAsset(fontAsset.material, fontAsset, assetPath);
        if (fontAsset.atlasTextures == null || fontAsset.atlasTextures.Length == 0)
            throw new InvalidOperationException($"FontAsset の atlas texture がありません: {assetPath}");

        foreach (Texture2D atlasTexture in fontAsset.atlasTextures)
            AddSubAsset(atlasTexture, fontAsset, assetPath);

        EditorUtility.SetDirty(fontAsset);
    }

    private static void AddSubAsset(UnityEngine.Object asset, FontAsset owner, string ownerPath)
    {
        if (asset == null)
            throw new InvalidOperationException($"FontAsset の必須 sub-asset がありません: {ownerPath}");

        AssetDatabase.AddObjectToAsset(asset, owner);
    }
}
