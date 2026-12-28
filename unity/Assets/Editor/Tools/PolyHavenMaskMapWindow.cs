using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Seamless.EditorTools
{
    public sealed class PolyHavenMaskMapWindow : EditorWindow
    {
        private static readonly int[] ResolutionValues = { 512, 1024, 2048, 4096 };
        private static readonly string[] ResolutionLabels = { "512", "1024", "2048", "4096" };

        [SerializeField] private Texture2D _roughnessTexture;
        [SerializeField] private Texture2D _ambientOcclusionTexture;
        [SerializeField] private Texture2D _heightTexture;
        [SerializeField] private Texture2D _metallicTexture;
        [SerializeField] private TerrainLayer _targetTerrainLayer;
        [SerializeField] private int _outputResolution = 2048;
        [SerializeField] private float _defaultSmoothness = 0.25f;
        [SerializeField] private float _defaultHeight = 0.5f;
        [SerializeField] private TextureImporterCompression _compression = TextureImporterCompression.CompressedHQ;

        [MenuItem("SeamlessMMO/Tools/Terrain/Poly Haven Mask Map Packer")]
        private static void Open()
        {
            var window = GetWindow<PolyHavenMaskMapWindow>("Mask Map Packer");
            window.minSize = new Vector2(430f, 460f);
            window.Show();
        }

        private void OnGUI()
        {
            EditorGUILayout.LabelField("Poly Haven Terrain Mask Map", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "R = Metallic / G = AO / B = Height / A = 1 - Roughness\n" +
                "Poly Havenのrough、ao、disp、metalをTerrain用Mask Mapへまとめます。",
                MessageType.Info);

            EditorGUILayout.Space();
            if (GUILayout.Button("選択中のテクスチャと同じフォルダーから自動検出", GUILayout.Height(30f)))
            {
                AutoDetectTextures();
            }

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("入力テクスチャ", EditorStyles.boldLabel);
            _roughnessTexture = (Texture2D)EditorGUILayout.ObjectField(
                "Roughness（必須）", _roughnessTexture, typeof(Texture2D), false);
            _ambientOcclusionTexture = (Texture2D)EditorGUILayout.ObjectField(
                "Ambient Occlusion", _ambientOcclusionTexture, typeof(Texture2D), false);
            _heightTexture = (Texture2D)EditorGUILayout.ObjectField(
                "Displacement / Height", _heightTexture, typeof(Texture2D), false);
            _metallicTexture = (Texture2D)EditorGUILayout.ObjectField(
                "Metallic", _metallicTexture, typeof(Texture2D), false);

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("未指定チャンネルの値", EditorStyles.boldLabel);
            _defaultSmoothness = EditorGUILayout.Slider(
                "Smoothness", _defaultSmoothness, 0f, 1f);
            _defaultHeight = EditorGUILayout.Slider(
                "Height", _defaultHeight, 0f, 1f);

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("出力", EditorStyles.boldLabel);
            _outputResolution = EditorGUILayout.IntPopup(
                "Resolution", _outputResolution, ResolutionLabels, ResolutionValues);
            _compression = (TextureImporterCompression)EditorGUILayout.EnumPopup(
                "Compression", _compression);
            _targetTerrainLayer = (TerrainLayer)EditorGUILayout.ObjectField(
                "設定先 Terrain Layer", _targetTerrainLayer, typeof(TerrainLayer), false);

            EditorGUILayout.HelpBox(
                "AOがない場合は白、Metallicがない場合は黒になります。\n" +
                "生成時に入力画像をデータ用設定（sRGBオフ）へ変更します。",
                MessageType.None);

            EditorGUILayout.Space();
            using (new EditorGUI.DisabledScope(_roughnessTexture == null))
            {
                if (GUILayout.Button("Mask Mapを生成", GUILayout.Height(38f)))
                {
                    GenerateMaskMap();
                }
            }
        }

        private void AutoDetectTextures()
        {
            string selectedPath = AssetDatabase.GetAssetPath(Selection.activeObject);
            if (string.IsNullOrEmpty(selectedPath))
            {
                EditorUtility.DisplayDialog(
                    "自動検出できません",
                    "Poly Havenから展開したrough、ao、dispのいずれかをProjectウィンドウで選択してください。",
                    "OK");
                return;
            }

            if (Selection.activeObject is TerrainLayer terrainLayer)
            {
                _targetTerrainLayer = terrainLayer;
            }

            string folderPath = AssetDatabase.IsValidFolder(selectedPath)
                ? selectedPath
                : Path.GetDirectoryName(selectedPath)?.Replace('\\', '/');

            if (string.IsNullOrEmpty(folderPath) || !AssetDatabase.IsValidFolder(folderPath))
            {
                EditorUtility.DisplayDialog("自動検出できません", "有効なAssetsフォルダーを選択してください。", "OK");
                return;
            }

            string[] texturePaths = AssetDatabase.FindAssets("t:Texture2D", new[] { folderPath })
                .Select(AssetDatabase.GUIDToAssetPath)
                .OrderBy(path => path)
                .ToArray();

            _roughnessTexture = FindTexture(texturePaths, "_rough", "roughness");
            _ambientOcclusionTexture = FindTexture(texturePaths, "_ao_", "_ao.", "ambientocclusion", "occlusion");
            _heightTexture = FindTexture(texturePaths, "_disp", "displacement", "_height", "heightmap");
            _metallicTexture = FindTexture(texturePaths, "_metal", "metallic", "metalness");

            if (_targetTerrainLayer == null)
            {
                string terrainLayerPath = AssetDatabase.FindAssets("t:TerrainLayer", new[] { folderPath })
                    .Select(AssetDatabase.GUIDToAssetPath)
                    .OrderBy(path => path)
                    .FirstOrDefault();
                if (!string.IsNullOrEmpty(terrainLayerPath))
                {
                    _targetTerrainLayer = AssetDatabase.LoadAssetAtPath<TerrainLayer>(terrainLayerPath);
                }
            }

            Repaint();

            if (_roughnessTexture == null)
            {
                EditorUtility.DisplayDialog(
                    "Roughnessが見つかりません",
                    $"{folderPath} 内にファイル名が rough または roughness を含む画像がありません。手動で指定してください。",
                    "OK");
            }
        }

        private static Texture2D FindTexture(string[] texturePaths, params string[] tokens)
        {
            foreach (string path in texturePaths)
            {
                string fileName = Path.GetFileName(path).ToLowerInvariant();
                if (tokens.Any(fileName.Contains))
                {
                    return AssetDatabase.LoadAssetAtPath<Texture2D>(path);
                }
            }

            return null;
        }

        private void GenerateMaskMap()
        {
            if (_roughnessTexture == null)
            {
                EditorUtility.DisplayDialog("入力不足", "Roughnessテクスチャを指定してください。", "OK");
                return;
            }

            string roughnessPath = AssetDatabase.GetAssetPath(_roughnessTexture);
            string defaultDirectory = Path.GetDirectoryName(roughnessPath)?.Replace('\\', '/') ?? "Assets";
            string defaultName = $"{_roughnessTexture.name}_mask";
            string outputPath = EditorUtility.SaveFilePanelInProject(
                "Terrain Mask Mapを保存",
                defaultName,
                "png",
                "Assetsフォルダー内へ保存してください。",
                defaultDirectory);

            if (string.IsNullOrEmpty(outputPath))
            {
                return;
            }

            try
            {
                EditorUtility.DisplayProgressBar("Mask Map Packer", "入力テクスチャを準備しています", 0.05f);
                ConfigureInputTexture(_roughnessTexture);
                ConfigureInputTexture(_ambientOcclusionTexture);
                ConfigureInputTexture(_heightTexture);
                ConfigureInputTexture(_metallicTexture);

                byte defaultSmoothness = ToByte(_defaultSmoothness);
                byte defaultHeight = ToByte(_defaultHeight);
                int pixelCount = _outputResolution * _outputResolution;
                var outputPixels = new Color32[pixelCount];

                for (int i = 0; i < pixelCount; i++)
                {
                    outputPixels[i] = new Color32(0, 255, defaultHeight, defaultSmoothness);
                }

                EditorUtility.DisplayProgressBar("Mask Map Packer", "RoughnessをSmoothnessへ変換しています", 0.25f);
                ApplyTextureChannel(outputPixels, _roughnessTexture, MaskChannel.Smoothness, true);

                if (_ambientOcclusionTexture != null)
                {
                    EditorUtility.DisplayProgressBar("Mask Map Packer", "Ambient Occlusionを変換しています", 0.45f);
                    ApplyTextureChannel(outputPixels, _ambientOcclusionTexture, MaskChannel.AmbientOcclusion, false);
                }

                if (_heightTexture != null)
                {
                    EditorUtility.DisplayProgressBar("Mask Map Packer", "Heightを変換しています", 0.6f);
                    ApplyTextureChannel(outputPixels, _heightTexture, MaskChannel.Height, false);
                }

                if (_metallicTexture != null)
                {
                    EditorUtility.DisplayProgressBar("Mask Map Packer", "Metallicを変換しています", 0.75f);
                    ApplyTextureChannel(outputPixels, _metallicTexture, MaskChannel.Metallic, false);
                }

                EditorUtility.DisplayProgressBar("Mask Map Packer", "PNGを保存しています", 0.88f);
                SaveMaskMap(outputPath, outputPixels);
                ConfigureOutputTexture(outputPath);

                Texture2D maskMap = AssetDatabase.LoadAssetAtPath<Texture2D>(outputPath);
                if (_targetTerrainLayer != null)
                {
                    Undo.RecordObject(_targetTerrainLayer, "Assign Terrain Mask Map");
                    _targetTerrainLayer.maskMapTexture = maskMap;
                    EditorUtility.SetDirty(_targetTerrainLayer);
                    AssetDatabase.SaveAssets();
                }

                Selection.activeObject = maskMap;
                EditorGUIUtility.PingObject(maskMap);
                EditorUtility.DisplayDialog(
                    "Mask Mapを生成しました",
                    _targetTerrainLayer == null
                        ? $"{outputPath}\nTerrain LayerのMask Mapへ設定してください。"
                        : $"{outputPath}\n{_targetTerrainLayer.name}へ設定しました。",
                    "OK");
            }
            catch (System.Exception exception)
            {
                Debug.LogException(exception);
                EditorUtility.DisplayDialog("生成に失敗しました", exception.Message, "OK");
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }
        }

        private static void ConfigureInputTexture(Texture2D texture)
        {
            if (texture == null)
            {
                return;
            }

            string path = AssetDatabase.GetAssetPath(texture);
            if (AssetImporter.GetAtPath(path) is not TextureImporter importer)
            {
                return;
            }

            bool needsReimport = importer.textureType != TextureImporterType.Default
                || importer.sRGBTexture
                || importer.wrapMode != TextureWrapMode.Repeat;

            if (!needsReimport)
            {
                return;
            }

            importer.textureType = TextureImporterType.Default;
            importer.sRGBTexture = false;
            importer.wrapMode = TextureWrapMode.Repeat;
            importer.SaveAndReimport();
        }

        private static void ApplyTextureChannel(
            Color32[] outputPixels,
            Texture2D source,
            MaskChannel channel,
            bool invert)
        {
            byte[] values = ReadRedChannel(source, (int)Mathf.Sqrt(outputPixels.Length));
            for (int i = 0; i < outputPixels.Length; i++)
            {
                byte value = invert ? (byte)(255 - values[i]) : values[i];
                Color32 pixel = outputPixels[i];

                switch (channel)
                {
                    case MaskChannel.Metallic:
                        pixel.r = value;
                        break;
                    case MaskChannel.AmbientOcclusion:
                        pixel.g = value;
                        break;
                    case MaskChannel.Height:
                        pixel.b = value;
                        break;
                    case MaskChannel.Smoothness:
                        pixel.a = value;
                        break;
                }

                outputPixels[i] = pixel;
            }
        }

        private static byte[] ReadRedChannel(Texture2D source, int resolution)
        {
            RenderTexture temporary = RenderTexture.GetTemporary(
                resolution,
                resolution,
                0,
                RenderTextureFormat.ARGB32,
                RenderTextureReadWrite.Linear);
            RenderTexture previous = RenderTexture.active;
            Texture2D readable = null;

            try
            {
                Graphics.Blit(source, temporary);
                RenderTexture.active = temporary;
                readable = new Texture2D(resolution, resolution, TextureFormat.RGBA32, false, true);
                readable.ReadPixels(new Rect(0, 0, resolution, resolution), 0, 0, false);
                readable.Apply(false, false);

                Color32[] pixels = readable.GetPixels32();
                var values = new byte[pixels.Length];
                for (int i = 0; i < pixels.Length; i++)
                {
                    values[i] = pixels[i].r;
                }

                return values;
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(temporary);
                if (readable != null)
                {
                    DestroyImmediate(readable);
                }
            }
        }

        private static void SaveMaskMap(string outputPath, Color32[] pixels)
        {
            int resolution = (int)Mathf.Sqrt(pixels.Length);
            var outputTexture = new Texture2D(resolution, resolution, TextureFormat.RGBA32, true, true);

            try
            {
                outputTexture.SetPixels32(pixels);
                outputTexture.Apply(true, false);

                string projectRoot = Path.GetDirectoryName(Application.dataPath);
                string absolutePath = Path.Combine(projectRoot, outputPath);
                File.WriteAllBytes(absolutePath, outputTexture.EncodeToPNG());
            }
            finally
            {
                DestroyImmediate(outputTexture);
            }

            AssetDatabase.ImportAsset(outputPath, ImportAssetOptions.ForceSynchronousImport);
        }

        private void ConfigureOutputTexture(string outputPath)
        {
            if (AssetImporter.GetAtPath(outputPath) is not TextureImporter importer)
            {
                return;
            }

            importer.textureType = TextureImporterType.Default;
            importer.sRGBTexture = false;
            importer.alphaSource = TextureImporterAlphaSource.FromInput;
            importer.alphaIsTransparency = false;
            importer.mipmapEnabled = true;
            importer.wrapMode = TextureWrapMode.Repeat;
            importer.npotScale = TextureImporterNPOTScale.None;
            importer.maxTextureSize = _outputResolution;
            importer.textureCompression = _compression;
            importer.isReadable = false;
            importer.SaveAndReimport();
        }

        private static byte ToByte(float value)
        {
            return (byte)Mathf.RoundToInt(Mathf.Clamp01(value) * 255f);
        }

        private enum MaskChannel
        {
            Metallic,
            AmbientOcclusion,
            Height,
            Smoothness,
        }
    }
}
