using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// モバイル向けの描画距離の制限。水平方向を見たときに、草などの細かい大量オブジェクトが
/// 数千個まとめて描画されて重くなるのを防ぐ。シーンやプレハブは編集せず、実行時に適用する。
///
/// - ゲームカメラの遠クリップ面を <see cref="CameraFarClip"/> までに縮める。
/// - 名前に "Grass" を含む描画物を専用レイヤーへ移し、カメラのレイヤー別カリング距離
///   （<see cref="DetailCullDistance"/>）で近くのものだけ描く。
///
/// デスクトップでは何もしない。確認したいときは -touchControls を付けて起動する。
/// </summary>
public sealed class MobileViewCulling : MonoBehaviour
{
    /// <summary>細かい物（草）専用のレイヤー。他の用途と衝突しない未使用の番号。</summary>
    public const int DetailLayer = 20;

    /// <summary>ゲームカメラの遠クリップ面（m）の上限。</summary>
    public const float CameraFarClip = 200f;

    /// <summary>草など細かい物を描く最大距離（m）。</summary>
    public const float DetailCullDistance = 50f;

    private const int RenderersPerFrame = 400;
    private const float CameraScanInterval = 1f;

    private readonly HashSet<int> _configuredCameras = new();
    private float _nextCameraScan;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        if (!MobilePlatform.TouchControlsRequired)
            return;

        var host = new GameObject("MobileViewCulling");
        DontDestroyOnLoad(host);
        host.AddComponent<MobileViewCulling>();
    }

    /// <summary>草など、遠くを間引いてよい描画物の名前かどうか。</summary>
    public static bool IsDetailName(string name)
    {
        return !string.IsNullOrEmpty(name) && name.IndexOf("Grass", System.StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private void OnEnable()
    {
        SceneManager.sceneLoaded += OnSceneLoaded;
        // 既に読み込み済みのシーン（起動シーンなど）も対象にする。
        for (int i = 0; i < SceneManager.sceneCount; i++)
        {
            Scene scene = SceneManager.GetSceneAt(i);
            if (scene.isLoaded)
                StartCoroutine(AssignDetailLayer(scene));
        }
    }

    private void OnDisable()
    {
        SceneManager.sceneLoaded -= OnSceneLoaded;
    }

    private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
    {
        StartCoroutine(AssignDetailLayer(scene));
    }

    private void Update()
    {
        if (Time.unscaledTime < _nextCameraScan)
            return;

        _nextCameraScan = Time.unscaledTime + CameraScanInterval;
        foreach (Camera camera in Camera.allCameras)
        {
            // プレビュー用など、ゲーム画面以外のカメラは触らない。
            if (camera == null || camera.cameraType != CameraType.Game || camera.targetTexture != null)
                continue;
            if (!_configuredCameras.Add(camera.GetInstanceID()))
                continue;

            camera.farClipPlane = Mathf.Min(camera.farClipPlane, CameraFarClip);
            camera.cullingMask |= 1 << DetailLayer;

            float[] distances = camera.layerCullDistances;
            distances[DetailLayer] = DetailCullDistance;
            camera.layerCullDistances = distances;
            camera.layerCullSpherical = true;
        }
    }

    /// <summary>
    /// 草を専用レイヤーへ移す。数千個を 1 フレームで処理すると止まるため、数フレームに分ける。
    /// 既定レイヤー以外（Player など意味のあるもの）は触らない。
    /// </summary>
    private static IEnumerator AssignDetailLayer(Scene scene)
    {
        if (!scene.IsValid() || !scene.isLoaded)
            yield break;

        // GetComponentsInChildren(List) は呼び出しごとに上書きされるため、ルートごとに集めて貯める。
        var all = new List<MeshRenderer>();
        var buffer = new List<MeshRenderer>();
        foreach (GameObject root in scene.GetRootGameObjects())
        {
            if (root == null)
                continue;
            root.GetComponentsInChildren(true, buffer);
            all.AddRange(buffer);
        }

        int processed = 0;
        for (int i = 0; i < all.Count; i++)
        {
            MeshRenderer renderer = all[i];
            if (renderer != null)
            {
                GameObject go = renderer.gameObject;
                if (go.layer == 0 && IsDetailName(go.name))
                    go.layer = DetailLayer;
            }

            if (++processed >= RenderersPerFrame)
            {
                processed = 0;
                yield return null;
                if (!scene.IsValid() || !scene.isLoaded)
                    yield break;
            }
        }
    }
}
