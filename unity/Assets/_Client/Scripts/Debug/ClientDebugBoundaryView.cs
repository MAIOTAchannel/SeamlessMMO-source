using System;
using System.Collections.Generic;
using System.IO;
using Seamless.Networking;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>Client-only lines: no colliders, network requests or authority changes.</summary>
public sealed class ClientDebugBoundaryView : MonoBehaviour
{
    private static readonly int[] BoxPath = { 0, 1, 3, 2, 0, 4, 5, 1, 5, 7, 3, 7, 6, 2, 6, 4 };
    private readonly List<GameObject> _lines = new List<GameObject>();
    private ClientDebugBoundaryCatalog _catalog;
    private Material _material;
    private Client _client;
    private float _nextRefresh;
    private bool _visible;
    private int _usedLines;
    public string Status { get; private set; } = "境界: OFF (F7)";
    public bool Visible
    {
        get => _visible;
        set { if (_visible == value) return; _visible = value; _nextRefresh = 0; if (!value) { Clear(); Status = "境界: OFF (F7)"; } }
    }

    private void Update()
    {
        if (!_visible || Time.unscaledTime < _nextRefresh) return;
        _nextRefresh = Time.unscaledTime + 0.5f;
        Rebuild();
    }

    private void LateUpdate()
    {
        // A binding can move the debug host root. World-space vertices are updated independently.
        if (!_visible || _client == null) return;
        var frame = _client.GetComponent<ClientZoneCoordinateFrame>();
        int generation = frame != null ? frame.Generation : 0;
        if (generation != _generation) { _generation = generation; Rebuild(); }
    }
    private int _generation;

    public static bool TryProject(Vector3 authored, ZoneCoordinateFrame frame, out Vector3 local)
    {
        local = default;
        if (!new ZoneCoordinateFrame(0, 0, 0).TryTranslateTo(frame, authored.x, authored.y, authored.z, out float x, out float y, out float z)) return false;
        local = new Vector3(x, y, z);
        return true;
    }

    private void Rebuild()
    {
        Clear();
        if (_catalog == null)
        {
#if UNITY_EDITOR
            _catalog = UnityEditor.AssetDatabase.LoadAssetAtPath<ClientDebugBoundaryCatalog>(ClientDebugBoundaryCatalog.AssetPath);
#else
            _catalog = ClientDebugBoundaryCatalogLink.Instance != null ? ClientDebugBoundaryCatalogLink.Instance.Catalog : null;
#endif
        }
        if (_catalog == null) { Status = "境界: 設定未生成 (Tools/Seamless MMO/Debug/Rebuild Boundary Catalog)"; return; }
        if (_material == null)
        {
            Shader shader = Resources.Load<Shader>("Debug/ClientDebugLine");
            if (shader == null) { Status = "境界: 描画シェーダーなし"; return; }
            _material = new Material(shader);
        }
        if (_client == null) _client = FindFirstObjectByType<Client>();
        var frame = new ZoneCoordinateFrame(0, 0, 0);
        var coordinates = _client != null ? _client.GetComponent<ClientZoneCoordinateFrame>() : null;
        if (coordinates != null && coordinates.TryGetCurrentFrame(out var current)) frame = current;
        var player = _client != null ? NetworkEntityManager.GetEntity(_client.LocalEntityId) : null;
        Vector3? focus = player != null ? player.transform.position : Camera.main != null ? Camera.main.transform.position : (Vector3?)null;
        int shown = 0;
        string nearest = string.Empty;
        float nearestDistance = float.MaxValue;
        foreach (var boundary in _catalog.Boundaries)
        {
            if (boundary == null || boundary.Corners == null || boundary.Corners.Length != 8 || !IsLoaded(boundary.ClientScene)) continue;
            if (!TryProject(boundary.Center, frame, out Vector3 center)) continue;
            var corners = new Vector3[8];
            bool valid = true;
            for (int i = 0; i < 8; i++)
            {
                if (!TryProject(boundary.Corners[i], frame, out corners[i])) { valid = false; break; }
                if (boundary.InfiniteHeight) corners[i].y = (focus?.y ?? 0) + ((i & 2) == 0 ? 0.15f : 6f);
            }
            if (!valid) continue;
            var bounds = new Bounds(corners[0], Vector3.zero);
            foreach (Vector3 corner in corners) bounds.Encapsulate(corner);
            if (boundary.InfiniteHeight) center.y = (focus?.y ?? 0) + 1;
            float distance = focus.HasValue ? Mathf.Sqrt(bounds.SqrDistance(focus.Value)) : 0;
            if (distance < nearestDistance) { nearestDistance = distance; nearest = Path.GetFileNameWithoutExtension(boundary.ServerScene) + " → " + boundary.TargetZone; }
            if (distance > 300 || shown >= 128) continue;
            var points = new Vector3[BoxPath.Length];
            for (int i = 0; i < points.Length; i++) points[i] = corners[BoxPath[i]];
            Color color = Color.HSVToRGB((shown * 0.19f) % 1f, 0.65f, 1);
            Draw(points, color);
            Vector3 direction = boundary.ExitDirection.normalized;
            if (direction.sqrMagnitude > 0.01f)
            {
                if (boundary.InfiniteHeight && focus.HasValue)
                {
                    center = bounds.ClosestPoint(focus.Value);
                    center.y = focus.Value.y + 1;
                }
                Vector3 tip = center + direction * 5;
                Vector3 side = Vector3.Cross(direction, Vector3.up).normalized;
                if (side.sqrMagnitude < 0.01f) side = Vector3.right;
                Draw(new[] { center, tip, tip - direction + side, tip, tip - direction - side }, color);
            }
            shown++;
        }
        Status = $"境界: ON / {shown}領域 (300m以内、最大128)\nサーバー設定の写し・矢印=転送方向 / 稼働状態未照合\n{(nearest.Length > 0 ? nearest : "このシーンの境界設定なし")}";
    }

    private static bool IsLoaded(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        string content = AdminSceneContentPolicy.ContentScenePath(path);
        bool contentLoaded = SceneManager.GetSceneByPath(content).isLoaded;
        if (contentLoaded) return true;
        // Content loading hides the bootstrap environment without unloading its scene.
        for (int i = 0; i < SceneManager.sceneCount; i++)
            if (SceneManager.GetSceneAt(i).isLoaded && SceneManager.GetSceneAt(i).path.StartsWith(AdminSceneContentPolicy.GeneratedFolder + "/", StringComparison.Ordinal))
                return false;
        if (SceneManager.GetSceneByPath(path).isLoaded) return true;
        var manifest = Seamless.WorldStreaming.WorldStreamingCatalog.LoadManifest(Path.GetFileNameWithoutExtension(path));
        return manifest != null && string.Equals(manifest.SourceScenePath, path, StringComparison.Ordinal) &&
               !string.IsNullOrEmpty(manifest.BaseScenePath) && SceneManager.GetSceneByPath(manifest.BaseScenePath).isLoaded;
    }

    private void Draw(Vector3[] points, Color color)
    {
        GameObject host;
        LineRenderer line;
        if (_usedLines < _lines.Count)
        {
            host = _lines[_usedLines];
            line = host.GetComponent<LineRenderer>();
        }
        else
        {
            host = new GameObject("DebugBoundary");
            host.transform.SetParent(transform, false);
            line = host.AddComponent<LineRenderer>();
            _lines.Add(host);
        }
        _usedLines++;
        host.SetActive(true);
        line.sharedMaterial = _material;
        line.useWorldSpace = true;
        line.widthMultiplier = 0.12f;
        line.startColor = line.endColor = color;
        line.positionCount = points.Length;
        line.SetPositions(points);
        line.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        line.receiveShadows = false;
    }

    private void Clear() { foreach (var line in _lines) if (line != null) line.SetActive(false); _usedLines = 0; }
    private void OnDisable() { Clear(); }
    private void OnDestroy() { Clear(); if (_material != null) Destroy(_material); }
}
