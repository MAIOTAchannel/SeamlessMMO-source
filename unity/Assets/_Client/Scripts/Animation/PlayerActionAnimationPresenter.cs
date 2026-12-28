using System;
using NetworkPackets.Combat;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;

/// <summary>受理済み動作を移動の上へ重ねる。位置同期は変更せず剣の打点を共有時間へ合わせる。</summary>
[DisallowMultipleComponent]
public sealed class PlayerActionAnimationPresenter : MonoBehaviour
{
    private const string ResourcePath = "QuaterniusActionAnimations";
    private const string SwordSlashClipName = "SwordSlash";
    private const string RollClipName = "Roll";
    private const float EntryBlend = 0.075f;
    private const float RecoveryBlend = 0.10f;
    private const float ExitBlend = 0.10f;
    private const float RecoverySpeed = 1.6f;
    private const float AttackSwingLeadSeconds = 0.09f;
    private Animator _animator;
    private PlayableGraph _graph;
    private AnimatorControllerPlayable _locomotion;
    private AnimationLayerMixerPlayable _layers;
    private AnimationMixerPlayable _actions;
    private ActionSequence _current;
    private ActionSequence _outgoing;
    private Quaternion _facing;
    private GameObject _weaponRoot;
    private TrailRenderer _trail;
    private Material _weaponMaterial;
    private Material _trailMaterial;
    private AnimationClip _attackClip;
    private AnimationClip _recoveryClip;
    private AnimationClip _rollClip;
    private AnimationClip _deathClip;
    private bool _isDead;
    private static readonly int SpeedHash = Animator.StringToHash("Speed");
    private static readonly int GroundedHash = Animator.StringToHash("Grounded");
    private static readonly int VerticalSpeedHash = Animator.StringToHash("VerticalSpeed");

    public bool IsPlayingAction => _current != null;
    public bool IsPlayingAttack => isActiveAndEnabled && !_isDead && _current != null && _current.Kind == CombatActionKind.Attack;
    public float ActionElapsedSeconds => _current?.Elapsed ?? 0f;
    public bool IsPlayingDeath => _isDead;
    /// <summary>剣の軌跡と振り抜き音が開始する、共有打点から導出したアニメーション時刻。</summary>
    public static float AttackSwingMarkerSeconds => Mathf.Max(0f, CombatAnimationTiming.AttackImpactSeconds - AttackSwingLeadSeconds);

    /// <summary>受理済み Attack の振り抜きマーカーを越えた時だけ通知する。</summary>
    public event Action AttackSwingReached;

    public static PlayerActionAnimationPresenter Ensure(GameObject entity) => entity == null ? null :
        entity.TryGetComponent(out PlayerActionAnimationPresenter presenter) ? presenter : entity.AddComponent<PlayerActionAnimationPresenter>();

    private void OnEnable() => Initialize();

    /// <summary>遅れて用意されたアバターにも対応し、同じグラフを二重生成しない。</summary>
    public void Initialize()
    {
        if (_graph.IsValid() || !isActiveAndEnabled) return;
#if UNITY_SERVER && !UNITY_EDITOR
        enabled = false;
#else
        _animator = GetComponentInChildren<Animator>(true);
        if (_animator == null || _animator.runtimeAnimatorController == null || !_animator.isHuman)
            return;
        _animator.applyRootMotion = false;
        _animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
        _attackClip = FindClip("Sword_Regular_A");
        _recoveryClip = FindClip("Sword_Regular_A_Rec");
        _rollClip = FindClip("GroundedRoll");
        _deathClip = FindClip("Death");
        BuildGraph();
        if (_weaponRoot == null) CreateWeapon();
        if (_weaponRoot != null) _weaponRoot.SetActive(true);
        if (TryGetComponent(out EntityHealth health) && health.IsDead) StopForDeath();
#endif
    }

    public void Play(CombatActionKind action) => Play(action, transform.forward);

    public void Play(CombatActionKind action, Vector3 direction)
    {
        // Attack は剣・軌跡そのものが受理済みの表示になる。別の Cube/ラベルを出すと、
        // 足元に未知のオブジェクトが一瞬現れたように見えるため補助表示は使わない。
        if (action != CombatActionKind.Attack)
            ActionStatusVisual.Show(transform, action);
        Initialize();
        if (!isActiveAndEnabled || !_graph.IsValid() || _isDead || (TryGetComponent(out EntityHealth health) && health.IsDead)) return;
        if (action != CombatActionKind.Attack && action != CombatActionKind.Dodge) return;
        AnimationClip clip = action == CombatActionKind.Attack ? _attackClip : _rollClip;
        AnimationClip recovery = action == CombatActionKind.Attack ? _recoveryClip : null;
        if (clip == null || (action == CombatActionKind.Attack && recovery == null))
        {
            Debug.LogWarning("[PlayerActionAnimationPresenter] Required combat clip is missing.");
            return;
        }
        DisconnectAndDispose(ref _outgoing, 1);
        if (_current != null)
        {
            _actions.DisconnectInput(0);
            _outgoing = _current;
            _graph.Connect(_outgoing.Mixer, 0, _actions, 1);
        }
        _current = new ActionSequence(_graph, action, clip, recovery);
        _graph.Connect(_current.Mixer, 0, _actions, 0);
        Vector3 planar = new(direction.x, 0f, direction.z);
        _facing = float.IsFinite(planar.x) && float.IsFinite(planar.z) && planar.sqrMagnitude > 0.0001f
            ? Quaternion.LookRotation(planar.normalized, Vector3.up) : _animator.transform.rotation;
        if (_trail != null) { _trail.emitting = false; _trail.Clear(); }
        UpdateActionWeights(0f);
    }

    /// <summary>斬撃を Attack にだけ限定し、防御・回復を同じ sword slash と誤表示しない。</summary>
    internal static string ResolveClipName(CombatActionKind action) => action switch
    {
        CombatActionKind.Attack => SwordSlashClipName,
        CombatActionKind.Dodge => RollClipName,
        _ => string.Empty,
    };

    /// <summary>見た目の正面のみ受理方向へ固定する。移動エンティティの回転は変えない。</summary>
    public bool TryGetActionFacing(out Quaternion facing)
    {
        facing = _facing;
        return _current != null && (_isDead || _current.Elapsed < _current.AttackLength);
    }

    /// <summary>死亡通知で倒れるクリップへ移り、最終姿勢を維持する。</summary>
    public void StopForDeath()
    {
        Initialize();
        if (!_graph.IsValid() || _isDead) return;
        if (_deathClip == null)
        {
            Debug.LogError("[PlayerActionAnimationPresenter] Death clip is missing.");
            return;
        }
        _isDead = true;
        DisconnectAndDispose(ref _outgoing, 1);
        if (_current != null)
        {
            _actions.DisconnectInput(0);
            _outgoing = _current;
            _graph.Connect(_outgoing.Mixer, 0, _actions, 1);
        }
        _current = new ActionSequence(_graph, CombatActionKind.Attack, _deathClip, null, true);
        _graph.Connect(_current.Mixer, 0, _actions, 0);
        _facing = _animator.transform.rotation;
        if (_trail != null) { _trail.emitting = false; _trail.Clear(); }
        UpdateActionWeights(0f);
    }

    private void StopAction()
    {
        if (_graph.IsValid())
        {
            DisconnectAndDispose(ref _current, 0);
            DisconnectAndDispose(ref _outgoing, 1);
            _layers.SetInputWeight(1, 0f);
        }
        if (_trail != null) { _trail.emitting = false; _trail.Clear(); }
    }

    /// <summary>同じネットワーク実体で復活した場合も死亡保持を解除する。</summary>
    public void Revive()
    {
        StopAction();
        _isDead = false;
    }

    private void LateUpdate() => AdvanceAnimation(Time.unscaledDeltaTime);

    /// <summary>通常更新と再現検証で同じ再生経路を使う。</summary>
    public void AdvanceAnimation(float deltaSeconds)
    {
        if (!_graph.IsValid() || !isActiveAndEnabled) return;
        float delta = Mathf.Max(0f, deltaSeconds);
        _locomotion.SetFloat(SpeedHash, _animator.GetFloat(SpeedHash));
        _locomotion.SetBool(GroundedHash, _animator.GetBool(GroundedHash));
        _locomotion.SetFloat(VerticalSpeedHash, _animator.GetFloat(VerticalSpeedHash));
        UpdateActionWeights(delta);
        _graph.Evaluate(delta);
    }

    private void UpdateActionWeights(float delta)
    {
        if (_current == null) return;
        float previousElapsed = _current.Elapsed;
        _current.Advance(delta);
        _outgoing?.Advance(delta);
        float blend = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(_current.Elapsed / EntryBlend));
        _actions.SetInputWeight(0, _outgoing == null ? 1f : blend);
        _actions.SetInputWeight(1, _outgoing == null ? 0f : 1f - blend);
        _layers.SetInputWeight(1, _current.ExitWeight * (_outgoing == null ? blend : 1f));
        if (_outgoing != null && blend >= 1f) DisconnectAndDispose(ref _outgoing, 1);
        if (_trail != null)
            _trail.emitting = !_isDead && _current.Kind == CombatActionKind.Attack &&
                _current.Elapsed >= AttackSwingMarkerSeconds &&
                _current.Elapsed <= CombatAnimationTiming.AttackImpactSeconds + 0.04f;
        if (!_isDead && _current.Kind == CombatActionKind.Attack &&
            HasReachedAttackSwingMarker(previousElapsed, _current.Elapsed))
            AttackSwingReached?.Invoke();
        if (_current.ExitWeight <= 0f) StopAction();
    }

    /// <summary>アニメーション時刻が振り抜きマーカーをまたいだかを確認する pure helper。</summary>
    public static bool HasReachedAttackSwingMarker(float previousElapsed, float currentElapsed) =>
        float.IsFinite(previousElapsed) && float.IsFinite(currentElapsed) &&
        previousElapsed < AttackSwingMarkerSeconds && currentElapsed >= AttackSwingMarkerSeconds;

    private void BuildGraph()
    {
        _graph = PlayableGraph.Create($"{name}.CombatAnimation");
        _graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
        _locomotion = AnimatorControllerPlayable.Create(_graph, _animator.runtimeAnimatorController);
        _layers = AnimationLayerMixerPlayable.Create(_graph, 2);
        _actions = AnimationMixerPlayable.Create(_graph, 2);
        _graph.Connect(_locomotion, 0, _layers, 0);
        _graph.Connect(_actions, 0, _layers, 1);
        _layers.SetInputWeight(0, 1f);
        AnimationPlayableOutput.Create(_graph, "Combat", _animator).SetSourcePlayable(_layers);
        _graph.Play();
    }

    private void DisconnectAndDispose(ref ActionSequence sequence, int input)
    {
        if (sequence == null) return;
        _actions.DisconnectInput(input);
        _actions.SetInputWeight(input, 0f);
        sequence.Dispose(_graph);
        sequence = null;
    }

    private void CreateWeapon()
    {
        Transform hand = _animator.GetBoneTransform(HumanBodyBones.RightHand);
        if (hand == null) return;
        _weaponRoot = new GameObject("CombatSword");
        _weaponRoot.transform.SetParent(hand, false);
        _weaponMaterial = new Material(Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard")) { color = new Color(0.75f, 0.85f, 0.95f) };
        CreateWeaponPart("Blade", new Vector3(0f, 0f, -0.42f), new Vector3(0.055f, 0.055f, 0.85f));
        CreateWeaponPart("Guard", new Vector3(0f, 0f, -0.04f), new Vector3(0.34f, 0.04f, 0.05f));
        GameObject tip = new("SwordTrail");
        tip.transform.SetParent(_weaponRoot.transform, false);
        tip.transform.localPosition = new Vector3(0f, 0f, -0.82f);
        _trail = tip.AddComponent<TrailRenderer>();
        _trail.time = 0.075f;
        _trail.minVertexDistance = 0.015f;
        _trail.startWidth = 0.08f;
        _trail.endWidth = 0f;
        _trail.startColor = new Color(1f, 0.85f, 0.35f, 0.8f);
        _trail.endColor = new Color(1f, 0.9f, 0.6f, 0f);
        _trailMaterial = new Material(Shader.Find("Sprites/Default"));
        _trail.sharedMaterial = _trailMaterial;
        _trail.emitting = false;
    }

    private void CreateWeaponPart(string partName, Vector3 position, Vector3 scale)
    {
        GameObject part = GameObject.CreatePrimitive(PrimitiveType.Cube);
        part.name = partName;
        part.transform.SetParent(_weaponRoot.transform, false);
        part.transform.localPosition = position;
        part.transform.localScale = scale;
        Collider collider = part.GetComponent<Collider>();
        collider.enabled = false;
        DestroyOwned(collider);
        part.GetComponent<Renderer>().sharedMaterial = _weaponMaterial;
    }

    private static AnimationClip FindClip(string name)
    {
        AnimationClip direct = Resources.Load<AnimationClip>($"{ResourcePath}/{name}");
        if (direct != null) return direct;
        foreach (string source in new[] { "UAL2_Standard_HumanMotionNode", "GroundedMotionSource", "BaseCharacter" })
            foreach (AnimationClip clip in Resources.LoadAll<AnimationClip>($"{ResourcePath}/{source}"))
                if (clip != null && (clip.name == name || clip.name.EndsWith("|" + name, StringComparison.Ordinal))) return clip;
        return null;
    }

    private void OnDisable() => ReleaseAnimation();

    /// <summary>プール返却やエディター検証の終了時もグラフを確実に破棄する。</summary>
    public void ReleaseAnimation()
    {
        StopAction();
        _isDead = false;
        if (_graph.IsValid()) _graph.Destroy();
        if (_weaponRoot != null) _weaponRoot.SetActive(false);
        DestroyOwned(_weaponRoot);
        DestroyOwned(_weaponMaterial);
        DestroyOwned(_trailMaterial);
        _weaponRoot = null;
        _weaponMaterial = null;
        _trailMaterial = null;
        _trail = null;
    }

    private void OnDestroy()
    {
        if (_graph.IsValid()) _graph.Destroy();
        DestroyOwned(_weaponRoot);
        DestroyOwned(_weaponMaterial);
        DestroyOwned(_trailMaterial);
    }

    private static void DestroyOwned(UnityEngine.Object value)
    {
        if (value == null) return;
        if (Application.isPlaying) Destroy(value); else DestroyImmediate(value);
    }

    private sealed class ActionSequence
    {
        public readonly AnimationMixerPlayable Mixer;
        public readonly CombatActionKind Kind;
        public readonly float AttackLength;
        public float Elapsed { get; private set; }
        public float ExitWeight { get; private set; } = 1f;
        private readonly AnimationClipPlayable _attack;
        private readonly AnimationClipPlayable _recovery;
        private readonly float _recoveryLength;
        private readonly bool _holdLastPose;

        public ActionSequence(PlayableGraph graph, CombatActionKind kind, AnimationClip attack, AnimationClip recovery, bool holdLastPose = false)
        {
            _holdLastPose = holdLastPose;
            Kind = kind;
            AttackLength = attack.length;
            Mixer = AnimationMixerPlayable.Create(graph, 2);
            _attack = AnimationClipPlayable.Create(graph, attack);
            _attack.SetApplyFootIK(false);
            _attack.SetSpeed(0d);
            graph.Connect(_attack, 0, Mixer, 0);
            if (recovery != null)
            {
                _recoveryLength = recovery.length;
                _recovery = AnimationClipPlayable.Create(graph, recovery);
                _recovery.SetApplyFootIK(false);
                _recovery.SetSpeed(0d);
                graph.Connect(_recovery, 0, Mixer, 1);
            }
            Advance(0f);
        }

        public void Advance(float delta)
        {
            Elapsed += delta;
            _attack.SetTime(Mathf.Min(Elapsed, AttackLength));
            float recoveryElapsed = Mathf.Max(0f, Elapsed - AttackLength);
            float recoveryWeight = _recovery.IsValid() ? Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(recoveryElapsed / RecoveryBlend)) : 0f;
            if (_recovery.IsValid()) _recovery.SetTime(Mathf.Min(recoveryElapsed * RecoverySpeed, _recoveryLength));
            Mixer.SetInputWeight(0, 1f - recoveryWeight);
            Mixer.SetInputWeight(1, recoveryWeight);
            float end = AttackLength + _recoveryLength / RecoverySpeed;
            ExitWeight = _holdLastPose ? 1f : 1f - Mathf.SmoothStep(0f, 1f, Mathf.Clamp01((Elapsed - end) / ExitBlend));
        }

        public void Dispose(PlayableGraph graph)
        {
            graph.DestroyPlayable(_attack);
            if (_recovery.IsValid()) graph.DestroyPlayable(_recovery);
            graph.DestroyPlayable(Mixer);
        }
    }
}

/// <summary>受理済み Guard/Heal/斬撃/Dodge を形状・色・ラベルで区別する client-only 表示。</summary>
internal sealed class ActionStatusVisual : MonoBehaviour
{
    private float _until;
    private Material _material;
    private GameObject _labelObject;

    internal readonly struct Style
    {
        public Style(PrimitiveType primitive, Vector3 scale, Color color, string label)
        {
            Primitive = primitive;
            Scale = scale;
            Color = color;
            Label = label;
        }

        public PrimitiveType Primitive { get; }
        public Vector3 Scale { get; }
        public Color Color { get; }
        public string Label { get; }
    }

    internal static Style Describe(CombatActionKind action) => action switch
    {
        CombatActionKind.Attack => new Style(PrimitiveType.Cube, new Vector3(0.95f, 0.05f, 0.20f), new Color(1f, 0.38f, 0.25f, 0.9f), "斬撃"),
        CombatActionKind.Guard => new Style(PrimitiveType.Cube, new Vector3(0.72f, 0.72f, 0.12f), new Color(0.30f, 0.72f, 1f, 0.9f), "防御"),
        CombatActionKind.Heal => new Style(PrimitiveType.Sphere, new Vector3(0.48f, 0.48f, 0.48f), new Color(0.35f, 1f, 0.55f, 0.9f), "回復"),
        CombatActionKind.Dodge => new Style(PrimitiveType.Capsule, new Vector3(0.16f, 0.48f, 0.16f), new Color(0.92f, 0.82f, 0.35f, 0.9f), "回避"),
        _ => default,
    };

    public static void Show(Transform owner, CombatActionKind action)
    {
        if (owner == null)
            return;
        Style style = Describe(action);
        if (string.IsNullOrEmpty(style.Label))
            return;
        GameObject existing = GameObject.Find($"ActionStatusVisual_{owner.GetInstanceID()}");
        if (existing != null)
            DestroyVisualObject(existing);
        GameObject visual = GameObject.CreatePrimitive(style.Primitive);
        visual.name = $"ActionStatusVisual_{owner.GetInstanceID()}";
        visual.transform.position = owner.position + Vector3.up * 2.0f;
        visual.transform.localScale = style.Scale;
        if (visual.TryGetComponent(out Collider collider))
            DestroyVisualObject(collider);
        var presenter = visual.AddComponent<ActionStatusVisual>();
        presenter._until = Time.unscaledTime + 0.65f;
        if (visual.TryGetComponent(out Renderer renderer))
        {
            // Renderer.material は EditMode で暗黙の material instance を残す。表示専用の
            // 所有 material を sharedMaterial から明示複製し、OnDestroy で必ず解放する。
            Material source = renderer.sharedMaterial;
            presenter._material = source != null
                ? new Material(source) { color = style.Color }
                : new Material(Shader.Find("Standard")) { color = style.Color };
            renderer.sharedMaterial = presenter._material;
        }
        // 非等方 scale の primitive の子にすると斬撃 ring (Y=0.05) で文字も潰れる。
        // label は独立 transform にし、visual の終了時だけ明示的に破棄する。
        var labelObject = new GameObject($"ActionStatusLabel_{owner.GetInstanceID()}");
        labelObject.transform.position = visual.transform.position + Vector3.up * 0.75f;
        presenter._labelObject = labelObject;
        TextMesh label = labelObject.AddComponent<TextMesh>();
        label.font = ResolveLabelFont();
        label.text = style.Label;
        label.anchor = TextAnchor.MiddleCenter;
        label.alignment = TextAlignment.Center;
        label.characterSize = 0.12f;
        label.fontSize = 42;
        label.color = style.Color;
    }

    private void Update()
    {
        if (Time.unscaledTime >= _until)
            DestroyVisualObject(gameObject);
    }

    private void OnDestroy()
    {
        if (_labelObject != null)
            DestroyVisualObject(_labelObject);
        if (_material != null)
            DestroyVisualObject(_material);
    }

    private static void DestroyVisualObject(UnityEngine.Object value)
    {
        if (value == null)
            return;
        if (Application.isPlaying)
            Destroy(value);
        else
            DestroyImmediate(value);
    }

    internal static Font ResolveLabelFont() => HudFont.Resolve();
}
