using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>3D 水環境音の種別。小川・池は Stream、街の噴水などのコンパクトな水盤は Fountain として扱う。</summary>
public enum GameplayAudioWaterKind
{
    Stream,
    Fountain,
}

/// <summary>
/// GameplayAudioSurfaceCatalog で Water に紐づくメッシュをシーンから自動検出し、
/// 3D 空間環境音の最近接点追跡と、水深を考慮した浅瀬歩行（浸水）判定を行うランタイムレジストリ。
/// オブジェクト名やマテリアル名の推測は一切行わない。
/// </summary>
public static class GameplayAudioWaterField
{
    /// <summary>水面よりこの高さ以内なら足首の浅瀬とみなし、上空の橋（1.5m 以上）と明確に分離する。</summary>
    public const float SubmersionAboveSurfaceTolerance = 0.12f;

    /// <summary>水面からこの深さまでを水底とみなす。地下空間の誤検出を防ぐ。</summary>
    public const float SubmersionMaxDepth = 2.50f;

    /// <summary>水平サイズがこの値以下の水盤（街の噴水など）を Fountain、それ以上を Stream として分類する。</summary>
    public const float FountainMaxHorizontalExtent = 8.0f;

    private struct WaterTriangle
    {
        public Vector3 A;
        public Vector3 B;
        public Vector3 C;
        public float MinX;
        public float MaxX;
        public float MinZ;
        public float MaxZ;
    }

    private sealed class WaterBody
    {
        public GameplayAudioWaterKind Kind;
        public Bounds WorldBounds;
        public WaterTriangle[] Triangles;
    }

    private static readonly Dictionary<int, List<WaterBody>> BodiesBySceneHandle = new();
    private static readonly List<MeshRenderer> RendererBuffer = new();
    private static readonly List<WaterTriangle> TriangleBuffer = new();

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStaticState()
    {
        BodiesBySceneHandle.Clear();
    }

    /// <summary>指定シーンから Water マテリアル参照を持つ読み取り可能メッシュを登録する。</summary>
    public static int RegisterScene(Scene scene, GameplayAudioSurfaceCatalog catalogOverride = null)
    {
        if (!scene.IsValid() || !scene.isLoaded)
            return 0;

        GameplayAudioSurfaceCatalog catalog = catalogOverride != null ? catalogOverride : GameplayAudioSurfaceCatalog.Load();
        if (catalog == null)
        {
            BodiesBySceneHandle.Remove(scene.handle);
            return 0;
        }

        List<WaterBody> bodies = new();
        GameObject[] roots = scene.GetRootGameObjects();
        for (int rootIndex = 0; rootIndex < roots.Length; rootIndex++)
        {
            GameObject root = roots[rootIndex];
            if (root == null)
                continue;
            RendererBuffer.Clear();
            root.GetComponentsInChildren(includeInactive: false, RendererBuffer);
            for (int rIndex = 0; rIndex < RendererBuffer.Count; rIndex++)
            {
                MeshRenderer renderer = RendererBuffer[rIndex];
                if (renderer == null || !renderer.enabled || !HasWaterMaterial(catalog, renderer))
                    continue;
                if (!TryBuildWaterBody(renderer, out WaterBody body))
                    continue;
                bodies.Add(body);
            }
        }
        RendererBuffer.Clear();

        if (bodies.Count > 0)
            BodiesBySceneHandle[scene.handle] = bodies;
        else
            BodiesBySceneHandle.Remove(scene.handle);

        return bodies.Count;
    }

    /// <summary>シーン解放時に登録済み水面データを破棄する。</summary>
    public static void UnregisterScene(Scene scene)
    {
        if (!scene.IsValid())
            return;
        BodiesBySceneHandle.Remove(scene.handle);
    }

    public static bool HasWater(Scene scene) =>
        scene.IsValid() && BodiesBySceneHandle.TryGetValue(scene.handle, out List<WaterBody> bodies) && bodies.Count > 0;

    /// <summary>
    /// 指定座標が水面メッシュの XZ 範囲内にあり、かつ水面付近〜水底（橋の上は除外）にあるかを判定する。
    /// </summary>
    public static bool IsPointSubmergedInWater(Scene scene, Vector3 point)
    {
        if (!scene.IsValid() || !BodiesBySceneHandle.TryGetValue(scene.handle, out List<WaterBody> bodies))
            return false;
        if (!float.IsFinite(point.x) || !float.IsFinite(point.y) || !float.IsFinite(point.z))
            return false;

        for (int bodyIndex = 0; bodyIndex < bodies.Count; bodyIndex++)
        {
            WaterBody body = bodies[bodyIndex];
            Bounds bounds = body.WorldBounds;
            if (point.x < bounds.min.x || point.x > bounds.max.x ||
                point.z < bounds.min.z || point.z > bounds.max.z ||
                point.y > bounds.max.y + SubmersionAboveSurfaceTolerance ||
                point.y < bounds.min.y - SubmersionMaxDepth)
                continue;

            WaterTriangle[] triangles = body.Triangles;
            for (int triIndex = 0; triIndex < triangles.Length; triIndex++)
            {
                WaterTriangle tri = triangles[triIndex];
                if (point.x < tri.MinX || point.x > tri.MaxX ||
                    point.z < tri.MinZ || point.z > tri.MaxZ)
                    continue;

                if (TrySampleTriangleSurfaceY(point.x, point.z, tri.A, tri.B, tri.C, out float surfaceY) &&
                    IsHeightSubmergedInWater(point.y, surfaceY))
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 指定種別（Stream / Fountain）の水面メッシュ群から、queryPoint に最も近い 3D 表面座標と距離を求める。
    /// </summary>
    public static bool TryFindClosestPoint(
        Scene scene,
        Vector3 queryPoint,
        GameplayAudioWaterKind kind,
        float maxSearchDistance,
        out Vector3 closestPoint,
        out float closestDistance)
    {
        closestPoint = default;
        closestDistance = float.PositiveInfinity;
        if (!scene.IsValid() || !BodiesBySceneHandle.TryGetValue(scene.handle, out List<WaterBody> bodies))
            return false;

        float maxDist = Mathf.Max(0.01f, maxSearchDistance);
        float bestSqrDistance = maxDist * maxDist;
        bool found = false;

        for (int bodyIndex = 0; bodyIndex < bodies.Count; bodyIndex++)
        {
            WaterBody body = bodies[bodyIndex];
            if (body.Kind != kind)
                continue;
            if (body.WorldBounds.SqrDistance(queryPoint) >= bestSqrDistance)
                continue;

            WaterTriangle[] triangles = body.Triangles;
            for (int triIndex = 0; triIndex < triangles.Length; triIndex++)
            {
                WaterTriangle tri = triangles[triIndex];
                Vector3 candidate = ClosestPointOnTriangle(queryPoint, tri.A, tri.B, tri.C);
                float sqrDistance = (candidate - queryPoint).sqrMagnitude;
                if (sqrDistance < bestSqrDistance)
                {
                    bestSqrDistance = sqrDistance;
                    closestPoint = candidate;
                    found = true;
                }
            }
        }

        if (found)
            closestDistance = Mathf.Sqrt(bestSqrDistance);
        return found;
    }

    /// <summary>水盤の水平サイズから噴水（Fountain）か小川・池（Stream）かを分類する pure helper。</summary>
    public static bool IsCompactFountainBounds(Bounds worldBounds) =>
        Mathf.Max(worldBounds.size.x, worldBounds.size.z) <= FountainMaxHorizontalExtent;

    /// <summary>接地高さが水面基準で浸水範囲内（浅瀬〜水底、かつ橋上を除外）にあるかを返す pure helper。</summary>
    public static bool IsHeightSubmergedInWater(float pointY, float waterSurfaceY) =>
        float.IsFinite(pointY) && float.IsFinite(waterSurfaceY) &&
        pointY <= waterSurfaceY + SubmersionAboveSurfaceTolerance &&
        pointY >= waterSurfaceY - SubmersionMaxDepth;

    /// <summary>XZ 平面上で点 (px, pz) が三角形内に含まれるとき、補間した水面 Y を返す pure helper。</summary>
    public static bool TrySampleTriangleSurfaceY(
        float px,
        float pz,
        Vector3 a,
        Vector3 b,
        Vector3 c,
        out float surfaceY)
    {
        float v0x = c.x - a.x;
        float v0z = c.z - a.z;
        float v1x = b.x - a.x;
        float v1z = b.z - a.z;
        float v2x = px - a.x;
        float v2z = pz - a.z;

        float dot00 = v0x * v0x + v0z * v0z;
        float dot01 = v0x * v1x + v0z * v1z;
        float dot02 = v0x * v2x + v0z * v2z;
        float dot11 = v1x * v1x + v1z * v1z;
        float dot12 = v1x * v2x + v1z * v2z;

        float denom = dot00 * dot11 - dot01 * dot01;
        if (Mathf.Abs(denom) <= 1e-8f)
        {
            surfaceY = 0f;
            return false;
        }

        float invDenom = 1f / denom;
        float v = (dot11 * dot02 - dot01 * dot12) * invDenom;
        float u = (dot00 * dot12 - dot01 * dot02) * invDenom;
        const float edgeEpsilon = -1e-4f;
        if (u >= edgeEpsilon && v >= edgeEpsilon && (u + v) <= 1f - edgeEpsilon)
        {
            float w = 1f - u - v;
            surfaceY = w * a.y + u * b.y + v * c.y;
            return true;
        }

        surfaceY = 0f;
        return false;
    }

    /// <summary>水面までの距離から滑らかな 0..1 ゲイン係数を計算する pure helper（途切れやポップを防ぐ）。</summary>
    public static float ComputeWaterProximityGain(float distance, float nearDistance, float farDistance)
    {
        if (!float.IsFinite(distance) || farDistance <= nearDistance)
            return 0f;
        if (distance <= nearDistance)
            return 1f;
        if (distance >= farDistance)
            return 0f;
        float t = 1f - Mathf.InverseLerp(nearDistance, farDistance, distance);
        return t * t * (3f - 2f * t);
    }

    /// <summary>3D 空間上の点 p から三角形 (a, b, c) 上の最近接点を求める（Ericson の Voronoi 領域法）。</summary>
    public static Vector3 ClosestPointOnTriangle(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
    {
        Vector3 ab = b - a;
        Vector3 ac = c - a;
        Vector3 ap = p - a;
        float d1 = Vector3.Dot(ab, ap);
        float d2 = Vector3.Dot(ac, ap);
        if (d1 <= 0f && d2 <= 0f)
            return a;

        Vector3 bp = p - b;
        float d3 = Vector3.Dot(ab, bp);
        float d4 = Vector3.Dot(ac, bp);
        if (d3 >= 0f && d4 <= d3)
            return b;

        float vc = d1 * d4 - d3 * d2;
        if (vc <= 0f && d1 >= 0f && d3 <= 0f)
        {
            float v = d1 / (d1 - d3);
            return a + ab * v;
        }

        Vector3 cp = p - c;
        float d5 = Vector3.Dot(ab, cp);
        float d6 = Vector3.Dot(ac, cp);
        if (d6 >= 0f && d5 <= d6)
            return c;

        float vb = d5 * d2 - d1 * d6;
        if (vb <= 0f && d2 >= 0f && d6 <= 0f)
        {
            float w = d2 / (d2 - d6);
            return a + ac * w;
        }

        float va = d3 * d6 - d5 * d4;
        if (va <= 0f && (d4 - d3) >= 0f && (d5 - d6) >= 0f)
        {
            float w = (d4 - d3) / ((d4 - d3) + (d5 - d6));
            return b + (c - b) * w;
        }

        float denom = 1f / (va + vb + vc);
        float vCoord = vb * denom;
        float wCoord = vc * denom;
        return a + ab * vCoord + ac * wCoord;
    }

    private static bool HasWaterMaterial(GameplayAudioSurfaceCatalog catalog, MeshRenderer renderer)
    {
        Material[] materials = renderer.sharedMaterials;
        if (materials == null)
            return false;
        for (int index = 0; index < materials.Length; index++)
            if (catalog.ResolveMaterial(materials[index]) == GameplayAudioFootstepSurface.Water)
                return true;
        return false;
    }

    private static bool TryBuildWaterBody(MeshRenderer renderer, out WaterBody body)
    {
        body = null;
        MeshFilter filter = renderer.GetComponent<MeshFilter>();
        Mesh mesh = filter != null ? filter.sharedMesh : null;
        if (mesh == null || !mesh.isReadable || mesh.vertexCount == 0)
            return false;

        Vector3[] localVertices = mesh.vertices;
        int[] indices = mesh.triangles;
        if (localVertices == null || indices == null || indices.Length < 3)
            return false;

        Matrix4x4 localToWorld = renderer.transform.localToWorldMatrix;
        Vector3[] worldVertices = new Vector3[localVertices.Length];
        for (int i = 0; i < localVertices.Length; i++)
            worldVertices[i] = localToWorld.MultiplyPoint3x4(localVertices[i]);

        TriangleBuffer.Clear();
        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            Vector3 a = worldVertices[indices[i]];
            Vector3 b = worldVertices[indices[i + 1]];
            Vector3 c = worldVertices[indices[i + 2]];
            if (Vector3.Cross(b - a, c - a).sqrMagnitude <= 1e-8f)
                continue;

            TriangleBuffer.Add(new WaterTriangle
            {
                A = a,
                B = b,
                C = c,
                MinX = Mathf.Min(a.x, Mathf.Min(b.x, c.x)) - 0.01f,
                MaxX = Mathf.Max(a.x, Mathf.Max(b.x, c.x)) + 0.01f,
                MinZ = Mathf.Min(a.z, Mathf.Min(b.z, c.z)) - 0.01f,
                MaxZ = Mathf.Max(a.z, Mathf.Max(b.z, c.z)) + 0.01f,
            });
        }

        if (TriangleBuffer.Count == 0)
            return false;

        Bounds worldBounds = renderer.bounds;
        body = new WaterBody
        {
            Kind = IsCompactFountainBounds(worldBounds)
                ? GameplayAudioWaterKind.Fountain
                : GameplayAudioWaterKind.Stream,
            WorldBounds = worldBounds,
            Triangles = TriangleBuffer.ToArray(),
        };
        TriangleBuffer.Clear();
        return true;
    }
}
