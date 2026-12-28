#if UNITY_EDITOR || (!UNITY_SERVER && DEVELOPMENT_BUILD)
using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.SceneManagement;

public sealed class OfflineDebugPlayerBootstrap : MonoBehaviour
{
    private const string PlayerAddress = "Entity/Player";
    private const float ServerGracePeriod = 2.5f;

    private Client _client;
    private GameObject _offlinePlayer;
    private bool _isSpawning;
    private bool _offlineRequested;
    private bool _didResolveSpawnConfiguration;
    private bool _hasCachedSpawnConfiguration;
    private Vector3 _cachedSpawnPosition;
    private float _cachedFallThresholdY = PlayerFallRecovery.DefaultFallThresholdY;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Install()
    {
        // proof client は Client 未生成時にもこの bootstrap が先に走るため、Client の状態ではなく
        // プロセスの opt-in で抑止する。F8 の offline player が TradeProofOverlay と競合しないようにする。
        if (TradeProofMode.IsEnabled())
        {
            return;
        }

        if (FindFirstObjectByType<OfflineDebugPlayerBootstrap>() != null)
        {
            return;
        }

        GameObject bootstrap = new(nameof(OfflineDebugPlayerBootstrap));
        DontDestroyOnLoad(bootstrap);
        bootstrap.AddComponent<OfflineDebugPlayerBootstrap>();
    }

    private void Awake()
    {
        // 専用フロントエンドにはスポーン地点が無い。ここでフォールバック位置を確定すると、
        // 後からロードされるゲームシーンの PlayerSpawnPoint を参照できなくなる。
        Scene activeScene = SceneManager.GetActiveScene();
        if (!FrontendSceneFlow.IsFrontendScene(activeScene.name))
            CacheSpawnConfiguration(activeScene);
    }

    private IEnumerator Start()
    {
        yield return new WaitForSecondsRealtime(ServerGracePeriod);
        TryStartOfflinePlayer();
    }

    private void Update()
    {
        if (_client == null)
        {
            _client = FindFirstObjectByType<Client>();
        }

        if (KeyboardTogglePressed())
        {
            if (_offlinePlayer != null)
            {
                _offlineRequested = false;
                ReleaseOfflinePlayer();
            }
            else
            {
                // 明示的な F8 は、スタート画面を閉じてでもオフラインプレイヤーを出す
                // （サーバー未起動でログインできないときの逃げ道）。
                _offlineRequested = true;
                FrontendBlocking.DismissForOfflineDebug();
                TryStartOfflinePlayer(force: true);
            }

            return;
        }

        // LoadScene completes on a later frame. Keep the explicit request until gameplay is available.
        if (_offlineRequested)
            TryStartOfflinePlayer(force: true);

        if (_offlinePlayer != null && HasServerPlayer())
        {
            ReleaseOfflinePlayer();
        }
    }

    private void OnDestroy()
    {
        ReleaseOfflinePlayer();
    }

    private void TryStartOfflinePlayer(bool force = false)
    {
        if (FrontendSceneFlow.IsFrontendScene(SceneManager.GetActiveScene().name))
            return;
        EnsureSpawnConfigurationCached();
        if (_client == null)
        {
            _client = FindFirstObjectByType<Client>();
        }
        if (!_hasCachedSpawnConfiguration ||
            _client == null ||
            _isSpawning ||
            _offlinePlayer != null)
        {
            return;
        }

        if (!force && HasServerPlayer())
        {
            return;
        }

        // ログイン前にオフラインプレイヤーが湧くと、スタート画面の裏で操作対象が動いてしまう。
        // 自動起動はスタート画面を抜けるまで待つ（F8 の明示操作だけは force で通す）。
        if (!force && FrontendBlocking.IsBlocking)
        {
            return;
        }

        _offlineRequested = false;
        _ = SpawnOfflinePlayerAsync();
    }

    private async Task SpawnOfflinePlayerAsync()
    {
        _isSpawning = true;

        try
        {
            Vector3 spawnPosition = _cachedSpawnPosition;
            float fallThresholdY = _cachedFallThresholdY;
            GameObject player = await NetworkEntitySpawner.InstantiateAsync(
                PlayerAddress,
                spawnPosition,
                isOwner: true);

            if (player == null)
            {
                return;
            }

            if (HasServerPlayer())
            {
                NetworkEntitySpawner.Release(player);
                return;
            }

            _offlinePlayer = player;
            _offlinePlayer.name = "Offline Debug Player";
            DontDestroyOnLoad(_offlinePlayer);

            if (_offlinePlayer.TryGetComponent(out UnityEngine.InputSystem.PlayerInput playerInput))
            {
                playerInput.enabled = false;
            }

            OfflineDebugPlayerController controller =
                _offlinePlayer.AddComponent<OfflineDebugPlayerController>();
            controller.Initialize(spawnPosition, fallThresholdY);
            ProceduralLocomotionAnimator.Install(_offlinePlayer);
            BindCamera(_offlinePlayer.transform);

            Debug.Log("[OfflineDebug] Server not detected. Offline player enabled (WASD/Arrows, Space, F8).");
        }
        catch (Exception exception)
        {
            Debug.LogException(exception);
        }
        finally
        {
            _isSpawning = false;
        }
    }

    private bool HasServerPlayer()
    {
        return _client != null &&
            (_client.HasLocalEntity || !string.IsNullOrEmpty(_client.SessionId));
    }

    private void ReleaseOfflinePlayer()
    {
        if (_offlinePlayer == null)
        {
            return;
        }

        GameObject player = _offlinePlayer;
        _offlinePlayer = null;
        NetworkEntitySpawner.Release(player);
    }

    private static Vector3 FindSpawnPosition()
    {
        Vector3 origin = new(0f, 1000f, 0f);
        if (Physics.Raycast(origin, Vector3.down, out RaycastHit hit, 2000f, ~0, QueryTriggerInteraction.Ignore))
        {
            return hit.point + Vector3.up * 1.05f;
        }

        return new Vector3(0f, 2f, 0f);
    }

    private void EnsureSpawnConfigurationCached()
    {
        if (!_didResolveSpawnConfiguration)
            CacheSpawnConfiguration(SceneManager.GetActiveScene());
    }

    private void CacheSpawnConfiguration(Scene scene)
    {
        if (_didResolveSpawnConfiguration || !scene.IsValid() || !scene.isLoaded ||
            FrontendSceneFlow.IsFrontendScene(scene.name))
            return;

        _didResolveSpawnConfiguration = true;
        _hasCachedSpawnConfiguration = TryResolveSpawnConfiguration(
            scene,
            out _cachedSpawnPosition,
            out _cachedFallThresholdY);
    }

    private bool TryGetCachedSpawnConfiguration(
        out Vector3 spawnPosition,
        out float fallThresholdY)
    {
        spawnPosition = _cachedSpawnPosition;
        fallThresholdY = _cachedFallThresholdY;
        return _hasCachedSpawnConfiguration;
    }

    private static bool TryResolveSpawnConfiguration(
        Scene scene,
        out Vector3 spawnPosition,
        out float fallThresholdY)
    {
        List<PlayerSpawnPoint> sourceSpawnPoints = FindComponentsInScene<PlayerSpawnPoint>(scene);
        if (sourceSpawnPoints.Count > 1)
        {
            spawnPosition = default;
            fallThresholdY = PlayerFallRecovery.DefaultFallThresholdY;
            Debug.LogError(
                $"[OfflineDebug] Scene '{scene.path}' must contain at most one PlayerSpawnPoint; " +
                $"found {sourceSpawnPoints.Count}. No marker was removed.");
            return false;
        }

        PlayerSpawnPoint sourceSpawnPoint =
            sourceSpawnPoints.Count == 1 ? sourceSpawnPoints[0] : null;
        if (sourceSpawnPoint != null)
        {
            spawnPosition = sourceSpawnPoint.Position;
            fallThresholdY = sourceSpawnPoint.FallThresholdY;
            if (!PlayerSpawnConfigurationValidator.TryValidate(
                    spawnPosition,
                    fallThresholdY,
                    out string validationError))
            {
                Debug.LogError(
                    $"[OfflineDebug] Invalid PlayerSpawnPoint '{sourceSpawnPoint.name}': " +
                    $"{validationError} No marker was removed.",
                    sourceSpawnPoint);
                return false;
            }

#if UNITY_EDITOR
            GameObject sourceObject = sourceSpawnPoint.gameObject;
            if (Application.isPlaying)
                Destroy(sourceObject);
            else
                DestroyImmediate(sourceObject);
#endif
            return true;
        }

        PlayerSpawnRuntimeConfiguration runtimeConfiguration =
            FindComponentsInScene<PlayerSpawnRuntimeConfiguration>(scene).Find(
                configuration => configuration != null);
        if (runtimeConfiguration != null &&
            runtimeConfiguration.TryGet(out spawnPosition, out fallThresholdY))
        {
            if (PlayerSpawnConfigurationValidator.TryValidate(
                    spawnPosition,
                    fallThresholdY,
                    out string validationError))
            {
                return true;
            }

            Debug.LogError(
                $"[OfflineDebug] Invalid PlayerSpawnRuntimeConfiguration: {validationError}",
                runtimeConfiguration);
            return false;
        }

        spawnPosition = FindSpawnPosition();
        fallThresholdY = PlayerFallRecovery.DefaultFallThresholdY;
        if (PlayerSpawnConfigurationValidator.TryValidate(
                spawnPosition,
                fallThresholdY,
                out string fallbackValidationError))
        {
            return true;
        }

        Debug.LogError($"[OfflineDebug] Invalid fallback spawn configuration: {fallbackValidationError}");
        return false;
    }

    private static List<T> FindComponentsInScene<T>(Scene scene) where T : Component
    {
        var components = new List<T>();
        if (!scene.IsValid() || !scene.isLoaded)
            return components;

        foreach (GameObject root in scene.GetRootGameObjects())
            components.AddRange(root.GetComponentsInChildren<T>(true));

        return components;
    }

    private static void BindCamera(Transform target)
    {
        ThirdPersonCamera thirdPersonCamera = ThirdPersonCamera.Instance;
        if (thirdPersonCamera == null)
        {
            Camera mainCamera = Camera.main;
            if (mainCamera == null)
            {
                GameObject cameraObject = new("Main Camera");
                cameraObject.tag = "MainCamera";
                mainCamera = cameraObject.AddComponent<Camera>();
                cameraObject.AddComponent<AudioListener>();
            }

            thirdPersonCamera = mainCamera.gameObject.AddComponent<ThirdPersonCamera>();
        }

        thirdPersonCamera.SetTarget(target);
    }

    private static bool KeyboardTogglePressed()
    {
        UnityEngine.InputSystem.Keyboard keyboard = UnityEngine.InputSystem.Keyboard.current;
        return keyboard != null && keyboard.f8Key.wasPressedThisFrame;
    }
}
#endif
