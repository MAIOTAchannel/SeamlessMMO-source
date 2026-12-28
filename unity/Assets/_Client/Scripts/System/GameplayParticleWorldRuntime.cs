using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>Resources の明示 profile からだけ、カメラ近傍の環境パーティクルを一定量ずつ発火する。</summary>
public sealed class GameplayParticleWorldRuntime : MonoBehaviour
{
    private const float TickSeconds = 0.15f;
    private const float MaxCameraDistance = 35f;
    private const int MaxEmitsPerTick = 5;

    private sealed class ResolvedEntry
    {
        public GameplayParticleSceneProfile.SceneProfileEntry Entry;
        public Transform Anchor;
        public int SceneHandle;
        public float NextAt;
    }

    private readonly List<ResolvedEntry> _resolved = new();
    private readonly List<ResolvedEntry> _due = new();
    private GameplayParticleSceneProfile[] _profiles;
    private float _nextTickAt;
    private Client _client;
    private float _nextClientResolveAt;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
#if UNITY_SERVER && !UNITY_EDITOR
        return;
#else
        if (Application.isBatchMode || FindFirstObjectByType<GameplayParticleWorldRuntime>() != null)
            return;
        DontDestroyOnLoad(new GameObject(nameof(GameplayParticleWorldRuntime)).AddComponent<GameplayParticleWorldRuntime>().gameObject);
#endif
    }

    private void Awake()
    {
        _profiles = Resources.LoadAll<GameplayParticleSceneProfile>("GameplayParticles");
        SceneManager.sceneLoaded += OnSceneLoaded;
        SceneManager.sceneUnloaded += OnSceneUnloaded;
        for (int index = 0; index < SceneManager.sceneCount; index++)
            ResolveScene(SceneManager.GetSceneAt(index));
    }

    private void OnDestroy()
    {
        SceneManager.sceneLoaded -= OnSceneLoaded;
        SceneManager.sceneUnloaded -= OnSceneUnloaded;
    }

    /// <summary>profile asset を再読込し、現在ロード済み scene の exact anchor を再解決します。</summary>
    public void ForceRescanProfiles()
    {
        _profiles = Resources.LoadAll<GameplayParticleSceneProfile>("GameplayParticles");
        _resolved.Clear();
        for (int index = 0; index < SceneManager.sceneCount; index++)
            ResolveScene(SceneManager.GetSceneAt(index));
    }

    private void Update()
    {
        if (Time.unscaledTime < _nextTickAt)
            return;
        _nextTickAt = Time.unscaledTime + TickSeconds;
        if (!IsGameplayClient())
            return;
        Camera camera = Camera.main;
        if (camera == null)
            return;

        _due.Clear();
        float maxDistanceSqr = MaxCameraDistance * MaxCameraDistance;
        foreach (ResolvedEntry resolved in _resolved)
        {
            if (resolved.Anchor == null || !resolved.Anchor.gameObject.activeInHierarchy ||
                !resolved.Anchor.gameObject.scene.isLoaded || Time.unscaledTime < resolved.NextAt)
                continue;
            Vector3 position = resolved.Anchor.TransformPoint(resolved.Entry.LocalPosition);
            if ((position - camera.transform.position).sqrMagnitude <= maxDistanceSqr)
                _due.Add(resolved);
        }
        _due.Sort((left, right) =>
        {
            float leftDistance = (left.Anchor.TransformPoint(left.Entry.LocalPosition) - camera.transform.position).sqrMagnitude;
            float rightDistance = (right.Anchor.TransformPoint(right.Entry.LocalPosition) - camera.transform.position).sqrMagnitude;
            return leftDistance.CompareTo(rightDistance);
        });

        int emitted = 0;
        foreach (ResolvedEntry resolved in _due)
        {
            if (emitted >= MaxEmitsPerTick)
                break;
            float interval = Mathf.Max(0.05f, resolved.Entry.IntervalSeconds);
            resolved.NextAt = Time.unscaledTime + interval;
            Vector3 normal = resolved.Anchor.TransformDirection(resolved.Entry.Normal);
            GameplayParticleRuntime.Emit(resolved.Entry.Kind,
                resolved.Anchor.TransformPoint(resolved.Entry.LocalPosition),
                normal.sqrMagnitude > 0.0001f ? normal.normalized : Vector3.up,
                Mathf.Max(0.01f, resolved.Entry.Scale));
            emitted++;
        }
    }

    private void OnSceneLoaded(Scene scene, LoadSceneMode mode) => ResolveScene(scene);

    private void OnSceneUnloaded(Scene scene) => _resolved.RemoveAll(entry => entry.SceneHandle == scene.handle);

    private void ResolveScene(Scene scene)
    {
        if (!scene.IsValid() || !scene.isLoaded || _profiles == null)
            return;
        foreach (GameplayParticleSceneProfile profile in _profiles)
        {
            if (profile?.Entries == null)
                continue;
            for (int index = 0; index < profile.Entries.Length; index++)
            {
                GameplayParticleSceneProfile.SceneProfileEntry entry = profile.Entries[index];
                if (entry == null || !string.Equals(entry.SceneName, scene.name, System.StringComparison.Ordinal) ||
                    string.IsNullOrWhiteSpace(entry.TransformPath))
                    continue;
                Transform anchor = FindExactPath(scene, entry.TransformPath);
                if (anchor == null || _resolved.Exists(existing => existing.SceneHandle == scene.handle &&
                    existing.Anchor == anchor && ReferenceEquals(existing.Entry, entry)))
                    continue;
                _resolved.Add(new ResolvedEntry
                {
                    Entry = entry,
                    Anchor = anchor,
                    SceneHandle = scene.handle,
                    // WHY: 同一フレームに profile 全件が鳴ると、密集した静的演出が一度に重くなる。
                    NextAt = Time.unscaledTime + (index % 7) * TickSeconds,
                });
            }
        }
    }

    internal static Transform FindExactPath(Scene scene, string transformPath)
    {
        if (!scene.IsValid() || string.IsNullOrWhiteSpace(transformPath))
            return null;
        string[] segments = transformPath.Split('/');
        GameObject root = null;
        foreach (GameObject candidate in scene.GetRootGameObjects())
        {
            if (candidate.name == segments[0])
            {
                root = candidate;
                break;
            }
        }
        if (root == null)
            return null;
        Transform current = root.transform;
        for (int index = 1; index < segments.Length; index++)
        {
            current = current.Find(segments[index]);
            if (current == null)
                return null;
        }
        return current;
    }

    private bool IsGameplayClient()
    {
        if ((_client == null || !_client.isActiveAndEnabled) && Time.unscaledTime >= _nextClientResolveAt)
        {
            _client = FindFirstObjectByType<Client>();
            _nextClientResolveAt = Time.unscaledTime + .5f;
        }
        return _client != null && _client.isActiveAndEnabled && !_client.TradeProofEnabled;
    }
}
