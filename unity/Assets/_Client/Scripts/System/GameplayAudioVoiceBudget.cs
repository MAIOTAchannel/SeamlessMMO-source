using System;
using UnityEngine;

/// <summary>戦闘 one-shot の固定同時発音枠とピーク予算。再生中の予約を置換しない。</summary>
public static class GameplayAudioVoiceBudget
{
    private const int Capacity = 8;
    /// <summary>
    /// AudioListener は三人称カメラ（プレイヤー後方 最大 6m）にある。
    /// 7.5m 以内を近傍枠として確保することで、自キャラと至近距離の戦闘音が遠方枠（0.45）に押し潰されない。
    /// </summary>
    internal const float NearDistance = 7.5f;
    internal const float MaxBudgetDistance = 24f;

    private static readonly double[] Ends = new double[Capacity];
    private static readonly float[] Peaks = new float[Capacity];
    private static readonly bool[] Near = new bool[Capacity];
    private static readonly AudioSource[] Owners = new AudioSource[Capacity];
    private static readonly AudioClip[] CachedClips = new AudioClip[32];
    private static readonly float[] CachedPeaks = new float[32];
    private static int _cacheCursor;
    private static AudioListener _listener;
    private static float _nextListenerAt;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    internal static void Reset()
    {
        Array.Clear(Ends, 0, Capacity); Array.Clear(Peaks, 0, Capacity);
        Array.Clear(Near, 0, Capacity); Array.Clear(Owners, 0, Capacity);
        Array.Clear(CachedClips, 0, 32); Array.Clear(CachedPeaks, 0, 32);
        _cacheCursor = 0; _listener = null; _nextListenerAt = float.NegativeInfinity;
    }

    internal static AudioListener ActiveListener()
    {
        if (Time.unscaledTime >= _nextListenerAt)
        {
            _nextListenerAt = Time.unscaledTime + .5f;
            _listener = null;
            foreach (var candidate in UnityEngine.Object.FindObjectsByType<AudioListener>(FindObjectsSortMode.InstanceID))
                if (candidate.isActiveAndEnabled) { _listener = candidate; break; }
        }
        return _listener != null && _listener.isActiveAndEnabled ? _listener : null;
    }

    public static bool TryReserve(AudioSource owner, AudioClip clip, float requestedGain, float distance, out float gain)
    {
        gain = 0;
        if (owner == null || clip == null) return false;
        AudioSettings.GetDSPBufferSize(out int length, out int buffers);
        double margin = (double)length * buffers / Mathf.Max(1, AudioSettings.outputSampleRate);
        double duration = clip.length / Mathf.Max(.01f, Mathf.Abs(owner.pitch)) + margin;
        return TryReserveAt(owner, EstimatePeak(clip), requestedGain, distance, AudioSettings.dspTime, duration, out gain);
    }

    /// <summary>DSP時刻を注入し、クリップ終了前の予約維持と予算境界を検証する。</summary>
    internal static bool TryReserveAt(AudioSource owner, float peak, float requestedGain, float distance, double now, double duration, out float gain)
    {
        gain = 0;
        if (owner == null || !float.IsFinite(requestedGain) || requestedGain <= 0 ||
            !float.IsFinite(peak) || peak <= 0 || !float.IsFinite(distance) || distance < 0 || distance > MaxBudgetDistance ||
            double.IsNaN(duration) || double.IsInfinity(duration) || duration <= 0) return false;
        int active = 0, far = 0, free = -1;
        float total = 0, farTotal = 0;
        for (int i = 0; i < Capacity; i++)
        {
            if (Owners[i] == null || Ends[i] <= now)
            {
                Owners[i] = null; Ends[i] = 0; Peaks[i] = 0;
                if (free < 0) free = i;
                continue;
            }
            active++; total += Peaks[i];
            if (!Near[i]) { far++; farTotal += Peaks[i]; }
        }
        bool near = distance <= NearDistance;
        if (active >= Capacity || free < 0 || (!near && far >= 6)) return false;
        // 遠方は最大6枠/0.45。残り2枠/0.20を近傍のために確保する。
        float available = near ? .65f - total : Mathf.Min(.45f - farTotal, .65f - total);
        gain = Mathf.Min(requestedGain, Mathf.Max(0, available) / peak);
        if (gain < .01f) { gain = 0; return false; }
        Owners[free] = owner; Ends[free] = now + duration; Peaks[free] = peak * gain; Near[free] = near;
        return true;
    }

    internal static float EstimatePeak(AudioClip clip)
    {
        for (int i = 0; i < 32; i++) if (CachedClips[i] == clip) return CachedPeaks[i];
        // 不明なデータはフルスケール。長尺やストリーミングは読み出さない。
        float peak = 1;
        long count = (long)clip.samples * clip.channels;
        if (clip.loadType == AudioClipLoadType.DecompressOnLoad && clip.loadState == AudioDataLoadState.Loaded &&
            clip.length <= 2 && count > 0 && count <= 384000)
        {
            var data = new float[(int)count];
            if (clip.GetData(data, 0))
            {
                peak = 0;
                foreach (float v in data) peak = Mathf.Max(peak, Mathf.Abs(v));
                peak = Mathf.Max(.0001f, peak);
            }
        }
        CachedClips[_cacheCursor] = clip; CachedPeaks[_cacheCursor] = peak;
        _cacheCursor = (_cacheCursor + 1) % 32;
        return peak;
    }
}
