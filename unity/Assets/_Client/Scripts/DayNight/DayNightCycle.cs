using System;
using UnityEngine;

/// <summary>視覚表現用の日周計算。ゲーム進行やネットワーク時刻は変更しない。</summary>
public static class DayNightCycle
{
    private static readonly DateTime EpochUtc = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public readonly struct Sample
    {
        public Sample(float hour, float sunElevation, float daylight, float moonlight)
        {
            Hour = hour;
            SunElevation = sunElevation;
            Daylight = daylight;
            Moonlight = moonlight;
        }

        public float Hour { get; }
        public float SunElevation { get; }
        public float Daylight { get; }
        public float Moonlight { get; }
        public bool IsDay => SunElevation >= 0f;
    }

    /// <summary>固定 UTC epoch を基準に、実時間から視覚用のゲーム内時刻を求める。</summary>
    public static float GetUtcHour(float realMinutesPerGameDay)
    {
        return GetUtcHour(DateTime.UtcNow, realMinutesPerGameDay);
    }

    /// <summary>指定 UTC 時刻を使う決定的な時刻計算。検証と視覚確認にも利用できる。</summary>
    public static float GetUtcHour(DateTime utcNow, float realMinutesPerGameDay)
    {
        DateTime normalizedUtc = utcNow.Kind == DateTimeKind.Utc ? utcNow : utcNow.ToUniversalTime();
        double cycleSeconds = Math.Max(1d, realMinutesPerGameDay) * 60d;
        double gameHours = (normalizedUtc - EpochUtc).TotalSeconds / cycleSeconds * 24d;
        return NormalizeHour(gameHours);
    }

    public static Sample SampleHour(float hour)
    {
        float normalizedHour = NormalizeHour(hour);
        float sunElevation = Mathf.Sin((normalizedHour - 6f) / 24f * Mathf.PI * 2f);
        float daylight = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(-0.10f, 0.12f, sunElevation));
        float moonlight = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(-0.08f, 0.16f, -sunElevation)) * (1f - daylight);
        return new Sample(normalizedHour, sunElevation, daylight, moonlight);
    }

    public static float NormalizeHour(double hour)
    {
        double normalized = hour % 24d;
        return (float)(normalized < 0d ? normalized + 24d : normalized);
    }
}
