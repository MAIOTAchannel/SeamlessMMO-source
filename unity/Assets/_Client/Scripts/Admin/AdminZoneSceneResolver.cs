using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using LiteNetLib.Utils;
using NetworkPackets.Zone;
using Seamless.Admin;
using Seamless.WorldStreaming;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// Gateway が確定した zone binding に一致する表示シーンだけを、content-only 版として追加読み込みします。
/// ネットワーク root は最初の bootstrap scene に残すため、ゾーン移動で接続状態を作り直しません。
/// </summary>
public sealed class AdminZoneSceneResolver : MonoBehaviour, INetworkPacketHandler
{
    private Client _client;
    private Scene _bootstrapScene;
    private Scene _loadedContentScene;
    private AdminWorldSceneBindingPacket _pending;
    private string _sourceClientScene = string.Empty;
    private bool _bootstrapEnvironmentHidden;
    private bool _loading;
    private readonly List<GameObject> _bootstrapEnvironmentRoots = new();
    private readonly List<GameObject> _hiddenBootstrapRoots = new();
    private readonly Dictionary<string, AdminWorldZoneSpecificationDto> _embeddedZones = new(StringComparer.Ordinal);

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        Client client = FindFirstObjectByType<Client>();
        if (client != null && client.GetComponent<AdminZoneSceneResolver>() == null)
            client.gameObject.AddComponent<AdminZoneSceneResolver>();
    }

    private void Awake()
    {
        _client = GetComponent<Client>();
        _bootstrapScene = gameObject.scene;
        foreach (GameObject root in _bootstrapScene.GetRootGameObjects())
            if (root.activeSelf && !AdminSceneContentPolicy.ShouldKeepBootstrapRoot(root))
                _bootstrapEnvironmentRoots.Add(root);
        LoadEmbeddedZoneSpecifications();
        _client?.AddPacketHandler(this);
    }

    private void Start()
    {
        _client ??= FindFirstObjectByType<Client>();
        _client?.AddPacketHandler(this);
        if (_client != null)
            _client.ZoneBindingApplied += OnZoneBindingApplied;
    }

    private void OnDestroy()
    {
        if (_client != null)
            _client.ZoneBindingApplied -= OnZoneBindingApplied;
    }

    private void Update()
    {
        if (_client != null && !_client.IsConnected)
        {
            _pending = null;
            return;
        }
        TryApplyPending();
    }

    public void RegisterPacketHandlers(NetPacketProcessor processor)
    {
        processor.SubscribeReusable<AdminWorldSceneBindingPacket>(OnSceneBindingReceived);
    }

    private void OnSceneBindingReceived(AdminWorldSceneBindingPacket packet)
    {
        if (packet == null)
            return;
        _pending = new AdminWorldSceneBindingPacket
        {
            ZoneId = packet.ZoneId,
            ZoneName = packet.ZoneName,
            ClientScene = packet.ClientScene,
            BootLifecycleId = packet.BootLifecycleId,
        };
        TryApplyPending();
    }

    private void OnZoneBindingApplied(ZoneTransferredPacket _)
    {
        TryApplyPending();
    }

    private void TryApplyPending()
    {
        if (_loading || _pending == null || _client == null ||
            _pending.ZoneId != _client.CurrentZoneId ||
            !string.Equals(_pending.BootLifecycleId, _client.CurrentZoneBootLifecycleId, StringComparison.Ordinal))
            return;

        AdminWorldSceneCatalog catalog = Resources.Load<AdminWorldSceneCatalog>(AdminWorldSceneCatalog.ResourcePath);
        bool matchesEmbedded = _embeddedZones.TryGetValue(_pending.ZoneName, out AdminWorldZoneSpecificationDto specification) &&
            string.Equals(specification.ClientScene, _pending.ClientScene, StringComparison.Ordinal);
        if ((!matchesEmbedded && _embeddedZones.Count > 0) ||
            (!matchesEmbedded && (catalog == null || !catalog.IsApprovedClientScene(_pending.ClientScene))))
        {
            Debug.LogWarning("[AdminZoneSceneResolver] Gateway scene binding does not match the registered catalog.");
            _pending = null;
            return;
        }

        if (!matchesEmbedded)
            specification = new AdminWorldZoneSpecificationDto { ZoneName = _pending.ZoneName, ClientScene = _pending.ClientScene };

        string sourceScene = specification.ClientScene;
        int expectedZoneId = _pending.ZoneId;
        string expectedBootLifecycleId = _pending.BootLifecycleId;
        _pending = null;
        if (string.Equals(sourceScene, _sourceClientScene, StringComparison.Ordinal))
            return;
        WorldStreamingCatalog.TryGetManifestForBaseScene(_bootstrapScene.name, out WorldStreamingManifest bootstrapManifest);
        if (IsBootstrapWorldScene(_bootstrapScene.path, sourceScene, bootstrapManifest))
        {
            RestoreBootstrapEnvironment();
            if (_loadedContentScene.IsValid() && _loadedContentScene.isLoaded)
                SceneManager.UnloadSceneAsync(_loadedContentScene);
            _loadedContentScene = default;
            _sourceClientScene = sourceScene;
            return;
        }

        string contentScene = AdminSceneContentPolicy.ContentScenePath(sourceScene);
        if (string.IsNullOrWhiteSpace(contentScene) || !Application.CanStreamedLevelBeLoaded(contentScene))
        {
            Debug.LogWarning("[AdminZoneSceneResolver] Content scene is not included in this build.");
            return;
        }
        StartCoroutine(LoadContentScene(sourceScene, contentScene, expectedZoneId, expectedBootLifecycleId));
    }

    /// <summary>
    /// bootstrap シーンが sourceScene のワールドか。セル分割されたワールドは Base シーンから起動するので、
    /// Base のパスからマニフェストの元シーンを引き、同じシーンとして扱う。
    /// </summary>
    public static bool IsBootstrapWorldScene(string bootstrapScenePath, string sourceScene, WorldStreamingManifest bootstrapManifest)
    {
        if (string.Equals(bootstrapScenePath, sourceScene, StringComparison.Ordinal))
            return true;
        return bootstrapManifest != null &&
               string.Equals(bootstrapManifest.BaseScenePath, bootstrapScenePath, StringComparison.Ordinal) &&
               string.Equals(bootstrapManifest.SourceScenePath, sourceScene, StringComparison.Ordinal);
    }

    private IEnumerator LoadContentScene(string sourceScene, string contentScene, int expectedZoneId, string expectedBootLifecycleId)
    {
        _loading = true;
        AsyncOperation load = SceneManager.LoadSceneAsync(contentScene, LoadSceneMode.Additive);
        if (load == null)
        {
            _loading = false;
            yield break;
        }
        yield return load;

        Scene loaded = SceneManager.GetSceneByPath(contentScene);
        if (!loaded.IsValid() || !loaded.isLoaded)
        {
            _loading = false;
            yield break;
        }
        if (_client == null || !_client.IsConnected || _client.CurrentZoneId != expectedZoneId ||
            !string.Equals(_client.CurrentZoneBootLifecycleId, expectedBootLifecycleId, StringComparison.Ordinal))
        {
            SceneManager.UnloadSceneAsync(loaded);
            _loading = false;
            yield break;
        }

        if (!_bootstrapEnvironmentHidden)
        {
            foreach (GameObject root in _bootstrapEnvironmentRoots)
                if (root != null && root.activeSelf)
                {
                    root.SetActive(false);
                    _hiddenBootstrapRoots.Add(root);
                }
            _bootstrapEnvironmentHidden = true;
        }

        Scene prior = _loadedContentScene;
        _loadedContentScene = loaded;
        _sourceClientScene = sourceScene;
        if (prior.IsValid() && prior.isLoaded && prior.handle != loaded.handle)
            SceneManager.UnloadSceneAsync(prior);
        _loading = false;
    }

    private void RestoreBootstrapEnvironment()
    {
        if (!_bootstrapEnvironmentHidden)
            return;
        foreach (GameObject root in _hiddenBootstrapRoots)
            if (root != null)
                root.SetActive(true);
        _hiddenBootstrapRoots.Clear();
        _bootstrapEnvironmentHidden = false;
    }

    private void LoadEmbeddedZoneSpecifications()
    {
        string path = Path.Combine(Application.streamingAssetsPath, "AdminWorld", "world.json");
        if (!File.Exists(path))
            return;
        try
        {
            AdminWorldDocumentDto document = JsonUtility.FromJson<AdminWorldDocumentDto>(File.ReadAllText(path));
            if (!AdminContractValidation.IsWorldDocument(document, out _))
                return;
            foreach (AdminWorldZoneSpecificationDto zone in document.ZoneSpecifications)
                _embeddedZones[zone.ZoneName] = zone;
        }
        catch (Exception exception)
        {
            Debug.LogWarning($"[AdminZoneSceneResolver] Embedded world metadata could not be read: {exception.GetType().Name}");
        }
    }
}
