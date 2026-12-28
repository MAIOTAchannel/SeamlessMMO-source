using UnityEngine;

/// <summary>モデル固有のアニメーションと音を、サーバー確定済みの戦闘通知へ接続します。</summary>
[DisallowMultipleComponent]
public sealed class EnemyCreaturePresentation : MonoBehaviour
{
    private const float TeleportDistance = 3f;
    private const float MinimumFacingSpeed = .15f;
    private const float SpawnSuppressAfterLevelLoadSeconds = 1.5f;
    private const float GlobalSpawnAudioCooldownSeconds = 0.35f;
    private static readonly int SpeedId = Animator.StringToHash("Speed");
    private static readonly int AttackId = Animator.StringToHash("Attack");
    private static readonly int AttackStateId = Animator.StringToHash("Base Layer.Attack");
    private static readonly int DeadId = Animator.StringToHash("Dead");
    private static readonly int SpawnId = Animator.StringToHash("Spawn");
    private static float _lastGlobalSpawnAudioAt = float.NegativeInfinity;

    [SerializeField] private EnemyDefinition definition;
    [SerializeField] private Animator animator;
    [SerializeField] private EnemyCreatureAudioProfile audioProfile;
    [SerializeField, Min(.01f)] private float moveSpeedToAnimatorSpeed = .45f;

    private AudioSource _audioSource;
    private Vector3 _lastPosition;
    private bool _isDead;
    private int _attackStartedFrame = -1;

    /// <summary>敵ネームプレートが参照する定義です。</summary>
    public EnemyDefinition Definition => definition;
    public bool IsDead => _isDead;

    private void Awake()
    {
        ResolveAnimator();
        _lastPosition = transform.position;
    }

    private void OnEnable()
    {
        _isDead = false;
        _lastPosition = transform.position;
        _attackStartedFrame = -1;
#if UNITY_SERVER && !UNITY_EDITOR
        return;
#else
        SpawnAnimator();
        TryPlaySpawnAudio();
#endif
    }

    private void Update()
    {
#if UNITY_SERVER && !UNITY_EDITOR
        return;
#else
        if (_isDead)
            return;

        Vector3 current = transform.position;
        Vector3 movement = Vector3.ProjectOnPlane(current - _lastPosition, Vector3.up);
        float distance = movement.magnitude;
        _lastPosition = current;

        float speed = Time.unscaledDeltaTime > 0f && distance < TeleportDistance
            ? distance / Time.unscaledDeltaTime
            : 0f;
        ResolveAnimator();
        if (animator == null)
            return;

        animator.SetFloat(SpeedId, speed > 0f ? Mathf.Max(.02f, speed * moveSpeedToAnimatorSpeed) : 0f);
        if (speed >= MinimumFacingSpeed && !IsPlayingAttack())
            FaceVisual(movement);
#endif
    }

    public void PlayAcceptedAttack() => PlayAcceptedAttack(transform.forward);

    public void PlayAcceptedAttack(Vector3 direction)
    {
        if (_isDead)
            return;
        ResolveAnimator();
        if (animator != null)
        {
            FaceVisual(direction);
            if (animator.HasState(0, AttackStateId))
            {
                animator.ResetTrigger(SpawnId);
                animator.CrossFadeInFixedTime(AttackStateId, .05f, 0, 0f);
                _attackStartedFrame = Time.frameCount;
            }
            else
            {
                animator.SetTrigger(AttackId);
            }
        }
        Play(audioProfile != null ? audioProfile.Attack : null, audioProfile != null ? audioProfile.AttackVolume : 0f, isCombat: true);
    }

    private bool IsPlayingAttack() =>
        _attackStartedFrame == Time.frameCount ||
        animator.GetCurrentAnimatorStateInfo(0).fullPathHash == AttackStateId ||
        animator.GetNextAnimatorStateInfo(0).fullPathHash == AttackStateId;

    private void FaceVisual(Vector3 direction)
    {
        Vector3 planar = new(direction.x, 0f, direction.z);
        // The model faces local +Z. Keep the networked root and collision facing intact.
        if (animator.transform != transform && float.IsFinite(planar.x) && float.IsFinite(planar.z)
            && planar.sqrMagnitude > .000001f)
            animator.transform.rotation = Quaternion.LookRotation(planar, Vector3.up);
    }

    public void PlayConfirmedDamage()
    {
        if (!_isDead)
            Play(audioProfile != null ? audioProfile.Hurt : null, audioProfile != null ? audioProfile.HurtVolume : 0f, isCombat: true);
    }

    public void PlayDeath()
    {
        if (_isDead)
            return;
        _isDead = true;
        ResolveAnimator();
        if (animator != null)
        {
            animator.ResetTrigger(AttackId);
            animator.ResetTrigger(SpawnId);
            animator.SetFloat(SpeedId, 0f);
            animator.SetBool(DeadId, true);
        }
        PlayDetached(audioProfile != null ? audioProfile.Death : null, audioProfile != null ? audioProfile.DeathVolume : 0f);
    }

    /// <summary>ローカル検証の再出現で表示状態を戻します。ネットワーク戦闘の権威状態は変更しません。</summary>
    public void Revive()
    {
        _isDead = false;
        _lastPosition = transform.position;
        _attackStartedFrame = -1;
        ResolveAnimator();
        SpawnAnimator();
        TryPlaySpawnAudio();
    }

    private void TryPlaySpawnAudio()
    {
        if (Time.timeSinceLevelLoad < SpawnSuppressAfterLevelLoadSeconds)
            return;
        if (Time.unscaledTime - _lastGlobalSpawnAudioAt < GlobalSpawnAudioCooldownSeconds)
            return;
        if (audioProfile == null || audioProfile.Spawn == null || audioProfile.SpawnVolume <= 0f)
            return;

        if (Play(audioProfile.Spawn, audioProfile.SpawnVolume, isCombat: false))
            _lastGlobalSpawnAudioAt = Time.unscaledTime;
    }

    private void ResolveAnimator()
    {
        animator ??= GetComponentInChildren<Animator>(true);
    }

    private void SpawnAnimator()
    {
        ResolveAnimator();
        if (animator == null)
            return;
        animator.ResetTrigger(AttackId);
        animator.SetFloat(SpeedId, 0f);
        animator.SetBool(DeadId, false);
        animator.SetTrigger(SpawnId);
    }

    private bool Play(AudioClip clip, float volume, bool isCombat)
    {
        if (clip == null || volume <= 0f || AudioListener.pause || AudioListener.volume <= 0f)
            return false;

        AudioSource source = EnsureAudioSource();
        float basePitch = audioProfile != null ? Mathf.Clamp(audioProfile.Pitch, .5f, 2f) : 1f;
        source.pitch = Mathf.Clamp(basePitch * Random.Range(0.94f, 1.06f), .5f, 2f);
        AudioListener listener = GameplayAudioVoiceBudget.ActiveListener();
        float distance = listener != null ? Vector3.Distance(transform.position, listener.transform.position) : float.PositiveInfinity;
        if (!GameplayAudioVoiceBudget.TryReserve(source, clip, volume, distance, out float gain))
            return false;

        source.volume = GameplayAudioEmitter.ResolveSoundEffectVolume(1f, ClientSettingsService.Instance?.Settings);
        if (source.volume <= 0f)
            return false;

        source.PlayOneShot(clip, gain);
        if (isCombat)
        {
            GameplayAudioWorldRuntime.NotifyCombatPlayback(transform.position);
            GameplayBgmRuntime.NotifyCombatActivity(transform.position);
        }
        return true;
    }

    private void PlayDetached(AudioClip clip, float volume)
    {
        if (clip == null || volume <= 0f || AudioListener.pause || AudioListener.volume <= 0f)
            return;

        var host = new GameObject("EnemyCreatureDeathAudio");
        host.transform.position = transform.position;
        AudioSource source = host.AddComponent<AudioSource>();
        source.playOnAwake = false;
        source.spatialBlend = 1f;
        source.dopplerLevel = 0f;
        source.minDistance = GameplayAudioEmitter.MinDistance;
        source.maxDistance = 22f;
        source.rolloffMode = AudioRolloffMode.Logarithmic;
        source.outputAudioMixerGroup = GameplayAudioCatalog.Load()?.CombatMixerGroup;
        float basePitch = audioProfile != null ? Mathf.Clamp(audioProfile.Pitch, .5f, 2f) : 1f;
        source.pitch = Mathf.Clamp(basePitch * Random.Range(0.94f, 1.06f), .5f, 2f);
        GameplayAudioSpatialSource.Configure(source);
        host.AddComponent<ClientAudioCategory>();

        AudioListener listener = GameplayAudioVoiceBudget.ActiveListener();
        float distance = listener != null ? Vector3.Distance(host.transform.position, listener.transform.position) : float.PositiveInfinity;
        if (!GameplayAudioVoiceBudget.TryReserve(source, clip, volume, distance, out float gain))
        {
            Destroy(host);
            return;
        }

        source.volume = GameplayAudioEmitter.ResolveSoundEffectVolume(1f, ClientSettingsService.Instance?.Settings);
        if (source.volume <= 0f)
        {
            Destroy(host);
            return;
        }

        source.PlayOneShot(clip, gain);
        GameplayAudioWorldRuntime.NotifyCombatPlayback(host.transform.position);
        GameplayBgmRuntime.NotifyCombatActivity(host.transform.position);
        Destroy(host, clip.length / source.pitch + .1f);
    }

    private AudioSource EnsureAudioSource()
    {
        if (_audioSource != null)
            return _audioSource;

        _audioSource = gameObject.AddComponent<AudioSource>();
        _audioSource.playOnAwake = false;
        _audioSource.spatialBlend = 1f;
        _audioSource.dopplerLevel = 0f;
        _audioSource.minDistance = GameplayAudioEmitter.MinDistance;
        _audioSource.maxDistance = 22f;
        _audioSource.rolloffMode = AudioRolloffMode.Logarithmic;
        _audioSource.outputAudioMixerGroup = GameplayAudioCatalog.Load()?.CombatMixerGroup;
        GameplayAudioSpatialSource.Configure(_audioSource);
        if (!TryGetComponent(out ClientAudioCategory _))
            gameObject.AddComponent<ClientAudioCategory>();
        ClientSettingsService.Instance?.RegisterDynamicAudioSource(_audioSource, 1f);
        return _audioSource;
    }
}
