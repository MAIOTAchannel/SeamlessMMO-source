using NetworkPackets.Combat;
using UnityEngine;

/// <summary>守護者の予兆を扇形に近い前方 marker、収縮 motion、短い warning 音で提示します。</summary>
public sealed class GuardianTelegraphPresenter : MonoBehaviour
{
    private GuardianTelegraphStartPacket _packet;
    private GameObject _shape;
    private AudioSource _audio;
    private Material _material;
    private Mesh _mesh;
    private float _localDeadline;

    public static GuardianTelegraphPresenter Ensure(GameObject entity)
    {
        if (entity == null)
            return null;
        return entity.TryGetComponent(out GuardianTelegraphPresenter presenter)
            ? presenter
            : entity.AddComponent<GuardianTelegraphPresenter>();
    }

    public void Begin(GuardianTelegraphStartPacket packet)
    {
        _packet = packet;
        _localDeadline = GuardianTelegraphTimeline.ToClientDeadline(Time.unscaledTime, packet.RemainingSeconds);
        EnsureVisual();
        ResetWorldMeshTransform();
        _shape.SetActive(true);
        if (_audio != null && !_audio.isPlaying)
        {
            AudioClip catalogClip = GameplayAudioCatalog.Load()?.GuardianTelegraph;
            if (catalogClip != null && _audio.clip != catalogClip)
                _audio.clip = catalogClip;
            ClientSettingsService settings = ClientSettingsService.Instance;
            _audio.volume = GameplayAudioEmitter.ResolveSoundEffectVolume(0.78f, settings != null ? settings.Settings : null);
            if (_audio.volume > 0f && !AudioListener.pause && AudioListener.volume > 0f)
            {
                _audio.pitch = Random.Range(0.96f, 1.04f);
                _audio.Play();
                GameplayAudioWorldRuntime.NotifyCombatPlayback(transform.position);
                GameplayBgmRuntime.NotifyCombatActivity(transform.position);
            }
        }
    }

    public void Stop()
    {
        _packet = null;
        if (_shape != null)
            _shape.SetActive(false);
        if (_audio != null)
            _audio.Stop();
    }

    private void Update()
    {
        if (_packet == null)
            return;

        float duration = Mathf.Max(0.01f, _packet.DurationSeconds);
        float progress = 1f - Mathf.Clamp01((_localDeadline - Time.unscaledTime) / duration);
        if (progress >= 1f)
        {
            Stop();
            return;
        }

        Vector3 direction = new(_packet.DirectionX, 0f, _packet.DirectionZ);
        if (direction.sqrMagnitude <= 0.0001f)
            direction = Vector3.forward;
        direction.Normalize();
        Vector3 origin = new(_packet.OriginX, _packet.OriginY, _packet.OriginZ);
        float pulse = 1f + Mathf.Sin(progress * Mathf.PI * 6f) * 0.12f;
        UpdateWorldCone(origin, direction, _packet.Range * pulse, _packet.HalfAngleDegrees);
    }

    private void EnsureVisual()
    {
        if (_shape != null)
            return;

        _shape = new GameObject("GuardianTelegraphShape");
        _shape.name = "GuardianTelegraphShape";
        // entity の parent scale を継承しない。mesh vertex を絶対 world 座標で更新する。
        _shape.transform.SetParent(null, worldPositionStays: false);
        _mesh = new Mesh { name = "GuardianTelegraphWorldCone" };
        _shape.AddComponent<MeshFilter>().sharedMesh = _mesh;
        Renderer renderer = _shape.AddComponent<MeshRenderer>();
        Shader shader = Shader.Find("Universal Render Pipeline/Unlit") ?? Shader.Find("Unlit/Color");
        if (renderer != null && shader != null)
        {
            _material = new Material(shader) { color = new Color(1f, 0.36f, 0.05f, 0.72f) };
            renderer.material = _material;
        }

        GameplayAudioCatalog catalog = GameplayAudioCatalog.Load();
        _audio = gameObject.AddComponent<AudioSource>();
        _audio.playOnAwake = false;
        _audio.spatialBlend = 1f;
        _audio.dopplerLevel = 0f;
        _audio.minDistance = 8f;
        _audio.maxDistance = 30f;
        _audio.rolloffMode = AudioRolloffMode.Logarithmic;
        _audio.priority = 48;
        _audio.volume = 0.78f;
        _audio.loop = false;
        _audio.outputAudioMixerGroup = catalog?.CombatMixerGroup;
        _audio.clip = catalog?.GuardianTelegraph != null ? catalog.GuardianTelegraph : CreateWarningClip();
        GameplayAudioSpatialSource.Configure(_audio);
        ClientAudioCategory.Ensure(_audio.gameObject, ClientAudioCategory.Kind.SoundEffect);
        ClientSettingsService settings = ClientSettingsService.Instance;
        if (settings != null)
            settings.RegisterDynamicAudioSource(_audio, 0.78f);
        _shape.SetActive(false);
    }

    private void UpdateWorldCone(Vector3 origin, Vector3 direction, float range, float halfAngle)
    {
        ResetWorldMeshTransform();
        Vector3[] vertices = BuildWorldConeVertices(origin + Vector3.up * 0.04f, direction, range, halfAngle, 18);
        int[] triangles = new int[(vertices.Length - 2) * 3];
        for (int i = 0; i < vertices.Length - 2; i++)
        {
            triangles[i * 3] = 0;
            triangles[i * 3 + 1] = i + 1;
            triangles[i * 3 + 2] = i + 2;
        }
        _mesh.Clear();
        _mesh.vertices = vertices;
        _mesh.triangles = triangles;
        _mesh.RecalculateBounds();
    }

    /// <summary>
    /// 予兆 mesh は頂点を絶対 world 座標で持つ。root の座標 frame 移動を打ち消して、頂点へ二重の差分を
    /// 加えない。scale も親を持たない world mesh の既定値へ戻す。
    /// </summary>
    public void ApplyCoordinateTranslation(Vector3 translation)
    {
        ResetWorldMeshTransform();
    }

    private void ResetWorldMeshTransform()
    {
        if (_shape == null)
            return;

        _shape.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
        _shape.transform.localScale = Vector3.one;
    }

    public static Vector3[] BuildWorldConeVertices(Vector3 origin, Vector3 direction, float range, float halfAngleDegrees, int segments)
    {
        segments = Mathf.Max(2, segments);
        direction.y = 0f;
        if (direction.sqrMagnitude < 0.0001f) direction = Vector3.forward;
        direction.Normalize();
        var vertices = new Vector3[segments + 2];
        vertices[0] = origin;
        for (int i = 0; i <= segments; i++)
        {
            float angle = Mathf.Lerp(-halfAngleDegrees, halfAngleDegrees, i / (float)segments);
            vertices[i + 1] = origin + Quaternion.AngleAxis(angle, Vector3.up) * direction * range;
        }
        return vertices;
    }

    private static AudioClip CreateWarningClip()
    {
        const int sampleRate = 22050;
        const int sampleCount = sampleRate / 7;
        var samples = new float[sampleCount];
        for (int i = 0; i < samples.Length; i++)
        {
            float envelope = 1f - i / (float)samples.Length;
            samples[i] = Mathf.Sin(i * Mathf.PI * 2f * 440f / sampleRate) * envelope * 0.16f;
        }
        AudioClip clip = AudioClip.Create("GuardianTelegraphWarning", sampleCount, 1, sampleRate, false);
        clip.SetData(samples, 0);
        return clip;
    }

    private void OnDestroy()
    {
        if (_material != null)
            Destroy(_material);
        if (_mesh != null)
            Destroy(_mesh);
        if (_shape != null)
            Destroy(_shape);
    }
}
