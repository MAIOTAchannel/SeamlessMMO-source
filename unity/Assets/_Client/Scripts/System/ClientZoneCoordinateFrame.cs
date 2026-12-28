using System;
using System.Collections.Generic;
using NetworkPackets.Zone;
using Seamless.Networking;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// Gateway が確定した固定 zone origin に合わせ、常駐している client scene を同じ local frame へ移す。
/// Transform の root 単位で移動するため、root 配下の entity を二重に平行移動しない。
/// </summary>
public sealed class ClientZoneCoordinateFrame : MonoBehaviour
{
    private readonly HashSet<Transform> _roots = new();
    private readonly Dictionary<Transform, Vector3> _translatedRoots = new();
    private double _originX;
    private double _originY;
    private double _originZ;
    private int _generation;
    private int _zoneId = -1;

    public int Generation => _generation;
    public string BindingNonce { get; private set; } = string.Empty;

    public bool TryGetCurrentFrame(out ZoneCoordinateFrame frame)
    {
        frame = default;
        return !string.IsNullOrEmpty(BindingNonce) &&
               ZoneCoordinateFrame.TryCreate(ZoneCoordinateFrame.CurrentProtocolVersion, _originX, _originY, _originZ, out frame);
    }

    private void Awake()
    {
        SceneManager.sceneLoaded += OnSceneLoaded;
    }

    private void OnDestroy()
    {
        SceneManager.sceneLoaded -= OnSceneLoaded;
    }

    public bool TryApplyBinding(ZoneTransferredPacket binding)
    {
        if (binding == null ||
            !ZoneCoordinateFrame.TryCreate(binding.CoordinateProtocolVersion, binding.OriginX, binding.OriginY, binding.OriginZ, out ZoneCoordinateFrame targetFrame) ||
            string.IsNullOrWhiteSpace(binding.BindingNonce))
            return false;

        if (BindingNonce == binding.BindingNonce)
            return _zoneId == binding.ZoneId && _originX == binding.OriginX &&
                   _originY == binding.OriginY && _originZ == binding.OriginZ;

        if (!ZoneCoordinateFrame.TryCreate(ZoneCoordinateFrame.CurrentProtocolVersion, _originX, _originY, _originZ, out ZoneCoordinateFrame sourceFrame) ||
            !sourceFrame.TryTranslateTo(targetFrame, 0f, 0f, 0f, out float deltaX, out float deltaY, out float deltaZ))
            return false;
        Vector3 translation = new(
            deltaX,
            deltaY,
            deltaZ);
        if (!TryTranslateAllRoots(translation))
        {
            Debug.LogError("[ClientZoneCoordinateFrame] Zone binding translation would move a loaded root outside finite Unity float coordinates; binding is refused.", this);
            return false;
        }
        FindFirstObjectByType<ClientMovementSystem>()?.ApplyCoordinateTranslation(translation);
        ThirdPersonCamera.Instance?.ApplyCoordinateTranslation(translation);
        foreach (PlayerAvatarPresenter presenter in FindObjectsByType<PlayerAvatarPresenter>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            presenter.ApplyCoordinateTranslation(translation);
#if UNITY_EDITOR || (!UNITY_SERVER && DEVELOPMENT_BUILD)
        foreach (ProceduralLocomotionAnimator animator in FindObjectsByType<ProceduralLocomotionAnimator>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            animator.ApplyCoordinateTranslation(translation);
#endif
        foreach (LootDropVisual visual in FindObjectsByType<LootDropVisual>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            visual.ApplyCoordinateTranslation(translation);
        foreach (GuardianTelegraphPresenter presenter in FindObjectsByType<GuardianTelegraphPresenter>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            presenter.ApplyCoordinateTranslation(translation);

        _originX = binding.OriginX;
        _originY = binding.OriginY;
        _originZ = binding.OriginZ;
        _zoneId = binding.ZoneId;
        BindingNonce = binding.BindingNonce;
        _generation++;
        return true;
    }

    private bool TryTranslateAllRoots(Vector3 translation)
    {
        if (translation == Vector3.zero)
            return true;

        _roots.Clear();
        _translatedRoots.Clear();
        // DontDestroyOnLoad scene は SceneManager の列挙対象外なので、inactive を含む全 Transform
        // から root を集める。root 単位にするため子の network entity を二重に動かさない。
        foreach (Transform transform in FindObjectsByType<Transform>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (transform == null || !transform.gameObject.scene.IsValid() || !transform.gameObject.scene.isLoaded)
                continue;
            Transform root = transform;
            while (root.parent != null)
                root = root.parent;
            _roots.Add(root);
        }

        foreach (Transform root in _roots)
        {
            if (root == null)
                continue;
            if (!TryTranslatePosition(root.position, translation, out Vector3 translated))
            {
                _translatedRoots.Clear();
                return false;
            }
            _translatedRoots.Add(root, translated);
        }

        foreach ((Transform root, Vector3 translated) in _translatedRoots)
            if (root != null)
                root.position = translated;

        // CharacterController を含む root の大きな瞬間移動後も、同フレーム内の衝突判定を
        // 古い broadphase 座標へ残さない。速度は Transform 操作では変化しない。
        Physics.SyncTransforms();
        return true;
    }

    /// <summary>
    /// 接続中に additive load された scene は authoring world 座標のままなので、現在の frame へ
    /// Start より前の sceneLoaded 時点で合わせる。再接続でも保持済み origin から差分を計算できる。
    /// </summary>
    private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
    {
        if (string.IsNullOrEmpty(BindingNonce) || !scene.IsValid() || !scene.isLoaded)
            return;

        Vector3 translation = new(-(float)_originX, -(float)_originY, -(float)_originZ);
        if (translation == Vector3.zero)
            return;

        GameObject[] roots = scene.GetRootGameObjects();
        var translated = new Vector3[roots.Length];
        for (int index = 0; index < roots.Length; index++)
        {
            if (!TryTranslatePosition(roots[index].transform.position, translation, out translated[index]))
            {
                // 現在の binding は維持する。scene 全体を一部だけ別 frame に移さず、全rootの座標を
                // 変更しないままエラーを報告し、設定値を修正して再ロードできるようにします。
                Debug.LogError("[ClientZoneCoordinateFrame] Additive scene translation would move a root outside finite Unity float coordinates; the scene was not moved.", roots[index]);
                return;
            }
        }
        for (int index = 0; index < roots.Length; index++)
            roots[index].transform.position = translated[index];
        Physics.SyncTransforms();
    }

    private static bool TryTranslatePosition(Vector3 position, Vector3 translation, out Vector3 translated)
    {
        translated = default;
        double x = (double)position.x + translation.x;
        double y = (double)position.y + translation.y;
        double z = (double)position.z + translation.z;
        if (!IsFiniteFloatCoordinate(x) || !IsFiniteFloatCoordinate(y) || !IsFiniteFloatCoordinate(z))
            return false;
        translated = new Vector3((float)x, (float)y, (float)z);
        return !float.IsNaN(translated.x) && !float.IsInfinity(translated.x) &&
               !float.IsNaN(translated.y) && !float.IsInfinity(translated.y) &&
               !float.IsNaN(translated.z) && !float.IsInfinity(translated.z);
    }

    private static bool IsFiniteFloatCoordinate(double value) =>
        !double.IsNaN(value) && !double.IsInfinity(value) && value <= float.MaxValue && value >= -float.MaxValue;

}
