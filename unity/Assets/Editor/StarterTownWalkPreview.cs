using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

[InitializeOnLoad]
public static class StarterTownWalkPreview
{
    private const string SceneName = "StarterTown";
    private const string SpawnPointName = "Suggested_Player_Start";
    private const string PlayerPrefabPath = "Assets/_Shared/Prefab/Capsule.prefab";
    private const string PreviewPlayerName = "StarterTown Walk Preview Player";
    private const string ScaleReferenceRootName = "28_Player_Scale_Reference_EDITOR_ONLY";
    private const string SpawnPositionKey = "StarterTownWalkPreview.SpawnPosition";
    private const string SpawnRotationKey = "StarterTownWalkPreview.SpawnRotation";
    private const string FallThresholdKey = "StarterTownWalkPreview.FallThreshold";
    private const string HasSpawnKey = "StarterTownWalkPreview.HasSpawn";
    private const float GroundSnapDistance = 8f;

    static StarterTownWalkPreview()
    {
        EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
    }

    private static void OnPlayModeStateChanged(PlayModeStateChange state)
    {
        switch (state)
        {
            case PlayModeStateChange.ExitingEditMode:
                CaptureSpawnConfiguration();
                break;
            case PlayModeStateChange.EnteredPlayMode:
                CreatePreviewPlayer();
                break;
            case PlayModeStateChange.EnteredEditMode:
                ClearSpawnConfiguration();
                break;
        }
    }

    private static void CaptureSpawnConfiguration()
    {
        Scene activeScene = SceneManager.GetActiveScene();
        if (activeScene.name != SceneName)
        {
            ClearSpawnConfiguration();
            return;
        }

        GameObject spawnPoint = GameObject.Find(SpawnPointName);
        if (spawnPoint == null || !spawnPoint.TryGetComponent(out PlayerSpawnPoint configuration))
        {
            Debug.LogError($"[StarterTownWalkPreview] '{SpawnPointName}' requires PlayerSpawnPoint.");
            ClearSpawnConfiguration();
            return;
        }

        SessionState.SetVector3(SpawnPositionKey, configuration.Position);
        SessionState.SetVector3(SpawnRotationKey, configuration.transform.eulerAngles);
        SessionState.SetFloat(FallThresholdKey, configuration.FallThresholdY);
        SessionState.SetBool(HasSpawnKey, true);
    }

    private static void CreatePreviewPlayer()
    {
        if (SceneManager.GetActiveScene().name != SceneName ||
            !SessionState.GetBool(HasSpawnKey, false) ||
            Object.FindFirstObjectByType<Client>() != null ||
            GameObject.Find(PreviewPlayerName) != null)
        {
            return;
        }

        DisableScaleReferenceRoot(SceneManager.GetActiveScene());

        GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(PlayerPrefabPath);
        if (prefab == null)
        {
            Debug.LogError($"[StarterTownWalkPreview] Player prefab was not found at '{PlayerPrefabPath}'.");
            return;
        }

        Vector3 spawnPosition = SessionState.GetVector3(SpawnPositionKey, Vector3.zero);
        Quaternion spawnRotation = Quaternion.Euler(SessionState.GetVector3(SpawnRotationKey, Vector3.zero));
        float fallThresholdY = SessionState.GetFloat(FallThresholdKey, PlayerFallRecovery.DefaultFallThresholdY);
        GameObject player = Object.Instantiate(prefab, spawnPosition, spawnRotation);
        player.name = PreviewPlayerName;

        if (player.TryGetComponent(out PlayerController playerController))
        {
            playerController.enabled = false;
        }

        if (player.GetComponent("UnityEngine.InputSystem.PlayerInput") is Behaviour playerInput)
        {
            playerInput.enabled = false;
        }

        if (!player.TryGetComponent(out PlayerMovement movement) || !movement.SnapToGround(GroundSnapDistance))
        {
            Debug.LogError($"[StarterTownWalkPreview] Could not find ground below '{SpawnPointName}'.");
            Object.Destroy(player);
            return;
        }

        OfflineDebugPlayerController controller = player.GetComponent<OfflineDebugPlayerController>();
        if (controller == null)
        {
            controller = player.AddComponent<OfflineDebugPlayerController>();
        }

        controller.Initialize(player.transform.position, fallThresholdY);
        ProceduralLocomotionAnimator.Install(player);
        BindCamera(player.transform);
    }

    private static void DisableScaleReferenceRoot(Scene scene)
    {
        foreach (Transform candidate in Resources.FindObjectsOfTypeAll<Transform>())
        {
            if (candidate.gameObject.scene != scene || candidate.name != ScaleReferenceRootName)
            {
                continue;
            }

            // 原寸比較用の既存プレイヤー群が入力や物理を処理しないよう、親ごと停止する。
            candidate.gameObject.SetActive(false);
            return;
        }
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

    private static void ClearSpawnConfiguration()
    {
        SessionState.EraseVector3(SpawnPositionKey);
        SessionState.EraseVector3(SpawnRotationKey);
        SessionState.EraseFloat(FallThresholdKey);
        SessionState.EraseBool(HasSpawnKey);
    }
}
