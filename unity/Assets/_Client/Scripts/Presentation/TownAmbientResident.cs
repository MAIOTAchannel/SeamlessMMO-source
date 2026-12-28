using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;

/// <summary>配置済み住民の姿勢だけを再生する。位置・経路・ネットワーク状態には関与しない。</summary>
[DisallowMultipleComponent]
public sealed class TownAmbientResident : MonoBehaviour
{
    private const float MinimumIntervalSeconds = 0.1f;
    private const float BlendSeconds = 0.15f;

    [SerializeField] private Animator _animator;
    [SerializeField] private AnimationClip _idleClip;
    [SerializeField] private AnimationClip _gestureClip;
    [SerializeField] [Range(0f, 1f)] private float _phase;
    [SerializeField] private float _intervalSeconds = 8f;

    private PlayableGraph _graph;
    private AnimationMixerPlayable _mixer;
    private AnimationClipPlayable _idlePlayable;
    private AnimationClipPlayable _gesturePlayable;
    private bool _isGesturePlaying;
    private float _gestureElapsed;
    private float _nextGestureAt;
    private float _elapsed;

    public bool IsConfigured => _animator != null && _idleClip != null;
    public bool IsPlayingGesture => _graph.IsValid() && _isGesturePlaying;
    public AnimationClip IdleClip => _idleClip;
    public AnimationClip GestureClip => _gestureClip;

    private void OnEnable()
    {
#if UNITY_SERVER && !UNITY_EDITOR
        SuppressPresentation();
#else
        if (Application.isBatchMode)
        {
            SuppressPresentation();
            return;
        }
        if (Application.isPlaying) Initialize();
#endif
    }

    private void OnDisable() => ReleaseGraph();

    private void OnDestroy() => ReleaseGraph();

    private void Update()
    {
        if (!Application.isPlaying || !_graph.IsValid()) return;
        Advance(Time.deltaTime);
    }

    /// <summary>ビルダーが生成済み Animator を明示的に渡す。コンポーネント探索や追加はしない。</summary>
    public void SetAnimatorForEditor(Animator animator)
    {
        if (_animator == animator) return;
        _animator = animator;
        RebuildGraphIfActive();
    }

    /// <summary>町ビルダー用の明示設定。phase は住民ごとの開始時刻を分散する。</summary>
    public void ConfigureForEditor(AnimationClip idle, AnimationClip gesture, float phase, float interval)
    {
        _idleClip = idle;
        _gestureClip = gesture;
        _phase = float.IsFinite(phase) ? Mathf.Repeat(phase, 1f) : 0f;
        _intervalSeconds = float.IsFinite(interval) ? Mathf.Max(MinimumIntervalSeconds, interval) : 8f;
        RebuildGraphIfActive();
    }

    /// <summary>通常更新と検証で同じ手動Playable評価を使う。</summary>
    public void Advance(float deltaSeconds)
    {
        if (!_graph.IsValid() || !float.IsFinite(deltaSeconds) || deltaSeconds <= 0f) return;
        float delta = Mathf.Max(0f, deltaSeconds);
        _elapsed += delta;
        if (_idleClip != null && _idleClip.length > 0f)
            _idlePlayable.SetTime(Mathf.Repeat(_phase * _idleClip.length + _elapsed, _idleClip.length));
        if (_gestureClip != null)
        {
            if (!_isGesturePlaying && _elapsed >= _nextGestureAt) StartGesture();
            if (_isGesturePlaying) UpdateGesture(delta);
        }
        _graph.Evaluate(delta);
    }

    private void Initialize()
    {
#if UNITY_SERVER && !UNITY_EDITOR
        SuppressPresentation();
        return;
#else
        if (Application.isBatchMode)
        {
            SuppressPresentation();
            return;
        }
        if (!Application.isPlaying || _graph.IsValid() || !isActiveAndEnabled || !IsConfigured) return;
        _animator.applyRootMotion = false;
        BuildGraph();
#endif
    }

    private void RebuildGraphIfActive()
    {
        ReleaseGraph();
        if (Application.isPlaying && isActiveAndEnabled) Initialize();
    }

    private void BuildGraph()
    {
        _graph = PlayableGraph.Create(name + ".TownAmbientResident");
        _graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
        _mixer = AnimationMixerPlayable.Create(_graph, 2, true);
        _idlePlayable = AnimationClipPlayable.Create(_graph, _idleClip);
        _idlePlayable.SetApplyFootIK(false);
        _idlePlayable.SetApplyPlayableIK(false);
        _idlePlayable.SetTime(_idleClip.length > 0f ? _phase * _idleClip.length : 0d);
        _idlePlayable.SetSpeed(0d);
        _graph.Connect(_idlePlayable, 0, _mixer, 0);
        _mixer.SetInputWeight(0, 1f);
        if (_gestureClip != null)
        {
            _gesturePlayable = AnimationClipPlayable.Create(_graph, _gestureClip);
            _gesturePlayable.SetApplyFootIK(false);
            _gesturePlayable.SetApplyPlayableIK(false);
            _gesturePlayable.SetSpeed(0d);
            _graph.Connect(_gesturePlayable, 0, _mixer, 1);
            _mixer.SetInputWeight(1, 0f);
        }
        AnimationPlayableOutput.Create(_graph, "TownAmbientResident", _animator).SetSourcePlayable(_mixer);
        _elapsed = 0f;
        _isGesturePlaying = false;
        _gestureElapsed = 0f;
        _nextGestureAt = Mathf.Max(MinimumIntervalSeconds, _intervalSeconds * (0.25f + _phase));
        _graph.Play();
    }

    private void StartGesture()
    {
        if (_gestureClip == null || _gestureClip.length <= 0f) return;
        _isGesturePlaying = true;
        _gestureElapsed = 0f;
        _gesturePlayable.SetTime(0d);
        _gesturePlayable.SetSpeed(0d);
    }

    private void UpdateGesture(float delta)
    {
        _gestureElapsed += delta;
        float duration = Mathf.Max(MinimumIntervalSeconds, _gestureClip.length);
        _gesturePlayable.SetTime(Mathf.Min(_gestureElapsed, duration));
        float enter = Mathf.Clamp01(_gestureElapsed / BlendSeconds);
        float exit = Mathf.Clamp01((duration - _gestureElapsed) / BlendSeconds);
        float weight = Mathf.Min(enter, exit);
        _mixer.SetInputWeight(0, 1f - weight);
        _mixer.SetInputWeight(1, weight);
        if (_gestureElapsed < duration) return;
        _isGesturePlaying = false;
        _mixer.SetInputWeight(0, 1f);
        _mixer.SetInputWeight(1, 0f);
        _nextGestureAt = _elapsed + _intervalSeconds;
    }

    private void ReleaseGraph()
    {
        if (!_graph.IsValid()) return;
        _graph.Destroy();
        _isGesturePlaying = false;
        _gestureElapsed = 0f;
    }

    /// <summary>専用server／batch実行では、住民model root を描画対象から外す。</summary>
    private void SuppressPresentation()
    {
        if (gameObject.activeSelf) gameObject.SetActive(false);
    }
}

