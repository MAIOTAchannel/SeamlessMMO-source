using UnityEngine;
using UnityEngine.Rendering;

// A shared mesh and material keep the ground contact cue inexpensive for crowds.
// The component remains serializable in server builds but has no server behaviour.
[DisallowMultipleComponent]
public sealed class ToonBlobShadow : MonoBehaviour
{
    [SerializeField] private Material shadowMaterial;
    [SerializeField] private LayerMask groundLayers = 1;
    [SerializeField, Min(0.05f)] private float radius = 0.45f;
    [SerializeField, Min(0.1f)] private float fadeHeight = 2f;
    [SerializeField, Range(0f, 1f)] private float opacity = 0.35f;
#if !UNITY_SERVER
    private static Mesh sharedMesh;
    private static RaycastHit[] hits = new RaycastHit[32];
    private static readonly int OpacityId = Shader.PropertyToID("_Opacity");
    private GameObject shadowObject;
    private MeshRenderer shadowRenderer;
    private MaterialPropertyBlock properties;
    private Collider[] characterColliders;

    private void OnEnable()
    {
        characterColliders = GetComponentsInChildren<Collider>(true);
        EnsureShadow();
    }

    private void OnDisable() { if (shadowObject) shadowObject.SetActive(false); }
    private void OnDestroy()
    {
        if (!shadowObject) return;
        if (Application.isPlaying) Destroy(shadowObject); else DestroyImmediate(shadowObject);
    }

    private void EnsureShadow()
    {
        if (!shadowMaterial || shadowObject) return;
        if (!sharedMesh)
        {
            sharedMesh = new Mesh { name = "Shared toon ground shadow", hideFlags = HideFlags.HideAndDontSave };
            sharedMesh.vertices = new[] { new Vector3(-1, 0, -1), new Vector3(1, 0, -1), new Vector3(1, 0, 1), new Vector3(-1, 0, 1) };
            sharedMesh.uv = new[] { Vector2.zero, Vector2.right, Vector2.one, Vector2.up };
            sharedMesh.triangles = new[] { 0, 2, 1, 0, 3, 2 };
            sharedMesh.RecalculateBounds();
        }
        shadowObject = new GameObject("Toon ground shadow") { hideFlags = HideFlags.DontSave, layer = gameObject.layer };
        shadowObject.transform.SetParent(transform, false);
        shadowObject.AddComponent<MeshFilter>().sharedMesh = sharedMesh;
        shadowRenderer = shadowObject.AddComponent<MeshRenderer>();
        shadowRenderer.sharedMaterial = shadowMaterial;
        shadowRenderer.shadowCastingMode = ShadowCastingMode.Off;
        shadowRenderer.receiveShadows = false;
        shadowRenderer.lightProbeUsage = LightProbeUsage.Off;
        shadowRenderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
        properties = new MaterialPropertyBlock();
    }

    private void LateUpdate()
    {
        EnsureShadow();
        if (!shadowObject) return;
        float bottom = transform.position.y;
        bool hasBounds = false;
        foreach (Collider c in characterColliders)
        {
            if (!c || !c.enabled || c.isTrigger || !c.gameObject.activeInHierarchy) continue;
            bottom = hasBounds ? Mathf.Min(bottom, c.bounds.min.y) : c.bounds.min.y;
            hasBounds = true;
        }
        Vector3 start = new Vector3(transform.position.x, bottom + 0.25f, transform.position.z);
        // Exclude the configured character layer before the physics query.
        int playerLayer = LayerMask.NameToLayer("Player");
        int mask = groundLayers.value & Physics.DefaultRaycastLayers;
        if (playerLayer >= 0) mask &= ~(1 << playerLayer);
        if (gameObject.layer != 0) mask &= ~(1 << gameObject.layer);
        int count;
        RaycastHit[] results;
        while (true)
        {
            count = Physics.RaycastNonAlloc(start, Vector3.down, hits, fadeHeight + 0.25f, mask, QueryTriggerInteraction.Ignore);
            if (count < hits.Length) { results = hits; break; }
            if (hits.Length >= 1024) { results = Physics.RaycastAll(start, Vector3.down, fadeHeight + 0.25f, mask, QueryTriggerInteraction.Ignore); count = results.Length; break; }
            System.Array.Resize(ref hits, hits.Length * 2);
        }
        float nearest = float.PositiveInfinity;
        RaycastHit ground = default;
        for (int i = 0; i < count; i++)
        {
            Collider hit = results[i].collider;
            if (!hit || hit.transform == transform || hit.transform.IsChildOf(transform) ||
                hit.GetComponentInParent<ToonBlobShadow>() || results[i].normal.y < 0.3f || results[i].distance >= nearest) continue;
            nearest = results[i].distance;
            ground = results[i];
        }
        if (float.IsPositiveInfinity(nearest)) { shadowObject.SetActive(false); return; }
        float height = Mathf.Max(0f, start.y - 0.25f - ground.point.y);
        float fade = 1f - Mathf.Clamp01(height / fadeHeight);
        shadowObject.SetActive(fade > 0f);
        shadowObject.transform.SetPositionAndRotation(ground.point + ground.normal * 0.015f, Quaternion.FromToRotation(Vector3.up, ground.normal));
        float size = radius * Mathf.Lerp(0.5f, 1f, fade);
        Vector3 scale = transform.lossyScale;
        shadowObject.transform.localScale = new Vector3(size / Mathf.Max(Mathf.Abs(scale.x), 0.001f), 1f / Mathf.Max(Mathf.Abs(scale.y), 0.001f), size / Mathf.Max(Mathf.Abs(scale.z), 0.001f));
        properties.SetFloat(OpacityId, opacity * fade);
        shadowRenderer.SetPropertyBlock(properties);
    }
#endif
}
