#!/usr/bin/env python3
"""
SeamlessMMO Audio Remaster, Curated SFX Builder & Original Fantasy MMORPG BGM Composer.

- Remasters existing GameplaySfx & EnemyCreature clips to a cohesive game-audio loudness hierarchy.
- Builds new curated gameplay, progression, ambience, and UI SFX (combining licensed Sonniss GDC 2026
  excerpts with warm acoustic/harmonic DSP).
- Composes 6 seamlessly looping original fantasy MMORPG BGM tracks (.ogg Vorbis) using multi-instrument
  physical-modeling & additive/subtractive synthesis + stereo FDN reverb + mastering limiter.

All outputs are verified for zero clipping, consistent RMS/peak targets, and smooth fades/loops.
"""

from __future__ import annotations

import json
import math
import os
import shutil
import struct
import subprocess
import sys
import tempfile
import wave
from pathlib import Path
from typing import Iterable, List, Sequence, Tuple

import numpy as np

ROOT = Path(__file__).resolve().parents[2]
GAMEPLAY_SFX_DIR = ROOT / "unity" / "Assets" / "_Client" / "Audio" / "GameplaySfx"
BGM_DIR = ROOT / "unity" / "Assets" / "_Client" / "Audio" / "Bgm"
FREESFX_DIR = ROOT / "unity" / "Assets" / "_Client" / "Audio" / "FreeSfx20260928"
ENEMY_AUDIO_DIR = ROOT / "unity" / "Assets" / "_Client" / "Art" / "EnemyCreatures" / "Audio" / "Clips"

SFX_SR = 48000
BGM_SR = 44100


# ---------------------------------------------------------------------------
# Basic WAV I/O & DSP helpers
# ---------------------------------------------------------------------------

def read_wav_float(path: Path, max_seconds: float | None = None) -> Tuple[np.ndarray, int]:
    """Read PCM16/PCM24 WAV into float64 array shaped (frames, channels) in [-1, 1]."""
    with wave.open(str(path), "rb") as w:
        ch = w.getnchannels()
        sw = w.getsampwidth()
        sr = w.getframerate()
        nf = w.getnframes()
        if max_seconds is not None:
            nf = min(nf, int(sr * max_seconds))
        raw = w.readframes(nf)

    if sw == 2:
        data = np.frombuffer(raw, dtype="<i2").astype(np.float64) / 32768.0
    elif sw == 3:
        b = np.frombuffer(raw, dtype=np.uint8).reshape(-1, 3)
        signed = (b[:, 0].astype(np.int32)
                  | (b[:, 1].astype(np.int32) << 8)
                  | (b[:, 2].astype(np.int32) << 16))
        signed = np.where(signed >= 0x800000, signed - 0x1000000, signed)
        data = signed.astype(np.float64) / 8388608.0
    elif sw == 4:
        data = np.frombuffer(raw, dtype="<i4").astype(np.float64) / 2147483648.0
    else:
        raise ValueError(f"Unsupported sample width {sw} for {path}")

    return data.reshape(-1, ch), sr


def read_excerpt_mono(path: Path, start_sec: float, dur_sec: float, target_sr: int = SFX_SR) -> np.ndarray:
    """Read an excerpt from a WAV file using ffmpeg to resample cleanly to target_sr mono."""
    with tempfile.NamedTemporaryFile(suffix=".wav", delete=False) as tmp:
        tmp_path = Path(tmp.name)
    try:
        cmd = [
            "ffmpeg", "-y", "-v", "error",
            "-ss", f"{start_sec:.4f}",
            "-t", f"{dur_sec:.4f}",
            "-i", str(path),
            "-ac", "1", "-ar", str(target_sr),
            "-c:a", "pcm_s16le",
            str(tmp_path),
        ]
        subprocess.run(cmd, check=True)
        arr, _ = read_wav_float(tmp_path)
        return arr[:, 0]
    finally:
        if tmp_path.exists():
            tmp_path.unlink()


def write_wav_pcm16(path: Path, audio: np.ndarray, sr: int) -> dict:
    """Write mono (1D) or stereo (N,2) float audio to PCM16 WAV with safety limiting."""
    path.parent.mkdir(parents=True, exist_ok=True)
    x = np.asarray(audio, dtype=np.float64)
    if x.ndim == 1:
        ch = 1
        x = x[:, None]
    else:
        ch = x.shape[1]

    # DC removal
    x = x - np.mean(x, axis=0, keepdims=True)
    # Soft safety limiter if any peak exceeds 0.96
    peak = float(np.max(np.abs(x))) if x.size else 0.0
    if peak > 0.95:
        x = np.tanh(x / 0.95) * 0.95
        peak = float(np.max(np.abs(x)))

    clipped = int(np.sum(np.abs(x) >= 0.999))
    rms = float(np.sqrt(np.mean(x * x))) if x.size else 0.0
    peak_db = 20.0 * math.log10(max(peak, 1e-9))
    rms_db = 20.0 * math.log10(max(rms, 1e-9))

    pcm = np.clip(np.round(x * 32767.0), -32768, 32767).astype("<i2")
    with wave.open(str(path), "wb") as w:
        w.setnchannels(ch)
        w.setsampwidth(2)
        w.setframerate(sr)
        w.writeframes(pcm.tobytes())

    try:
        rel_file = str(path.relative_to(ROOT))
    except ValueError:
        rel_file = str(path)

    return {
        "file": rel_file,
        "channels": ch,
        "sampleRate": sr,
        "duration": round(len(x) / sr, 3),
        "peakDbfs": round(peak_db, 2),
        "rmsDbfs": round(rms_db, 2),
        "clipped": clipped,
    }


def write_ogg_vorbis(path: Path, stereo: np.ndarray, sr: int, quality: int = 6) -> dict:
    """Write stereo float audio to Ogg Vorbis via ffmpeg and return loudness stats."""
    path.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile(suffix=".wav", delete=False) as tmp:
        tmp_path = Path(tmp.name)
    try:
        stats = write_wav_pcm16(tmp_path, stereo, sr)
        cmd = [
            "ffmpeg", "-y", "-v", "error",
            "-i", str(tmp_path),
            "-c:a", "libvorbis", "-q:a", str(quality),
            str(path),
        ]
        subprocess.run(cmd, check=True)
        stats["file"] = str(path.relative_to(ROOT))
        stats["bytes"] = path.stat().st_size
        return stats
    finally:
        if tmp_path.exists():
            tmp_path.unlink()


def db_to_lin(db: float) -> float:
    return 10.0 ** (db / 20.0)


def apply_fades(x: np.ndarray, sr: int, fade_in_ms: float = 3.0, fade_out_ms: float = 20.0) -> np.ndarray:
    y = x.copy()
    n = len(y)
    fi = min(n, max(0, int(sr * fade_in_ms / 1000.0)))
    fo = min(n, max(0, int(sr * fade_out_ms / 1000.0)))
    if fi > 1:
        ramp = 0.5 - 0.5 * np.cos(np.linspace(0, np.pi, fi))
        if y.ndim == 2:
            y[:fi] *= ramp[:, None]
        else:
            y[:fi] *= ramp
    if fo > 1:
        ramp = 0.5 + 0.5 * np.cos(np.linspace(0, np.pi, fo))
        if y.ndim == 2:
            y[-fo:] *= ramp[:, None]
        else:
            y[-fo:] *= ramp
    return y


def normalize_rms_with_peak_ceiling(x: np.ndarray, target_rms_db: float, max_peak_db: float = -2.0) -> np.ndarray:
    """Normalize active signal RMS toward target_rms_db while respecting max_peak_db with gentle soft-knee."""
    y = x - np.mean(x, axis=0, keepdims=True) if x.ndim == 2 else x - np.mean(x)
    # Measure active RMS (samples above -42 dB relative to peak) so silence tails don't skew loudness
    abs_y = np.abs(y) if y.ndim == 1 else np.max(np.abs(y), axis=1)
    p = float(np.max(abs_y)) if abs_y.size else 0.0
    if p < 1e-8:
        return y
    mask = abs_y >= p * 0.02
    active = y[mask] if np.any(mask) else y
    active_rms = float(np.sqrt(np.mean(active * active)))
    if active_rms < 1e-8:
        return y

    desired_gain = db_to_lin(target_rms_db) / active_rms
    y = y * desired_gain

    ceil = db_to_lin(max_peak_db)
    new_peak = float(np.max(np.abs(y)))
    if new_peak > ceil:
        # Soft-knee transparent limiting above 0.75 * ceil
        knee = ceil * 0.72
        over = np.maximum(0.0, np.abs(y) - knee)
        headroom = ceil - knee
        shaped = knee + headroom * np.tanh(over / max(headroom, 1e-6))
        y = np.sign(y) * np.where(np.abs(y) > knee, shaped, np.abs(y))
        # Final exact ceiling trim if needed
        p2 = float(np.max(np.abs(y)))
        if p2 > ceil:
            y *= ceil / p2
    return y


def one_pole_lowpass(x: np.ndarray, sr: int, cutoff_hz: float) -> np.ndarray:
    """Fast FFT-based smooth lowpass filter."""
    n = len(x)
    freqs = np.fft.rfftfreq(n, 1.0 / sr)
    h = 1.0 / np.sqrt(1.0 + (freqs / max(20.0, cutoff_hz)) ** 4)
    if x.ndim == 2:
        out = np.empty_like(x)
        for c in range(x.shape[1]):
            out[:, c] = np.fft.irfft(np.fft.rfft(x[:, c]) * h, n=n)
        return out
    return np.fft.irfft(np.fft.rfft(x) * h, n=n)


def one_pole_highpass(x: np.ndarray, sr: int, cutoff_hz: float) -> np.ndarray:
    n = len(x)
    freqs = np.fft.rfftfreq(n, 1.0 / sr)
    h = 1.0 / np.sqrt(1.0 + (max(10.0, cutoff_hz) / np.maximum(freqs, 1e-6)) ** 4)
    h[0] = 0.0
    if x.ndim == 2:
        out = np.empty_like(x)
        for c in range(x.shape[1]):
            out[:, c] = np.fft.irfft(np.fft.rfft(x[:, c]) * h, n=n)
        return out
    return np.fft.irfft(np.fft.rfft(x) * h, n=n)


def bandpass(x: np.ndarray, sr: int, lo_hz: float, hi_hz: float) -> np.ndarray:
    return one_pole_lowpass(one_pole_highpass(x, sr, lo_hz), sr, hi_hz)


def make_seamless_loop(x: np.ndarray, sr: int, crossfade_sec: float = 1.5) -> np.ndarray:
    """Fold the tail into the start with equal-power crossfade for an imperceptible loop."""
    cf = min(len(x) // 3, int(sr * crossfade_sec))
    if cf <= 1:
        return x
    body_len = len(x) - cf
    out = x[:body_len].copy()
    t = np.linspace(0.0, 0.5 * np.pi, cf)
    fade_in = np.sin(t)
    fade_out = np.cos(t)
    if x.ndim == 2:
        fade_in = fade_in[:, None]
        fade_out = fade_out[:, None]
    out[:cf] = out[:cf] * fade_in + x[body_len:] * fade_out
    return out


# ---------------------------------------------------------------------------
# PART 1: Remaster existing GameplaySfx & EnemyCreature clips
# ---------------------------------------------------------------------------

def remaster_existing_assets(report: list) -> None:
    print("[1/3] Remastering existing GameplaySfx & EnemyCreature clips...")

    # Remaster rules: (filename, target_active_rms_db, max_peak_db, fade_in_ms, fade_out_ms, highpass_hz)
    sfx_targets = {
        "BladeSwing.wav": (-16.5, -2.5, 3.0, 25.0, 75.0),
        "Attack.wav": (-16.5, -2.5, 3.0, 25.0, 75.0),
        "ImpactFlesh.wav": (-15.0, -2.0, 2.0, 20.0, 45.0),
        "ImpactMetal.wav": (-16.0, -2.5, 2.0, 25.0, 60.0),
        "ImpactWood.wav": (-16.0, -2.5, 2.0, 20.0, 55.0),
        "Hurt.wav": (-17.5, -3.0, 3.0, 25.0, 60.0),
        "MeadowBed.wav": (-24.5, -7.5, 0.0, 0.0, 45.0),
        "FireBed.wav": (-24.5, -7.5, 0.0, 0.0, 80.0),
        "BirdAccent01.wav": (-21.0, -5.5, 12.0, 45.0, 320.0),
        "BirdAccent02.wav": (-21.0, -5.5, 12.0, 45.0, 320.0),
        "BirdAccent03.wav": (-21.0, -5.5, 12.0, 45.0, 320.0),
    }

    for fname, (rms_db, peak_db, fi, fo, hp) in sfx_targets.items():
        path = GAMEPLAY_SFX_DIR / fname
        if not path.exists():
            continue
        arr, sr = read_wav_float(path)
        if hp > 0:
            arr = one_pole_highpass(arr, sr, hp)
        if fname.endswith("Bed.wav"):
            # Preserve seamless loop while taming stray micro-spikes so Day/Night/Haunted beds share the same RMS floor.
            rms = float(np.sqrt(np.mean(arr * arr)))
            if rms > 1e-8:
                arr = arr * (db_to_lin(rms_db) / rms)
            ceil = db_to_lin(peak_db)
            knee = ceil * 0.65
            mag = np.abs(arr)
            over = np.maximum(0.0, mag - knee)
            headroom = max(ceil - knee, 1e-6)
            arr = np.sign(arr) * np.where(mag > knee, knee + headroom * np.tanh(over / headroom), mag)
            # Re-check RMS after soft-knee limiting (second gentle pass)
            rms2 = float(np.sqrt(np.mean(arr * arr)))
            if rms2 > 1e-8:
                arr = arr * (db_to_lin(rms_db) / rms2)
            pk = float(np.max(np.abs(arr)))
            if pk > ceil:
                arr *= ceil / pk
        else:
            arr = normalize_rms_with_peak_ceiling(arr, rms_db, peak_db)
            arr = apply_fades(arr, sr, fi, fo)
        out = arr[:, 0] if arr.shape[1] == 1 else arr
        report.append(write_wav_pcm16(path, out, sr))

    # Remaster EnemyCreature clips from harsh -11.8..-14dB to cohesive -18.0dB RMS @ 48kHz
    for path in sorted(ENEMY_AUDIO_DIR.glob("*.wav")):
        arr, sr = read_wav_float(path)
        mono = arr[:, 0]
        if sr != SFX_SR:
            mono = read_excerpt_mono(path, 0.0, len(mono) / sr, SFX_SR)
            sr = SFX_SR
        mono = one_pole_highpass(mono, sr, 65.0)
        mono = one_pole_lowpass(mono, sr, 10500.0)
        mono = normalize_rms_with_peak_ceiling(mono, -18.0, -3.0)
        mono = apply_fades(mono, sr, 3.0, 22.0)
        report.append(write_wav_pcm16(path, mono, sr))


# ---------------------------------------------------------------------------
# PART 2: Build Curated New SFX (Combat, Movement, Progression, UI, Ambience)
# ---------------------------------------------------------------------------

def synth_bell_note(freq: float, dur: float, sr: int = SFX_SR, brightness: float = 1.0) -> np.ndarray:
    t = np.arange(int(sr * dur)) / sr
    out = np.zeros_like(t)
    # Warm celesta / harp-bell partials
    partials = [
        (1.0, 1.00, 3.2),
        (2.0, 0.42 * brightness, 5.5),
        (3.0, 0.18 * brightness, 8.2),
        (4.02, 0.09 * brightness, 11.0),
        (5.4, 0.04 * brightness, 15.0),
    ]
    attack = np.minimum(1.0, t / 0.004)
    for mult, amp, decay in partials:
        if freq * mult < sr * 0.45:
            out += amp * np.sin(2.0 * np.pi * freq * mult * t) * np.exp(-decay * t)
    return out * attack


def synth_harp_pluck(freq: float, dur: float, sr: int = SFX_SR, bright: float = 0.75) -> np.ndarray:
    """Warm plucked string using Karplus-Strong with damped low-pass loop."""
    n = int(sr * dur)
    delay = max(2, int(round(sr / freq)))
    rng = np.random.default_rng(int(freq * 100) % 99991)
    buf = rng.uniform(-1.0, 1.0, delay)
    # Shape initial pluck (softer finger pluck)
    for _ in range(2):
        buf = 0.25 * np.roll(buf, 1) + 0.5 * buf + 0.25 * np.roll(buf, -1)
    buf -= np.mean(buf)
    out = np.zeros(n, dtype=np.float64)
    damp = 0.994 - (1.0 - bright) * 0.006
    # Vector-friendly block Karplus-Strong
    pos = 0
    prev = buf[-1]
    for i in range(n):
        cur = buf[pos]
        out[i] = cur
        nxt = damp * (0.52 * cur + 0.48 * prev)
        buf[pos] = nxt
        prev = cur
        pos += 1
        if pos == delay:
            pos = 0
    # Blend gentle warm body fundamental
    t = np.arange(n) / sr
    out = 0.72 * out + 0.28 * np.sin(2.0 * np.pi * freq * t) * np.exp(-2.8 * t)
    return apply_fades(out, sr, 2.0, 30.0)


def synth_warm_chord(freqs: Sequence[float], dur: float, sr: int = SFX_SR,
                     arpeggio_step: float = 0.06, sparkle: float = 0.8) -> np.ndarray:
    n = int(sr * dur)
    out = np.zeros(n, dtype=np.float64)
    for idx, f in enumerate(freqs):
        start = int(idx * arpeggio_step * sr)
        rem = (n - start) / sr
        if rem <= 0.05:
            continue
        pluck = synth_harp_pluck(f, rem, sr, bright=0.8)
        bell = synth_bell_note(f * 2.0, rem, sr, brightness=sparkle) * 0.35
        note = pluck + bell
        out[start:start + len(note)] += note
    return out


def simple_mono_reverb(x: np.ndarray, sr: int, mix: float = 0.25, decay: float = 0.45) -> np.ndarray:
    delays_ms = [23.1, 31.7, 43.3, 57.9]
    wet = np.zeros(len(x) + int(sr * 0.35), dtype=np.float64)
    wet[:len(x)] = x
    acc = np.zeros_like(wet)
    for d_ms in delays_ms:
        d = int(sr * d_ms / 1000.0)
        tap = np.zeros_like(wet)
        g = decay
        src = wet
        for k in range(1, 6):
            shift = d * k
            if shift >= len(tap):
                break
            tap[shift:] += src[:-shift] * (g ** k)
        acc += tap / len(delays_ms)
    acc = one_pole_lowpass(acc, sr, 4800.0)
    out = (1.0 - mix) * wet + mix * acc
    return out[:len(x)]


def build_new_sfx(report: list) -> None:
    print("[2/3] Building curated new Combat, Movement, Progression, Ambience, and UI SFX...")
    rng = np.random.default_rng(20261120)

    # --- 1. Dodge.wav (airy dash whoosh + cloth rustle) ---
    dur = 0.38
    n = int(SFX_SR * dur)
    t = np.arange(n) / SFX_SR
    env = np.sin(np.pi * np.clip(t / dur, 0, 1)) ** 1.35 * np.exp(-3.2 * t)
    noise = rng.standard_normal(n)
    whoosh_lo = bandpass(noise, SFX_SR, 180, 950) * env
    whoosh_hi = bandpass(rng.standard_normal(n), SFX_SR, 1200, 4200) * (env ** 1.5) * 0.55
    # Subtle downward pitch air sweep
    sweep = np.sin(2 * np.pi * (240 * t - 140 * t * t)) * np.exp(-9.0 * t) * 0.25
    ef_path = FREESFX_DIR / "SonnissGDC2026" / "Magic" / "EnergyFlow.wav"
    if ef_path.exists():
        ef = read_excerpt_mono(ef_path, 0.35, dur, SFX_SR)
        ef = bandpass(ef, SFX_SR, 250, 3600) * env
        dodge = 0.55 * whoosh_lo + 0.35 * whoosh_hi + 0.45 * ef + sweep
    else:
        dodge = whoosh_lo + whoosh_hi + sweep
    dodge = normalize_rms_with_peak_ceiling(apply_fades(dodge, SFX_SR, 4.0, 35.0), -18.5, -3.0)
    report.append(write_wav_pcm16(GAMEPLAY_SFX_DIR / "Dodge.wav", dodge, SFX_SR))

    # --- 2. Guard.wav (solid shield clang + bright protective ward ring) ---
    dur = 0.48
    n = int(SFX_SR * dur)
    t = np.arange(n) / SFX_SR
    sw_path = FREESFX_DIR / "SonnissGDC2026" / "Combat" / "SwordImpact.wav"
    ward = (synth_bell_note(523.25, dur, SFX_SR, 0.9) * 0.5
            + synth_bell_note(783.99, dur, SFX_SR, 0.7) * 0.35
            + np.sin(2 * np.pi * 130.8 * t) * np.exp(-14.0 * t) * 0.45)
    if sw_path.exists():
        clang = read_excerpt_mono(sw_path, 1.45, dur, SFX_SR)
        clang = one_pole_highpass(clang, SFX_SR, 120.0)
        clang = normalize_rms_with_peak_ceiling(clang, -18.0, -4.0)
        guard = 0.70 * clang + 0.48 * normalize_rms_with_peak_ceiling(ward, -19.0, -5.0)
    else:
        guard = ward
    guard = normalize_rms_with_peak_ceiling(apply_fades(guard, SFX_SR, 2.0, 40.0), -16.5, -2.5)
    report.append(write_wav_pcm16(GAMEPLAY_SFX_DIR / "Guard.wav", guard, SFX_SR))

    # --- 3. Heal.wav (warm restorative shimmer + ascending chimes) ---
    dur = 1.25
    n = int(SFX_SR * dur)
    t = np.arange(n) / SFX_SR
    heal_chimes = synth_warm_chord([523.25, 659.25, 783.99, 1046.5, 1318.5], dur, SFX_SR, arpeggio_step=0.065, sparkle=1.0)
    shimmer_pad = (np.sin(2 * np.pi * 523.25 * t) + 0.6 * np.sin(2 * np.pi * 783.99 * t)) * np.sin(np.pi * t / dur) * np.exp(-1.8 * t) * 0.25
    at_path = FREESFX_DIR / "SonnissGDC2026" / "Magic" / "AstralTravel.wav"
    if at_path.exists():
        at = read_excerpt_mono(at_path, 2.0, dur, SFX_SR)
        at = bandpass(at, SFX_SR, 450, 6500) * np.sin(np.pi * t / dur)
        heal = 0.72 * normalize_rms_with_peak_ceiling(heal_chimes + shimmer_pad, -18.0, -3.5) + 0.35 * normalize_rms_with_peak_ceiling(at, -22.0, -6.0)
    else:
        heal = heal_chimes + shimmer_pad
    heal = simple_mono_reverb(heal, SFX_SR, mix=0.28, decay=0.45)
    heal = normalize_rms_with_peak_ceiling(apply_fades(heal, SFX_SR, 10.0, 120.0), -18.0, -3.0)
    report.append(write_wav_pcm16(GAMEPLAY_SFX_DIR / "Heal.wav", heal, SFX_SR))

    # --- 4. PlayerDeath.wav (solemn low thud + descending resonant drop) ---
    dur = 1.15
    n = int(SFX_SR * dur)
    t = np.arange(n) / SFX_SR
    sub = np.sin(2 * np.pi * (110.0 * np.exp(-1.1 * t)) * t) * np.exp(-3.0 * t)
    chord = (np.sin(2 * np.pi * 220.0 * t) * 0.4
             + np.sin(2 * np.pi * 261.63 * t) * 0.3
             + np.sin(2 * np.pi * 164.81 * t) * 0.35) * np.exp(-2.4 * t)
    thud = bandpass(rng.standard_normal(n), SFX_SR, 50, 320) * np.exp(-12.0 * t) * 1.4
    death = simple_mono_reverb(sub * 0.7 + chord * 0.45 + thud, SFX_SR, mix=0.30, decay=0.50)
    death = normalize_rms_with_peak_ceiling(apply_fades(death, SFX_SR, 4.0, 120.0), -17.5, -2.5)
    report.append(write_wav_pcm16(GAMEPLAY_SFX_DIR / "PlayerDeath.wav", death, SFX_SR))

    # --- 5. Jump.wav (athletic light upward air puff + soft cloth) ---
    dur = 0.24
    n = int(SFX_SR * dur)
    t = np.arange(n) / SFX_SR
    env = np.sin(np.pi * t / dur) ** 1.1 * np.exp(-6.0 * t)
    air = bandpass(rng.standard_normal(n), SFX_SR, 240, 2200) * env
    push = np.sin(2 * np.pi * (135.0 + 180.0 * t) * t) * np.exp(-14.0 * t) * 0.32
    jump = normalize_rms_with_peak_ceiling(apply_fades(air + push, SFX_SR, 3.0, 25.0), -22.0, -5.0)
    report.append(write_wav_pcm16(GAMEPLAY_SFX_DIR / "Jump.wav", jump, SFX_SR))

    # --- 6. Land.wav (grounded impact thump + crisp earth settle) ---
    dur = 0.28
    n = int(SFX_SR * dur)
    t = np.arange(n) / SFX_SR
    thump = np.sin(2 * np.pi * (105.0 * np.exp(-5.0 * t)) * t) * np.exp(-11.0 * t)
    grit = bandpass(rng.standard_normal(n), SFX_SR, 140, 2600) * np.exp(-15.0 * t) * 0.8
    land = normalize_rms_with_peak_ceiling(apply_fades(thump * 0.85 + grit * 0.65, SFX_SR, 2.0, 30.0), -20.0, -4.0)
    report.append(write_wav_pcm16(GAMEPLAY_SFX_DIR / "Land.wav", land, SFX_SR))

    # --- 7. GuardianTelegraph.wav (ominous boss warning horn + danger chime, replaces 440Hz beep!) ---
    dur = 1.05
    n = int(SFX_SR * dur)
    t = np.arange(n) / SFX_SR
    swell = np.sin(np.pi * np.clip(t / dur, 0, 1)) ** 0.7
    # Ominous low brassy fifth (D2 + A2) with subtle tremolo
    horn = (np.sin(2 * np.pi * 73.42 * t) * 0.55
            + np.sin(2 * np.pi * 146.83 * t) * 0.40
            + np.sin(2 * np.pi * 220.0 * t) * 0.25
            + np.sin(2 * np.pi * 293.66 * t) * 0.14) * swell * (0.85 + 0.15 * np.sin(2 * np.pi * 8.0 * t))
    # Clear danger chime pulse at onset so player reacts immediately
    alert = (synth_bell_note(587.33, 0.55, SFX_SR, 1.0) * 0.45
             + synth_bell_note(622.25, 0.55, SFX_SR, 0.8) * 0.22)  # minor second tension
    alert_pad = np.zeros(n)
    alert_pad[:len(alert)] = alert
    roar_path = FREESFX_DIR / "SonnissGDC2026" / "Creatures" / "LargeCreatureRoar.wav"
    if roar_path.exists():
        roar = read_excerpt_mono(roar_path, 0.25, dur, SFX_SR)
        roar = bandpass(roar, SFX_SR, 80, 1800) * swell
        tel = 0.55 * normalize_rms_with_peak_ceiling(horn + alert_pad, -17.0, -3.5) + 0.45 * normalize_rms_with_peak_ceiling(roar, -19.0, -4.5)
    else:
        tel = horn + alert_pad
    tel = simple_mono_reverb(tel, SFX_SR, mix=0.26, decay=0.48)
    tel = normalize_rms_with_peak_ceiling(apply_fades(tel, SFX_SR, 8.0, 90.0), -16.5, -2.5)
    report.append(write_wav_pcm16(GAMEPLAY_SFX_DIR / "GuardianTelegraph.wav", tel, SFX_SR))

    # --- 8. Gather.wav (organic rustle + bright 2-note natural harvest sparkle) ---
    dur = 0.55
    n = int(SFX_SR * dur)
    t = np.arange(n) / SFX_SR
    rustle = bandpass(rng.standard_normal(n), SFX_SR, 700, 4800) * np.exp(-9.0 * t) * 0.35
    chime = synth_warm_chord([659.25, 987.77], dur, SFX_SR, arpeggio_step=0.075, sparkle=0.9)
    gather = simple_mono_reverb(rustle + chime * 0.85, SFX_SR, mix=0.22, decay=0.4)
    gather = normalize_rms_with_peak_ceiling(apply_fades(gather, SFX_SR, 4.0, 50.0), -19.0, -3.5)
    report.append(write_wav_pcm16(GAMEPLAY_SFX_DIR / "Gather.wav", gather, SFX_SR))

    # --- 9. Loot.wav (bright coin/gem pickup sparkle) ---
    dur = 0.62
    loot = synth_warm_chord([880.0, 1174.66, 1760.0], dur, SFX_SR, arpeggio_step=0.055, sparkle=1.1)
    loot = simple_mono_reverb(loot, SFX_SR, mix=0.24, decay=0.42)
    loot = normalize_rms_with_peak_ceiling(apply_fades(loot, SFX_SR, 2.0, 60.0), -18.5, -3.5)
    report.append(write_wav_pcm16(GAMEPLAY_SFX_DIR / "Loot.wav", loot, SFX_SR))

    # --- 10. QuestAccept.wav (parchment rustle + noble warm harp fifth) ---
    dur = 0.90
    n = int(SFX_SR * dur)
    chord = synth_warm_chord([392.0, 493.88, 587.33, 783.99], dur, SFX_SR, arpeggio_step=0.065, sparkle=0.85)
    bp_path = FREESFX_DIR / "SonnissGDC2026" / "Foley" / "BookPages.wav"
    if bp_path.exists():
        page = read_excerpt_mono(bp_path, 0.25, 0.35, SFX_SR)
        page = bandpass(page, SFX_SR, 500, 6000) * np.exp(-6.0 * np.arange(len(page)) / SFX_SR)
        page_pad = np.zeros(n)
        page_pad[:len(page)] = normalize_rms_with_peak_ceiling(page, -22.0, -6.0) * 0.45
        qa = chord + page_pad
    else:
        qa = chord
    qa = simple_mono_reverb(qa, SFX_SR, mix=0.28, decay=0.46)
    qa = normalize_rms_with_peak_ceiling(apply_fades(qa, SFX_SR, 4.0, 80.0), -18.0, -3.0)
    report.append(write_wav_pcm16(GAMEPLAY_SFX_DIR / "QuestAccept.wav", qa, SFX_SR))

    # --- 11. QuestComplete.wav (warm uplifting fantasy triad fanfare) ---
    dur = 1.75
    n = int(SFX_SR * dur)
    notes = [(0.00, 523.25), (0.11, 659.25), (0.22, 783.99), (0.36, 1046.50), (0.36, 659.25), (0.36, 523.25)]
    qc = np.zeros(n)
    for start_s, freq in notes:
        s = int(start_s * SFX_SR)
        rem = (n - s) / SFX_SR
        piece = synth_harp_pluck(freq, rem, SFX_SR, bright=0.85) * 0.65 + synth_bell_note(freq, rem, SFX_SR, 0.9) * 0.55
        qc[s:s + len(piece)] += piece
    qc = simple_mono_reverb(qc, SFX_SR, mix=0.32, decay=0.52)
    qc = normalize_rms_with_peak_ceiling(apply_fades(qc, SFX_SR, 4.0, 180.0), -17.0, -2.5)
    report.append(write_wav_pcm16(GAMEPLAY_SFX_DIR / "QuestComplete.wav", qc, SFX_SR))

    # --- 12. LevelUp.wav (radiant triumphant orchestral MMORPG fanfare) ---
    dur = 2.25
    n = int(SFX_SR * dur)
    t = np.arange(n) / SFX_SR
    lu = np.zeros(n)
    # Rising D major fanfare arpeggio + lush final D major9 chord
    seq = [
        (0.00, 293.66, 0.5), (0.08, 369.99, 0.5), (0.16, 440.00, 0.55),
        (0.24, 587.33, 0.65), (0.33, 739.99, 0.7), (0.42, 880.00, 0.75),
        (0.54, 1174.66, 1.0), (0.54, 739.99, 0.65), (0.54, 587.33, 0.7),
        (0.54, 440.00, 0.55), (0.54, 293.66, 0.65), (0.68, 1318.51, 0.55),
    ]
    for start_s, freq, weight in seq:
        s = int(start_s * SFX_SR)
        rem = (n - s) / SFX_SR
        piece = (synth_harp_pluck(freq, rem, SFX_SR, bright=0.9) * 0.6
                 + synth_bell_note(freq, rem, SFX_SR, 1.0) * 0.5) * weight
        lu[s:s + len(piece)] += piece
    # Warm string/brass swell under final chord
    swell_t = np.maximum(0.0, t - 0.45)
    swell_env = np.minimum(1.0, swell_t / 0.25) * np.exp(-1.5 * swell_t) * (t >= 0.45)
    pad = (np.sin(2 * np.pi * 293.66 * t) + 0.7 * np.sin(2 * np.pi * 440.0 * t)
           + 0.6 * np.sin(2 * np.pi * 587.33 * t)) * swell_env * 0.25
    lu = simple_mono_reverb(lu + pad, SFX_SR, mix=0.35, decay=0.55)
    lu = normalize_rms_with_peak_ceiling(apply_fades(lu, SFX_SR, 4.0, 220.0), -16.5, -2.0)
    report.append(write_wav_pcm16(GAMEPLAY_SFX_DIR / "LevelUp.wav", lu, SFX_SR))

    # --- 13. Equip.wav (crisp leather/clasp click) ---
    dur = 0.28
    al_path = FREESFX_DIR / "SonnissGDC2026" / "Foley" / "AntiqueLock.wav"
    if al_path.exists():
        eq = read_excerpt_mono(al_path, 0.20, dur, SFX_SR)
        eq = one_pole_highpass(eq, SFX_SR, 150.0)
    else:
        t = np.arange(int(SFX_SR * dur)) / SFX_SR
        eq = synth_bell_note(440.0, dur, SFX_SR, 0.4) * np.exp(-14.0 * t)
    eq = normalize_rms_with_peak_ceiling(apply_fades(eq, SFX_SR, 2.0, 25.0), -20.0, -4.0)
    report.append(write_wav_pcm16(GAMEPLAY_SFX_DIR / "Equip.wav", eq, SFX_SR))

    # --- 14. UI SFX (Warm wooden/parchment/crystal RPG UI set) ---
    # UiHover: ultra-soft muted wooden micro-tick (60ms)
    t_h = np.arange(int(SFX_SR * 0.055)) / SFX_SR
    ui_hover = (np.sin(2 * np.pi * 740.0 * t_h) * 0.6 + np.sin(2 * np.pi * 1480.0 * t_h) * 0.2) * np.exp(-65.0 * t_h)
    ui_hover = normalize_rms_with_peak_ceiling(apply_fades(ui_hover, SFX_SR, 1.5, 10.0), -25.5, -8.0)
    report.append(write_wav_pcm16(GAMEPLAY_SFX_DIR / "UiHover.wav", ui_hover, SFX_SR))

    # UiClick: crisp warm tactile tap (95ms)
    t_c = np.arange(int(SFX_SR * 0.095)) / SFX_SR
    ui_click = (np.sin(2 * np.pi * 620.0 * t_c) * 0.65
                + np.sin(2 * np.pi * 1240.0 * t_c) * 0.28
                + bandpass(rng.standard_normal(len(t_c)), SFX_SR, 900, 3400) * 0.25) * np.exp(-38.0 * t_c)
    ui_click = normalize_rms_with_peak_ceiling(apply_fades(ui_click, SFX_SR, 1.5, 15.0), -22.5, -6.0)
    report.append(write_wav_pcm16(GAMEPLAY_SFX_DIR / "UiClick.wav", ui_click, SFX_SR))

    # UiConfirm: pleasant ascending 2-note chime (260ms)
    ui_confirm = synth_warm_chord([587.33, 880.0], 0.28, SFX_SR, arpeggio_step=0.048, sparkle=0.7)
    ui_confirm = normalize_rms_with_peak_ceiling(apply_fades(ui_confirm, SFX_SR, 2.0, 35.0), -21.0, -5.5)
    report.append(write_wav_pcm16(GAMEPLAY_SFX_DIR / "UiConfirm.wav", ui_confirm, SFX_SR))

    # UiCancel: soft descending 2-note tap (200ms)
    ui_cancel = synth_warm_chord([523.25, 392.0], 0.22, SFX_SR, arpeggio_step=0.045, sparkle=0.45)
    ui_cancel = one_pole_lowpass(ui_cancel, SFX_SR, 3800.0)
    ui_cancel = normalize_rms_with_peak_ceiling(apply_fades(ui_cancel, SFX_SR, 2.0, 30.0), -22.0, -6.0)
    report.append(write_wav_pcm16(GAMEPLAY_SFX_DIR / "UiCancel.wav", ui_cancel, SFX_SR))

    # UiMenuOpen: soft parchment rustle + airy rising fifth (300ms)
    dur_o = 0.30
    open_ch = synth_warm_chord([440.0, 659.25], dur_o, SFX_SR, arpeggio_step=0.04, sparkle=0.6)
    if bp_path.exists():
        pg = read_excerpt_mono(bp_path, 0.60, dur_o, SFX_SR)
        pg = bandpass(pg, SFX_SR, 500, 4500) * np.exp(-8.0 * np.arange(len(pg)) / SFX_SR)
        ui_open = 0.65 * normalize_rms_with_peak_ceiling(open_ch, -22.0, -6.0) + 0.45 * normalize_rms_with_peak_ceiling(pg, -23.0, -7.0)
    else:
        ui_open = open_ch
    ui_open = normalize_rms_with_peak_ceiling(apply_fades(ui_open, SFX_SR, 3.0, 35.0), -21.5, -5.5)
    report.append(write_wav_pcm16(GAMEPLAY_SFX_DIR / "UiMenuOpen.wav", ui_open, SFX_SR))

    # UiMenuClose: gentle descending book close (240ms)
    dur_cl = 0.24
    close_ch = synth_warm_chord([523.25, 349.23], dur_cl, SFX_SR, arpeggio_step=0.038, sparkle=0.35)
    close_ch = one_pole_lowpass(close_ch, SFX_SR, 3200.0)
    ui_close = normalize_rms_with_peak_ceiling(apply_fades(close_ch, SFX_SR, 3.0, 35.0), -22.5, -6.0)
    report.append(write_wav_pcm16(GAMEPLAY_SFX_DIR / "UiMenuClose.wav", ui_close, SFX_SR))

    # UiTabSwitch: light crisp page flick (120ms)
    t_tab = np.arange(int(SFX_SR * 0.12)) / SFX_SR
    ui_tab = (bandpass(rng.standard_normal(len(t_tab)), SFX_SR, 800, 4200) * 0.5
              + np.sin(2 * np.pi * 820.0 * t_tab) * 0.35) * np.exp(-28.0 * t_tab)
    ui_tab = normalize_rms_with_peak_ceiling(apply_fades(ui_tab, SFX_SR, 2.0, 20.0), -23.0, -6.5)
    report.append(write_wav_pcm16(GAMEPLAY_SFX_DIR / "UiTabSwitch.wav", ui_tab, SFX_SR))

    # UiError: soft muted low double-thump (260ms, never harsh!)
    dur_e = 0.26
    t_e = np.arange(int(SFX_SR * dur_e)) / SFX_SR
    p1 = np.sin(2 * np.pi * 195.0 * t_e) * np.exp(-26.0 * t_e)
    p2 = np.where(t_e >= 0.095, np.sin(2 * np.pi * 165.0 * (t_e - 0.095)) * np.exp(-24.0 * np.maximum(0.0, t_e - 0.095)), 0.0)
    ui_err = normalize_rms_with_peak_ceiling(apply_fades(p1 + p2, SFX_SR, 3.0, 30.0), -21.0, -5.5)
    report.append(write_wav_pcm16(GAMEPLAY_SFX_DIR / "UiError.wav", ui_err, SFX_SR))

    # ChatNotify: delicate water-drop bell (220ms)
    chat_n = synth_bell_note(1046.5, 0.22, SFX_SR, 0.55)
    chat_n = normalize_rms_with_peak_ceiling(apply_fades(chat_n, SFX_SR, 2.0, 35.0), -23.5, -7.0)
    report.append(write_wav_pcm16(GAMEPLAY_SFX_DIR / "ChatNotify.wav", chat_n, SFX_SR))

    # --- 15. Night & Haunted Ambience Beds + Accents ---
    # NightBed.wav (18s stereo seamless loop: warm night breeze + distant gentle cricket texture)
    dur_amb = 19.5
    n_amb = int(SFX_SR * dur_amb)
    t_amb = np.arange(n_amb) / SFX_SR
    wind_l = bandpass(rng.standard_normal(n_amb), SFX_SR, 75, 420) * (0.75 + 0.25 * np.sin(2 * np.pi * 0.11 * t_amb))
    wind_r = bandpass(rng.standard_normal(n_amb), SFX_SR, 75, 420) * (0.75 + 0.25 * np.sin(2 * np.pi * 0.11 * t_amb + 1.4))
    # Gentle distant cricket pulse (~4.1 kHz soft trill, subtle and pleasant)
    cr_gate = np.maximum(0.0, np.sin(2 * np.pi * 2.1 * t_amb)) ** 2 * (0.5 + 0.5 * np.sin(2 * np.pi * 0.23 * t_amb))
    cr_l = np.sin(2 * np.pi * 4150.0 * t_amb + 0.3 * np.sin(2 * np.pi * 36.0 * t_amb)) * cr_gate * 0.045
    cr_r = np.sin(2 * np.pi * 4280.0 * t_amb + 0.3 * np.sin(2 * np.pi * 38.0 * t_amb)) * np.roll(cr_gate, 9000) * 0.042
    night_stereo = np.stack([wind_l * 0.7 + cr_l, wind_r * 0.7 + cr_r], axis=1)
    night_stereo = make_seamless_loop(night_stereo, SFX_SR, 1.5)
    rms = float(np.sqrt(np.mean(night_stereo * night_stereo)))
    night_stereo = night_stereo * (db_to_lin(-25.5) / max(rms, 1e-8))
    report.append(write_wav_pcm16(GAMEPLAY_SFX_DIR / "NightBed.wav", night_stereo, SFX_SR))

    # NightAccent01.wav (soft distant owl "hoo-hooo")
    dur_owl = 2.2
    t_owl = np.arange(int(SFX_SR * dur_owl)) / SFX_SR
    e1 = np.exp(-((t_owl - 0.25) / 0.10) ** 2)
    e2 = np.exp(-((t_owl - 0.92) / 0.28) ** 2)
    f_owl = 395.0 - 18.0 * np.clip((t_owl - 0.65) / 0.6, 0, 1)
    owl = (np.sin(2 * np.pi * f_owl * t_owl) + 0.15 * np.sin(2 * np.pi * f_owl * 2.0 * t_owl)) * (0.75 * e1 + e2)
    owl = simple_mono_reverb(owl, SFX_SR, mix=0.40, decay=0.55)
    owl = normalize_rms_with_peak_ceiling(apply_fades(owl, SFX_SR, 20.0, 180.0), -23.0, -7.0)
    report.append(write_wav_pcm16(GAMEPLAY_SFX_DIR / "NightAccent01.wav", owl, SFX_SR))

    # HauntedBed.wav (18s stereo seamless loop: hollow dark wind + subtle eerie low resonance)
    hw_l = bandpass(rng.standard_normal(n_amb), SFX_SR, 55, 620) * (0.65 + 0.35 * np.sin(2 * np.pi * 0.09 * t_amb))
    hw_r = bandpass(rng.standard_normal(n_amb), SFX_SR, 55, 620) * (0.65 + 0.35 * np.sin(2 * np.pi * 0.09 * t_amb + 1.8))
    whistle_env = (0.5 + 0.5 * np.sin(2 * np.pi * 0.14 * t_amb)) ** 2
    wh_l = bandpass(rng.standard_normal(n_amb), SFX_SR, 540, 660) * whistle_env * 0.35
    wh_r = bandpass(rng.standard_normal(n_amb), SFX_SR, 510, 620) * np.roll(whistle_env, 24000) * 0.35
    drone = (np.sin(2 * np.pi * 69.30 * t_amb) * 0.14 + np.sin(2 * np.pi * 103.83 * t_amb) * 0.08) * (0.7 + 0.3 * np.sin(2 * np.pi * 0.07 * t_amb))
    haunted_stereo = np.stack([hw_l + wh_l + drone, hw_r + wh_r + drone], axis=1)
    haunted_stereo = make_seamless_loop(haunted_stereo, SFX_SR, 1.5)
    rms = float(np.sqrt(np.mean(haunted_stereo * haunted_stereo)))
    haunted_stereo = haunted_stereo * (db_to_lin(-25.0) / max(rms, 1e-8))
    report.append(write_wav_pcm16(GAMEPLAY_SFX_DIR / "HauntedBed.wav", haunted_stereo, SFX_SR))


# ---------------------------------------------------------------------------
# PART 3: Original Fantasy MMORPG BGM Composer (6 Seamless Looping Tracks)
# ---------------------------------------------------------------------------

def midi_to_hz(note: float) -> float:
    return 440.0 * (2.0 ** ((note - 69.0) / 12.0))


def synth_bgm_harp(freq: float, dur: float, sr: int, vel: float = 0.8) -> np.ndarray:
    """Warm resonant Celtic/concert harp note (fast, clean additive + damped harmonic decay)."""
    n = int(sr * dur)
    if n <= 8:
        return np.zeros(max(1, n))
    t = np.arange(n) / sr
    attack = 1.0 - np.exp(-t / 0.004)
    out = np.zeros(n)
    harmonics = [(1, 1.00, 1.5), (2, 0.48, 2.7), (3, 0.22, 4.4), (4, 0.10, 6.5), (5, 0.045, 9.0)]
    for h, amp, dec in harmonics:
        if freq * h < sr * 0.44:
            out += amp * np.sin(2.0 * np.pi * freq * h * t) * np.exp(-dec * t)
    # Soft finger pluck transient
    pluck_t = np.exp(-t / 0.006)
    out += 0.08 * np.sin(2.0 * np.pi * freq * 3.5 * t) * pluck_t
    return out * attack * vel


def synth_bgm_lute(freq: float, dur: float, sr: int, vel: float = 0.75) -> np.ndarray:
    """Crisp medieval acoustic lute/guitar pluck."""
    n = int(sr * dur)
    if n <= 8:
        return np.zeros(max(1, n))
    t = np.arange(n) / sr
    attack = 1.0 - np.exp(-t / 0.003)
    out = np.zeros(n)
    harmonics = [(1, 0.90, 2.2), (2, 0.65, 3.3), (3, 0.36, 5.0), (4, 0.18, 7.2), (5, 0.08, 10.0), (6, 0.04, 13.0)]
    for h, amp, dec in harmonics:
        if freq * h < sr * 0.44:
            out += amp * np.sin(2.0 * np.pi * freq * h * t) * np.exp(-dec * t)
    return out * attack * vel


def synth_bgm_strings(freq: float, dur: float, sr: int, vel: float = 0.6,
                      attack_s: float = 0.22, release_s: float = 0.35, bright: float = 0.65) -> np.ndarray:
    """Lush detuned bowed string section with subtle vibrato."""
    n = int(sr * dur)
    if n <= 8:
        return np.zeros(max(1, n))
    t = np.arange(n) / sr
    # Smooth ADSR envelope
    a_n = max(1, int(sr * min(attack_s, dur * 0.45)))
    r_n = max(1, int(sr * min(release_s, dur * 0.45)))
    env = np.ones(n)
    env[:a_n] = 0.5 - 0.5 * np.cos(np.linspace(0, np.pi, a_n))
    env[-r_n:] = 0.5 + 0.5 * np.cos(np.linspace(0, np.pi, r_n))
    # Gentle vibrato blooming in
    vib = 0.0035 * np.minimum(1.0, t / 0.45) * np.sin(2.0 * np.pi * 5.2 * t)
    out = np.zeros(n)
    # 3 detuned ensemble voices
    for detune, v_amp in [(-0.004, 0.32), (0.0, 0.40), (0.0045, 0.32)]:
        f0 = freq * (1.0 + detune)
        phase = 2.0 * np.pi * np.cumsum(f0 * (1.0 + vib)) / sr
        voice = (np.sin(phase) * 1.0
                 + np.sin(2 * phase) * (0.48 * bright)
                 + np.sin(3 * phase) * (0.26 * bright)
                 + np.sin(4 * phase) * (0.14 * bright)
                 + np.sin(5 * phase) * (0.07 * bright))
        out += voice * v_amp
    return out * env * vel


def synth_bgm_flute(freq: float, dur: float, sr: int, vel: float = 0.72, breath: float = 0.035) -> np.ndarray:
    """Expressive wooden fantasy flute / ocarina with warm breath & vibrato."""
    n = int(sr * dur)
    if n <= 8:
        return np.zeros(max(1, n))
    t = np.arange(n) / sr
    a_n = max(1, int(sr * min(0.065, dur * 0.3)))
    r_n = max(1, int(sr * min(0.14, dur * 0.35)))
    env = np.ones(n)
    env[:a_n] = np.sin(np.linspace(0, 0.5 * np.pi, a_n))
    env[-r_n:] = np.cos(np.linspace(0, 0.5 * np.pi, r_n))
    vib = 0.0055 * np.minimum(1.0, t / 0.25) * np.sin(2.0 * np.pi * 5.4 * t)
    phase = 2.0 * np.pi * np.cumsum(freq * (1.0 + vib)) / sr
    tone = np.sin(phase) + 0.24 * np.sin(2 * phase) + 0.07 * np.sin(3 * phase)
    rng = np.random.default_rng(int(freq * 13) % 65535)
    air = bandpass(rng.standard_normal(n), sr, freq * 0.9, min(sr * 0.42, freq * 3.5)) * breath
    return (tone + air) * env * vel


def synth_bgm_brass(freq: float, dur: float, sr: int, vel: float = 0.75) -> np.ndarray:
    """Heroic warm French horn / adventure brass lead."""
    n = int(sr * dur)
    if n <= 8:
        return np.zeros(max(1, n))
    t = np.arange(n) / sr
    a_n = max(1, int(sr * min(0.055, dur * 0.3)))
    r_n = max(1, int(sr * min(0.11, dur * 0.35)))
    env = np.ones(n)
    env[:a_n] = np.linspace(0, 1, a_n) ** 0.7
    env[-r_n:] = np.cos(np.linspace(0, 0.5 * np.pi, r_n))
    vib = 0.003 * np.minimum(1.0, t / 0.3) * np.sin(2.0 * np.pi * 5.0 * t)
    phase = 2.0 * np.pi * np.cumsum(freq * (1.0 + vib)) / sr
    # Warm brass harmonic bloom
    bloom = 0.55 + 0.45 * np.minimum(1.0, t / 0.10)
    tone = (np.sin(phase) * 0.95
            + np.sin(2 * phase) * 0.65 * bloom
            + np.sin(3 * phase) * 0.42 * bloom
            + np.sin(4 * phase) * 0.22 * bloom
            + np.sin(5 * phase) * 0.10 * bloom)
    return tone * env * vel


def synth_bgm_celesta(freq: float, dur: float, sr: int, vel: float = 0.55) -> np.ndarray:
    n = int(sr * dur)
    if n <= 8:
        return np.zeros(max(1, n))
    t = np.arange(n) / sr
    att = 1.0 - np.exp(-t / 0.003)
    tone = (np.sin(2 * np.pi * freq * t) * np.exp(-2.4 * t)
            + 0.30 * np.sin(2 * np.pi * freq * 2.0 * t) * np.exp(-4.8 * t)
            + 0.09 * np.sin(2 * np.pi * freq * 4.0 * t) * np.exp(-9.0 * t))
    return tone * att * vel


def synth_bgm_drum(kind: str, sr: int, vel: float = 0.8) -> np.ndarray:
    rng = np.random.default_rng(17 if kind == "kick" else 31)
    if kind == "timpani":
        dur = 0.48
        t = np.arange(int(sr * dur)) / sr
        f = 73.42 + 48.0 * np.exp(-26.0 * t)
        body = np.sin(2 * np.pi * np.cumsum(f) / sr) * np.exp(-6.5 * t)
        skin = bandpass(rng.standard_normal(len(t)), sr, 120, 900) * np.exp(-24.0 * t) * 0.35
        return (body + skin) * vel
    if kind == "frame":
        dur = 0.24
        t = np.arange(int(sr * dur)) / sr
        f = 115.0 + 55.0 * np.exp(-32.0 * t)
        body = np.sin(2 * np.pi * np.cumsum(f) / sr) * np.exp(-12.0 * t)
        tap = bandpass(rng.standard_normal(len(t)), sr, 240, 1800) * np.exp(-35.0 * t) * 0.4
        return (body + tap) * vel
    # light shaker / tambourine
    dur = 0.09
    t = np.arange(int(sr * dur)) / sr
    sh = bandpass(rng.standard_normal(len(t)), sr, 3600, 9500) * np.exp(-42.0 * t)
    return sh * vel * 0.45


def stereo_place(buf: np.ndarray, note: np.ndarray, start_sample: int, pan: float = 0.0) -> None:
    """Add mono note into stereo buffer with equal-power panning and wrap-around for seamless looping!"""
    n_buf = buf.shape[0]
    angle = (np.clip(pan, -1.0, 1.0) + 1.0) * 0.25 * np.pi
    gl = math.cos(angle)
    gr = math.sin(angle)
    idx = start_sample % n_buf
    end = idx + len(note)
    if end <= n_buf:
        buf[idx:end, 0] += note * gl
        buf[idx:end, 1] += note * gr
    else:
        first = n_buf - idx
        buf[idx:, 0] += note[:first] * gl
        buf[idx:, 1] += note[:first] * gr
        rem = len(note) - first
        if rem > n_buf:
            rem = n_buf
        buf[:rem, 0] += note[first:first + rem] * gl
        buf[:rem, 1] += note[first:first + rem] * gr


def circular_stereo_reverb(stereo: np.ndarray, sr: int, mix: float = 0.28, decay: float = 0.48) -> np.ndarray:
    """Lush circular-convolution stereo reverb so seamless loops remain 100% seamless at boundary!"""
    n = stereo.shape[0]
    # Construct warm exponential stereo impulse response (~1.8s)
    ir_len = min(n, int(sr * 1.8))
    t = np.arange(ir_len) / sr
    rng = np.random.default_rng(777)
    env = np.exp(-t / max(0.25, decay * 0.95))
    # Pre-delay 18ms
    pre = int(sr * 0.018)
    ir_l = np.zeros(ir_len)
    ir_r = np.zeros(ir_len)
    ir_l[pre:] = rng.standard_normal(ir_len - pre) * env[:ir_len - pre]
    ir_r[pre:] = rng.standard_normal(ir_len - pre) * env[:ir_len - pre]
    # Early reflections
    for d_ms, g in [(21, 0.35), (34, 0.26), (49, 0.20), (68, 0.14)]:
        d = int(sr * d_ms / 1000.0)
        if d < ir_len:
            ir_l[d] += g
            ir_r[min(ir_len - 1, d + int(sr * 0.004))] += g
    ir_l = one_pole_lowpass(one_pole_highpass(ir_l, sr, 140.0), sr, 4600.0)
    ir_r = one_pole_lowpass(one_pole_highpass(ir_r, sr, 140.0), sr, 4600.0)
    # Normalize IR energy
    ir_l /= max(1e-6, math.sqrt(float(np.sum(ir_l * ir_l))))
    ir_r /= max(1e-6, math.sqrt(float(np.sum(ir_r * ir_r))))

    # Circular FFT convolution (exact periodic wrap -> zero seam!)
    fl = np.fft.rfft(stereo[:, 0])
    fr = np.fft.rfft(stereo[:, 1])
    hl = np.fft.rfft(ir_l, n=n)
    hr = np.fft.rfft(ir_r, n=n)
    wet_l = np.fft.irfft(fl * hl, n=n)
    wet_r = np.fft.irfft(fr * hr, n=n)
    # Subtle stereo cross-feed for hall spaciousness
    out_l = (1.0 - mix) * stereo[:, 0] + mix * (0.82 * wet_l + 0.18 * wet_r)
    out_r = (1.0 - mix) * stereo[:, 1] + mix * (0.82 * wet_r + 0.18 * wet_l)
    return np.stack([out_l, out_r], axis=1)


def master_bgm(stereo: np.ndarray, sr: int, target_rms_db: float = -19.5, max_peak_db: float = -2.5) -> np.ndarray:
    """Gentle mastering EQ, warm stereo balance, and consistent RMS target."""
    y = one_pole_highpass(stereo, sr, 36.0)
    y = one_pole_lowpass(y, sr, 13500.0)
    rms = float(np.sqrt(np.mean(y * y)))
    if rms > 1e-8:
        y = y * (db_to_lin(target_rms_db) / rms)
    ceil = db_to_lin(max_peak_db)
    pk = float(np.max(np.abs(y)))
    if pk > ceil:
        knee = ceil * 0.78
        over = np.maximum(0.0, np.abs(y) - knee)
        hr = ceil - knee
        y = np.sign(y) * np.where(np.abs(y) > knee, knee + hr * np.tanh(over / max(hr, 1e-6)), np.abs(y))
        pk2 = float(np.max(np.abs(y)))
        if pk2 > ceil:
            y *= ceil / pk2
    return y


def compose_title_bgm() -> np.ndarray:
    """BgmTitle: Sweeping, inspiring fantasy adventure theme in D Major (76 BPM, 16 bars, ~50.5s)."""
    bpm = 76.0
    beat = 60.0 / bpm
    bars = 16
    total_beats = bars * 4
    n = int(round(total_beats * beat * BGM_SR))
    buf = np.zeros((n, 2), dtype=np.float64)

    # Progression (16 bars, 1 chord/bar): D - A/C# - Bm7 - F#m7 | G - D/F# - Em7 - A7sus4 |
    #                                     D - A/C# - Bm7 - G    | Em7 - A - Gmaj7 - A9
    chords = [
        (50, [62, 66, 69, 74]), (49, [61, 64, 69, 73]), (47, [59, 62, 66, 69]), (42, [57, 61, 66, 69]),
        (43, [59, 62, 67, 71]), (42, [57, 62, 66, 74]), (40, [59, 62, 64, 67]), (45, [57, 62, 64, 69]),
        (50, [62, 66, 69, 74]), (49, [61, 64, 69, 76]), (47, [59, 62, 66, 71]), (43, [59, 62, 67, 74]),
        (40, [59, 64, 67, 71]), (45, [57, 61, 64, 69]), (43, [59, 62, 66, 71]), (45, [57, 62, 64, 71]),
    ]

    for bar, (bass, notes) in enumerate(chords):
        b0 = bar * 4
        # Lush warm string pad
        stereo_place(buf, synth_bgm_strings(midi_to_hz(bass), 4.2 * beat, BGM_SR, 0.34, 0.35, 0.45, 0.55), int(b0 * beat * BGM_SR), -0.15)
        for ci, mn in enumerate(notes[:3]):
            stereo_place(buf, synth_bgm_strings(midi_to_hz(mn), 4.1 * beat, BGM_SR, 0.16, 0.40, 0.50, 0.50),
                         int(b0 * beat * BGM_SR), -0.35 + 0.35 * ci)
        # Flowing 8th-note harp arpeggio
        arp = [notes[0], notes[1], notes[2], notes[3], notes[2], notes[1], notes[3], notes[2]]
        for step, mn in enumerate(arp):
            pos = int((b0 + step * 0.5) * beat * BGM_SR)
            stereo_place(buf, synth_bgm_harp(midi_to_hz(mn), 1.8 * beat, BGM_SR, 0.24 if step % 2 == 0 else 0.18), pos, -0.45 + 0.12 * (step % 4))
        # Subtle celesta sparkle on bars 4, 8, 12, 16
        if bar % 4 == 3:
            for si, mn in enumerate([notes[2] + 12, notes[3] + 12]):
                stereo_place(buf, synth_bgm_celesta(midi_to_hz(mn), 2.0 * beat, BGM_SR, 0.14), int((b0 + 2.0 + si * 0.5) * beat * BGM_SR), 0.45)

    # Soaring fantasy flute & horn melody (bars 1-16)
    # Format: (beat_pos, midi_note, dur_beats, inst)
    melody = [
        # Phrase A (flute, gentle and wondrous)
        (0.0, 74, 1.5, "flute"), (1.5, 76, 0.5, "flute"), (2.0, 78, 2.0, "flute"),
        (4.0, 76, 1.5, "flute"), (5.5, 74, 0.5, "flute"), (6.0, 73, 2.0, "flute"),
        (8.0, 74, 1.0, "flute"), (9.0, 78, 1.0, "flute"), (10.0, 81, 2.0, "flute"),
        (12.0, 78, 3.0, "flute"),
        (16.0, 79, 1.5, "flute"), (17.5, 78, 0.5, "flute"), (18.0, 76, 1.0, "flute"), (19.0, 74, 1.0, "flute"),
        (20.0, 78, 2.0, "flute"), (22.0, 74, 2.0, "flute"),
        (24.0, 76, 1.5, "flute"), (25.5, 74, 0.5, "flute"), (26.0, 71, 2.0, "flute"),
        (28.0, 73, 3.5, "flute"),
        # Phrase B (heroic horn + high flute echo)
        (32.0, 74, 1.5, "brass"), (33.5, 78, 0.5, "brass"), (34.0, 81, 2.0, "brass"),
        (36.0, 83, 1.5, "brass"), (37.5, 81, 0.5, "brass"), (38.0, 76, 2.0, "brass"),
        (40.0, 78, 1.5, "brass"), (41.5, 76, 0.5, "brass"), (42.0, 74, 2.0, "brass"),
        (44.0, 79, 2.0, "brass"), (46.0, 78, 2.0, "brass"),
        (48.0, 76, 1.5, "flute"), (49.5, 78, 0.5, "flute"), (50.0, 79, 2.0, "flute"),
        (52.0, 81, 2.0, "flute"), (54.0, 76, 2.0, "flute"),
        (56.0, 78, 1.5, "flute"), (57.5, 76, 0.5, "flute"), (58.0, 74, 2.0, "flute"),
        (60.0, 73, 1.5, "flute"), (61.5, 74, 2.2, "flute"),
    ]
    for bpos, mn, db, inst in melody:
        pos = int(bpos * beat * BGM_SR)
        if inst == "flute":
            stereo_place(buf, synth_bgm_flute(midi_to_hz(mn), db * beat * 1.04, BGM_SR, 0.30), pos, 0.12)
        else:
            stereo_place(buf, synth_bgm_brass(midi_to_hz(mn - 12), db * beat * 1.04, BGM_SR, 0.24), pos, -0.18)
            stereo_place(buf, synth_bgm_flute(midi_to_hz(mn), db * beat * 1.04, BGM_SR, 0.16), pos, 0.22)

    buf = circular_stereo_reverb(buf, BGM_SR, mix=0.34, decay=0.56)
    return master_bgm(buf, BGM_SR, target_rms_db=-19.5)


def compose_town_day_bgm() -> np.ndarray:
    """BgmTownDay: Bright, cozy medieval fantasy village in G Major (96 BPM, 20 bars, ~50s)."""
    bpm = 96.0
    beat = 60.0 / bpm
    bars = 20
    n = int(round(bars * 4 * beat * BGM_SR))
    buf = np.zeros((n, 2), dtype=np.float64)

    # Cozy pastoral chord cycle: G - D/F# - Em7 - C | G - Am7 - D7 - G |
    #                            C - G/B - Am7 - D | Em - Bm - C - D | G - C - Am7 - D7
    chords = [
        (43, [55, 59, 62, 67]), (42, [54, 57, 62, 66]), (40, [55, 59, 64, 67]), (48, [55, 60, 64, 67]),
        (43, [55, 59, 62, 67]), (45, [57, 60, 64, 67]), (50, [57, 60, 62, 66]), (43, [55, 59, 62, 67]),
        (48, [55, 60, 64, 67]), (47, [55, 59, 62, 67]), (45, [57, 60, 64, 67]), (50, [57, 62, 66, 69]),
        (40, [55, 59, 64, 67]), (47, [54, 59, 62, 66]), (48, [55, 60, 64, 67]), (50, [57, 62, 66, 69]),
        (43, [55, 59, 62, 67]), (48, [55, 60, 64, 67]), (45, [57, 60, 64, 67]), (50, [57, 60, 62, 66]),
    ]

    for bar, (bass, notes) in enumerate(chords):
        b0 = bar * 4
        # Pizzicato / warm plucked bass on beats 1 and 3
        stereo_place(buf, synth_bgm_lute(midi_to_hz(bass), 1.6 * beat, BGM_SR, 0.36), int(b0 * beat * BGM_SR), -0.1)
        stereo_place(buf, synth_bgm_lute(midi_to_hz(bass + 7), 1.4 * beat, BGM_SR, 0.24), int((b0 + 2.0) * beat * BGM_SR), -0.1)
        # Bouncy medieval lute strumming pattern
        pattern = [(0.0, notes[0], 0.24), (0.5, notes[2], 0.16), (1.0, notes[1], 0.20), (1.5, notes[3], 0.18),
                   (2.0, notes[0], 0.22), (2.5, notes[2], 0.16), (3.0, notes[1], 0.19), (3.5, notes[2], 0.15)]
        for off, mn, vel in pattern:
            stereo_place(buf, synth_bgm_lute(midi_to_hz(mn), 1.2 * beat, BGM_SR, vel), int((b0 + off) * beat * BGM_SR), -0.35)
        # Soft warm string cushion on bars 8-19
        if bar >= 8:
            for ci, mn in enumerate(notes[1:3]):
                stereo_place(buf, synth_bgm_strings(midi_to_hz(mn), 4.0 * beat, BGM_SR, 0.11, 0.35, 0.4, 0.45),
                             int(b0 * beat * BGM_SR), 0.30 - 0.15 * ci)
        # Gentle rustic frame drum & shaker pulse
        stereo_place(buf, synth_bgm_drum("frame", BGM_SR, 0.18), int(b0 * beat * BGM_SR), 0.18)
        stereo_place(buf, synth_bgm_drum("shaker", BGM_SR, 0.12), int((b0 + 1.0) * beat * BGM_SR), 0.35)
        stereo_place(buf, synth_bgm_drum("frame", BGM_SR, 0.12), int((b0 + 2.5) * beat * BGM_SR), 0.18)
        stereo_place(buf, synth_bgm_drum("shaker", BGM_SR, 0.11), int((b0 + 3.0) * beat * BGM_SR), 0.35)

    # Cheerful wooden flute village melody
    melody = [
        (0.0, 74, 1.0), (1.0, 76, 0.5), (1.5, 79, 1.5), (3.0, 76, 1.0),
        (4.0, 74, 1.5), (5.5, 71, 0.5), (6.0, 69, 2.0),
        (8.0, 71, 1.0), (9.0, 74, 1.0), (10.0, 76, 1.5), (11.5, 74, 0.5),
        (12.0, 72, 2.5), (14.5, 71, 1.5),
        (16.0, 74, 1.0), (17.0, 79, 1.0), (18.0, 78, 1.0), (19.0, 76, 1.0),
        (20.0, 72, 1.5), (21.5, 74, 0.5), (22.0, 76, 2.0),
        (24.0, 74, 1.0), (25.0, 72, 1.0), (26.0, 71, 1.0), (27.0, 69, 1.0),
        (28.0, 67, 3.0),
        # B section (bright & airy)
        (32.0, 76, 1.5), (33.5, 79, 0.5), (34.0, 81, 1.5), (35.5, 79, 0.5),
        (36.0, 79, 1.5), (37.5, 76, 0.5), (38.0, 74, 2.0),
        (40.0, 72, 1.0), (41.0, 74, 1.0), (42.0, 76, 1.0), (43.0, 79, 1.0),
        (44.0, 78, 3.0),
        (48.0, 79, 1.5), (49.5, 78, 0.5), (50.0, 76, 1.0), (51.0, 74, 1.0),
        (52.0, 74, 1.5), (53.5, 71, 0.5), (54.0, 71, 2.0),
        (56.0, 72, 1.0), (57.0, 74, 1.0), (58.0, 76, 1.5), (59.5, 74, 0.5),
        (60.0, 74, 3.0),
        # Coda turnaround
        (64.0, 71, 1.0), (65.0, 74, 1.0), (66.0, 79, 2.0),
        (68.0, 76, 1.5), (69.5, 74, 0.5), (70.0, 72, 2.0),
        (72.0, 71, 1.0), (73.0, 69, 1.0), (74.0, 71, 1.0), (75.0, 72, 1.0),
        (76.0, 74, 3.0),
    ]
    for bpos, mn, db in melody:
        stereo_place(buf, synth_bgm_flute(midi_to_hz(mn), db * beat * 1.02, BGM_SR, 0.30), int(bpos * beat * BGM_SR), 0.15)
        # Gentle harp double on downbeats
        if abs(bpos - round(bpos)) < 0.01 and int(round(bpos)) % 4 == 0:
            stereo_place(buf, synth_bgm_harp(midi_to_hz(mn), 1.5 * beat, BGM_SR, 0.16), int(bpos * beat * BGM_SR), 0.38)

    buf = circular_stereo_reverb(buf, BGM_SR, mix=0.26, decay=0.45)
    return master_bgm(buf, BGM_SR, target_rms_db=-19.5)


def compose_town_night_bgm() -> np.ndarray:
    """BgmTownNight: Serene starlit lantern town in E Minor / G Major (68 BPM, 16 bars, ~56.5s)."""
    bpm = 68.0
    beat = 60.0 / bpm
    bars = 16
    n = int(round(bars * 4 * beat * BGM_SR))
    buf = np.zeros((n, 2), dtype=np.float64)

    chords = [
        (40, [59, 64, 67, 71]), (48, [60, 64, 67, 71]), (43, [59, 62, 67, 71]), (42, [57, 62, 66, 69]),
        (40, [59, 64, 67, 71]), (45, [57, 60, 64, 67]), (47, [59, 62, 66, 71]), (40, [59, 64, 67, 71]),
        (48, [60, 64, 67, 71]), (50, [57, 62, 66, 69]), (47, [59, 62, 66, 71]), (40, [59, 64, 67, 71]),
        (45, [57, 60, 64, 69]), (47, [59, 62, 66, 69]), (48, [60, 64, 67, 71]), (47, [59, 62, 66, 69]),
    ]

    for bar, (bass, notes) in enumerate(chords):
        b0 = bar * 4
        # Hushed warm cello pad
        stereo_place(buf, synth_bgm_strings(midi_to_hz(bass), 4.3 * beat, BGM_SR, 0.30, 0.55, 0.65, 0.35), int(b0 * beat * BGM_SR), -0.20)
        stereo_place(buf, synth_bgm_strings(midi_to_hz(notes[1]), 4.2 * beat, BGM_SR, 0.14, 0.60, 0.65, 0.30), int(b0 * beat * BGM_SR), 0.25)
        # Delicate slow harp arpeggio
        for step, mn in enumerate([notes[0], notes[1], notes[2], notes[3], notes[2], notes[1]]):
            off = step * (4.0 / 6.0)
            stereo_place(buf, synth_bgm_harp(midi_to_hz(mn), 2.4 * beat, BGM_SR, 0.20), int((b0 + off) * beat * BGM_SR), -0.4 + 0.16 * step)
        # Starlight celesta chime on beat 1 and 3.5
        stereo_place(buf, synth_bgm_celesta(midi_to_hz(notes[3] + 12), 2.8 * beat, BGM_SR, 0.14), int((b0 + 0.5) * beat * BGM_SR), 0.42)
        if bar % 2 == 1:
            stereo_place(buf, synth_bgm_celesta(midi_to_hz(notes[2] + 12), 2.4 * beat, BGM_SR, 0.11), int((b0 + 3.0) * beat * BGM_SR), -0.38)

    # Tranquil breathy nocturnal flute
    melody = [
        (2.0, 71, 2.0), (4.0, 72, 1.5), (5.5, 71, 0.5), (6.0, 67, 2.0),
        (8.0, 74, 2.0), (10.0, 71, 2.0), (12.0, 69, 3.5),
        (18.0, 76, 1.5), (19.5, 74, 0.5), (20.0, 72, 2.0), (22.0, 71, 2.0),
        (24.0, 69, 1.5), (25.5, 71, 0.5), (26.0, 66, 2.0), (28.0, 67, 3.5),
        (34.0, 79, 2.0), (36.0, 78, 1.5), (37.5, 76, 0.5), (38.0, 74, 2.0),
        (40.0, 71, 2.0), (42.0, 74, 2.0), (44.0, 76, 3.0),
        (50.0, 72, 1.5), (51.5, 71, 0.5), (52.0, 69, 2.0), (54.0, 71, 2.0),
        (56.0, 67, 2.0), (58.0, 69, 1.5), (60.0, 71, 3.5),
    ]
    for bpos, mn, db in melody:
        stereo_place(buf, synth_bgm_flute(midi_to_hz(mn), db * beat * 1.05, BGM_SR, 0.24, breath=0.045), int(bpos * beat * BGM_SR), 0.08)

    buf = circular_stereo_reverb(buf, BGM_SR, mix=0.40, decay=0.62)
    return master_bgm(buf, BGM_SR, target_rms_db=-21.0)


def compose_field_bgm() -> np.ndarray:
    """BgmField: Expansive open-sky adventure in C Major / A Minor (104 BPM, 20 bars, ~46s)."""
    bpm = 104.0
    beat = 60.0 / bpm
    bars = 20
    n = int(round(bars * 4 * beat * BGM_SR))
    buf = np.zeros((n, 2), dtype=np.float64)

    chords = [
        (48, [60, 64, 67, 72]), (43, [59, 62, 67, 71]), (45, [60, 64, 69, 72]), (41, [57, 60, 65, 69]),
        (48, [60, 64, 67, 72]), (41, [57, 60, 65, 69]), (43, [59, 62, 67, 74]), (43, [59, 62, 67, 71]),
        (45, [60, 64, 69, 72]), (41, [57, 60, 65, 69]), (48, [60, 64, 67, 72]), (43, [59, 62, 67, 71]),
        (41, [57, 60, 65, 69]), (48, [60, 64, 67, 72]), (50, [57, 62, 65, 69]), (43, [59, 62, 67, 74]),
        (48, [60, 64, 67, 72]), (41, [57, 60, 65, 69]), (45, [60, 64, 69, 72]), (43, [59, 62, 67, 71]),
    ]

    for bar, (bass, notes) in enumerate(chords):
        b0 = bar * 4
        # Energetic open-world strings
        stereo_place(buf, synth_bgm_strings(midi_to_hz(bass), 4.1 * beat, BGM_SR, 0.34, 0.20, 0.35, 0.65), int(b0 * beat * BGM_SR), -0.22)
        for ci, mn in enumerate(notes[:3]):
            stereo_place(buf, synth_bgm_strings(midi_to_hz(mn), 4.0 * beat, BGM_SR, 0.14, 0.25, 0.35, 0.60), int(b0 * beat * BGM_SR), -0.3 + 0.3 * ci)
        # Rolling adventure harp + acoustic rhythm
        arp = [notes[0], notes[1], notes[2], notes[3], notes[2], notes[1], notes[2], notes[3]]
        for step, mn in enumerate(arp):
            stereo_place(buf, synth_bgm_harp(midi_to_hz(mn), 1.4 * beat, BGM_SR, 0.21 if step % 2 == 0 else 0.15),
                         int((b0 + step * 0.5) * beat * BGM_SR), -0.45 + 0.13 * (step % 4))
        # Adventure travel percussion
        stereo_place(buf, synth_bgm_drum("frame", BGM_SR, 0.26), int(b0 * beat * BGM_SR), 0.0)
        stereo_place(buf, synth_bgm_drum("shaker", BGM_SR, 0.15), int((b0 + 0.5) * beat * BGM_SR), 0.35)
        stereo_place(buf, synth_bgm_drum("frame", BGM_SR, 0.18), int((b0 + 1.5) * beat * BGM_SR), 0.15)
        stereo_place(buf, synth_bgm_drum("frame", BGM_SR, 0.22), int((b0 + 2.0) * beat * BGM_SR), -0.15)
        stereo_place(buf, synth_bgm_drum("shaker", BGM_SR, 0.15), int((b0 + 3.0) * beat * BGM_SR), 0.35)

    melody = [
        (0.0, 72, 1.5, "horn"), (1.5, 74, 0.5, "horn"), (2.0, 76, 1.0, "horn"), (3.0, 79, 1.0, "horn"),
        (4.0, 79, 1.5, "horn"), (5.5, 76, 0.5, "horn"), (6.0, 74, 2.0, "horn"),
        (8.0, 76, 1.5, "horn"), (9.5, 74, 0.5, "horn"), (10.0, 72, 1.0, "horn"), (11.0, 69, 1.0, "horn"),
        (12.0, 72, 2.5, "horn"), (14.5, 74, 1.5, "horn"),
        (16.0, 76, 1.0, "horn"), (17.0, 79, 1.0, "horn"), (18.0, 81, 1.5, "horn"), (19.5, 79, 0.5, "horn"),
        (20.0, 77, 1.5, "horn"), (21.5, 76, 0.5, "horn"), (22.0, 74, 2.0, "horn"),
        (24.0, 74, 1.5, "horn"), (25.5, 76, 0.5, "horn"), (26.0, 79, 2.0, "horn"),
        (28.0, 74, 3.0, "horn"),
        # Second half soaring flute
        (32.0, 81, 1.5, "flute"), (33.5, 79, 0.5, "flute"), (34.0, 76, 1.0, "flute"), (35.0, 72, 1.0, "flute"),
        (36.0, 77, 1.5, "flute"), (37.5, 76, 0.5, "flute"), (38.0, 74, 2.0, "flute"),
        (40.0, 76, 1.0, "flute"), (41.0, 79, 1.0, "flute"), (42.0, 84, 2.0, "flute"),
        (44.0, 83, 1.5, "flute"), (45.5, 79, 0.5, "flute"), (46.0, 79, 2.0, "flute"),
        (48.0, 77, 1.0, "flute"), (49.0, 76, 1.0, "flute"), (50.0, 74, 1.0, "flute"), (51.0, 72, 1.0, "flute"),
        (52.0, 76, 2.0, "flute"), (54.0, 72, 2.0, "flute"),
        (56.0, 74, 1.5, "flute"), (57.5, 76, 0.5, "flute"), (58.0, 77, 2.0, "flute"),
        (60.0, 79, 3.0, "flute"),
        (64.0, 76, 1.5, "horn"), (65.5, 74, 0.5, "horn"), (66.0, 72, 2.0, "horn"),
        (68.0, 77, 1.5, "horn"), (69.5, 76, 0.5, "horn"), (70.0, 74, 2.0, "horn"),
        (72.0, 72, 1.5, "horn"), (73.5, 74, 0.5, "horn"), (74.0, 76, 2.0, "horn"),
        (76.0, 74, 3.2, "horn"),
    ]
    for bpos, mn, db, inst in melody:
        pos = int(bpos * beat * BGM_SR)
        if inst == "horn":
            stereo_place(buf, synth_bgm_brass(midi_to_hz(mn - 12), db * beat * 1.02, BGM_SR, 0.27), pos, -0.12)
            stereo_place(buf, synth_bgm_flute(midi_to_hz(mn), db * beat * 1.02, BGM_SR, 0.14), pos, 0.22)
        else:
            stereo_place(buf, synth_bgm_flute(midi_to_hz(mn), db * beat * 1.02, BGM_SR, 0.29), pos, 0.15)

    buf = circular_stereo_reverb(buf, BGM_SR, mix=0.30, decay=0.50)
    return master_bgm(buf, BGM_SR, target_rms_db=-19.0)


def compose_combat_bgm() -> np.ndarray:
    """BgmCombat: Energetic fantasy battle theme in D Minor (134 BPM, 24 bars, ~43s)."""
    bpm = 134.0
    beat = 60.0 / bpm
    bars = 24
    n = int(round(bars * 4 * beat * BGM_SR))
    buf = np.zeros((n, 2), dtype=np.float64)

    # Driving heroic battle progression (D minor)
    chords = [
        (38, [50, 53, 57, 62]), (38, [50, 53, 57, 62]), (46, [53, 58, 62, 65]), (48, [55, 60, 64, 67]),
        (38, [50, 53, 57, 62]), (46, [53, 58, 62, 65]), (43, [55, 58, 62, 67]), (45, [57, 61, 64, 69]),
        (38, [50, 53, 57, 62]), (48, [55, 60, 64, 67]), (46, [53, 58, 62, 65]), (45, [57, 61, 64, 69]),
        (46, [53, 58, 62, 65]), (48, [55, 60, 64, 67]), (41, [53, 57, 60, 65]), (45, [57, 61, 64, 69]),
        # Climax section
        (38, [50, 53, 57, 62]), (46, [53, 58, 62, 65]), (48, [55, 60, 64, 67]), (50, [57, 62, 65, 69]),
        (46, [53, 58, 62, 65]), (43, [55, 58, 62, 67]), (45, [57, 60, 64, 69]), (45, [57, 61, 64, 69]),
    ]

    for bar, (bass, notes) in enumerate(chords):
        b0 = bar * 4
        # Driving 8th-note staccato string ostinato!
        ost = [notes[0], notes[1], notes[2], notes[1], notes[0], notes[2], notes[3], notes[2]]
        for step, mn in enumerate(ost):
            vel = 0.25 if step % 2 == 0 else 0.16
            stereo_place(buf, synth_bgm_strings(midi_to_hz(mn), 0.44 * beat, BGM_SR, vel, 0.015, 0.08, 0.85),
                         int((b0 + step * 0.5) * beat * BGM_SR), -0.38 if step % 2 == 0 else 0.38)
        # Urgent low bass pulse
        for step in [0.0, 1.5, 2.0, 3.0]:
            stereo_place(buf, synth_bgm_strings(midi_to_hz(bass), 0.9 * beat, BGM_SR, 0.34, 0.02, 0.12, 0.7),
                         int((b0 + step) * beat * BGM_SR), -0.05)
        # War drums / timpani groove
        for off, kind, vel in [(0.0, "timpani", 0.48), (1.0, "frame", 0.30), (1.5, "frame", 0.24),
                               (2.0, "timpani", 0.38), (2.5, "shaker", 0.20), (3.0, "frame", 0.32), (3.5, "frame", 0.28)]:
            stereo_place(buf, synth_bgm_drum(kind, BGM_SR, vel), int((b0 + off) * beat * BGM_SR), 0.10 if kind == "frame" else -0.08)

    # Heroic battle brass + urgent flute melody
    melody = [
        (0.0, 62, 1.5), (1.5, 65, 0.5), (2.0, 69, 1.5), (3.5, 67, 0.5),
        (4.0, 65, 1.0), (5.0, 64, 1.0), (6.0, 62, 2.0),
        (8.0, 65, 1.5), (9.5, 69, 0.5), (10.0, 70, 2.0),
        (12.0, 72, 1.5), (13.5, 70, 0.5), (14.0, 69, 2.0),
        (16.0, 74, 1.5), (17.5, 72, 0.5), (18.0, 70, 1.0), (19.0, 69, 1.0),
        (20.0, 70, 1.5), (21.5, 69, 0.5), (22.0, 65, 2.0),
        (24.0, 67, 1.5), (25.5, 69, 0.5), (26.0, 70, 2.0),
        (28.0, 69, 3.0),
        # Phrase 2 (higher intensity)
        (32.0, 74, 1.5), (33.5, 76, 0.5), (34.0, 77, 1.5), (35.5, 76, 0.5),
        (36.0, 72, 1.5), (37.5, 74, 0.5), (38.0, 76, 2.0),
        (40.0, 74, 1.5), (41.5, 70, 0.5), (42.0, 69, 2.0),
        (44.0, 69, 1.0), (45.0, 70, 1.0), (46.0, 73, 2.0),
        (48.0, 74, 1.5), (49.5, 72, 0.5), (50.0, 70, 2.0),
        (52.0, 72, 1.5), (53.5, 70, 0.5), (54.0, 69, 2.0),
        (56.0, 65, 1.0), (57.0, 69, 1.0), (58.0, 72, 2.0),
        (60.0, 73, 3.0),
        # Phrase 3 (climax)
        (64.0, 74, 1.0), (65.0, 74, 0.5), (65.5, 76, 0.5), (66.0, 77, 2.0),
        (68.0, 74, 1.5), (69.5, 70, 0.5), (70.0, 74, 2.0),
        (72.0, 76, 1.5), (73.5, 74, 0.5), (74.0, 72, 2.0),
        (76.0, 74, 1.0), (77.0, 77, 1.0), (78.0, 81, 2.0),
        (80.0, 79, 1.5), (81.5, 77, 0.5), (82.0, 74, 2.0),
        (84.0, 70, 1.5), (85.5, 72, 0.5), (86.0, 74, 2.0),
        (88.0, 76, 2.0), (90.0, 73, 2.0),
        (92.0, 69, 1.5), (93.5, 73, 2.0),
    ]
    for bpos, mn, db in melody:
        pos = int(bpos * beat * BGM_SR)
        stereo_place(buf, synth_bgm_brass(midi_to_hz(mn), db * beat * 1.0, BGM_SR, 0.30), pos, 0.08)
        if bpos >= 32.0:
            stereo_place(buf, synth_bgm_flute(midi_to_hz(mn + 12), db * beat * 0.98, BGM_SR, 0.14), pos, -0.20)

    buf = circular_stereo_reverb(buf, BGM_SR, mix=0.24, decay=0.42)
    return master_bgm(buf, BGM_SR, target_rms_db=-18.5)


def compose_haunted_bgm() -> np.ndarray:
    """BgmHaunted: Atmospheric mysterious C# Minor / Phrygian theme (66 BPM, 12 bars, ~43.6s)."""
    bpm = 66.0
    beat = 60.0 / bpm
    bars = 12
    n = int(round(bars * 4 * beat * BGM_SR))
    buf = np.zeros((n, 2), dtype=np.float64)

    chords = [
        (37, [56, 61, 64]), (37, [56, 61, 64]), (38, [57, 62, 64]), (37, [56, 61, 64]),
        (42, [57, 61, 66]), (44, [56, 60, 63]), (37, [56, 61, 64]), (35, [54, 59, 63]),
        (37, [56, 61, 64]), (38, [57, 62, 66]), (44, [56, 60, 63]), (37, [56, 61, 64]),
    ]

    for bar, (bass, notes) in enumerate(chords):
        b0 = bar * 4
        stereo_place(buf, synth_bgm_strings(midi_to_hz(bass), 4.4 * beat, BGM_SR, 0.34, 0.70, 0.80, 0.30), int(b0 * beat * BGM_SR), -0.15)
        for ci, mn in enumerate(notes):
            stereo_place(buf, synth_bgm_strings(midi_to_hz(mn), 4.3 * beat, BGM_SR, 0.13, 0.75, 0.80, 0.25),
                         int(b0 * beat * BGM_SR), -0.35 + 0.35 * ci)
        # Sparse glassy celesta drops
        stereo_place(buf, synth_bgm_celesta(midi_to_hz(notes[2] + 12), 3.0 * beat, BGM_SR, 0.16), int((b0 + 1.0) * beat * BGM_SR), 0.48)
        if bar % 2 == 0:
            stereo_place(buf, synth_bgm_celesta(midi_to_hz(notes[1] + 12), 2.8 * beat, BGM_SR, 0.12), int((b0 + 3.0) * beat * BGM_SR), -0.45)

    # Haunting slow melody
    melody = [
        (2.0, 68, 2.0), (4.0, 69, 1.5), (5.5, 68, 0.5), (6.0, 64, 2.0),
        (8.0, 66, 2.0), (10.0, 62, 2.0), (12.0, 61, 3.5),
        (18.0, 69, 2.0), (20.0, 68, 2.0), (22.0, 67, 2.0), (24.0, 64, 3.5),
        (30.0, 73, 2.0), (32.0, 71, 1.5), (33.5, 69, 0.5), (34.0, 68, 2.0),
        (36.0, 69, 2.0), (38.0, 66, 2.0), (40.0, 67, 2.0), (42.0, 68, 2.0), (44.0, 61, 3.5),
    ]
    for bpos, mn, db in melody:
        stereo_place(buf, synth_bgm_flute(midi_to_hz(mn), db * beat * 1.08, BGM_SR, 0.22, breath=0.06), int(bpos * beat * BGM_SR), 0.10)

    buf = circular_stereo_reverb(buf, BGM_SR, mix=0.45, decay=0.68)
    return master_bgm(buf, BGM_SR, target_rms_db=-21.0)


def build_bgm_tracks(report: list) -> None:
    print("[3/3] Composing & rendering 6 original seamlessly-looping MMORPG BGM tracks...")
    BGM_DIR.mkdir(parents=True, exist_ok=True)
    tracks = [
        ("BgmTitle.ogg", compose_title_bgm),
        ("BgmTownDay.ogg", compose_town_day_bgm),
        ("BgmTownNight.ogg", compose_town_night_bgm),
        ("BgmField.ogg", compose_field_bgm),
        ("BgmCombat.ogg", compose_combat_bgm),
        ("BgmHaunted.ogg", compose_haunted_bgm),
    ]
    for filename, fn in tracks:
        print(f"   Composing {filename}...")
        stereo = fn()
        stats = write_ogg_vorbis(BGM_DIR / filename, stereo, BGM_SR, quality=6)
        report.append(stats)


def _align_to_onset(x: np.ndarray, sr: int, target_len: int, lead_ms: float = 2.0) -> np.ndarray:
    """Align an audio excerpt so its primary transient begins promptly near lead_ms."""
    env = np.abs(x)
    win = max(1, int(sr * 0.004))
    kernel = np.ones(win) / win
    smooth = np.convolve(env, kernel, mode="same")
    pk = float(np.max(smooth)) if smooth.size else 0.0
    if pk < 1e-7:
        out = np.zeros(target_len, dtype=np.float64)
        n = min(len(x), target_len)
        out[:n] = x[:n]
        return out
    idx = np.where(smooth >= pk * 0.25)[0]
    onset = int(idx[0]) if len(idx) else int(np.argmax(smooth))
    start = max(0, onset - int(sr * lead_ms / 1000.0))
    seg = x[start:start + target_len]
    if len(seg) < target_len:
        seg = np.pad(seg, (0, target_len - len(seg)))
    return seg


def _extract_unit_layer(path: Path, offset_s: float, read_dur_s: float, target_len: int,
                        lo_hz: float, hi_hz: float, lead_ms: float = 3.0) -> np.ndarray:
    """Extract a real recorded transient, align its onset, bandpass it, and normalize RMS to 1.0."""
    raw = read_excerpt_mono(path, offset_s, read_dur_s, SFX_SR)
    seg = _align_to_onset(raw, SFX_SR, target_len, lead_ms=lead_ms)
    seg = bandpass(seg, SFX_SR, lo_hz, hi_hz)
    rms = float(np.sqrt(np.mean(seg * seg))) + 1e-9
    return seg / rms


def _unit_rms(x: np.ndarray) -> np.ndarray:
    rms = float(np.sqrt(np.mean(x * x))) + 1e-9
    return x / rms


def _normalize_clip_rms(x: np.ndarray, target_rms_db: float, max_peak_db: float = -2.0) -> np.ndarray:
    """Normalize whole-clip RMS (matching Unity 1ch PCM playback) with a transparent peak ceiling."""
    y = x.astype(np.float64, copy=True)
    rms = float(np.sqrt(np.mean(y * y)))
    if rms < 1e-8:
        return y
    y *= db_to_lin(target_rms_db) / rms
    ceil = db_to_lin(max_peak_db)
    peak = float(np.max(np.abs(y)))
    if peak > ceil:
        knee = ceil * 0.78
        over = np.maximum(0.0, np.abs(y) - knee)
        headroom = ceil - knee
        shaped = knee + headroom * np.tanh(over / max(headroom, 1e-6))
        y = np.sign(y) * np.where(np.abs(y) > knee, shaped, np.abs(y))
        peak2 = float(np.max(np.abs(y)))
        if peak2 > ceil:
            y *= ceil / peak2
    return y


def build_stone_footsteps(report: list) -> None:
    """
    Build 5 crisp, unmuffled single-step stone/tile/cobblestone footsteps (StoneFootstep01..05.wav).

    Unmistakably hard boot soles tapping stone paving/tiles (clear 'kotsu/katsu', zero mud, zero loose gravel):
      1) Dense stone-sole heel tap (WoodWeaponImpact pitched up 1.32..1.44x, split mid 450..2100 Hz + crisp 2000..6200 Hz)
      2) Crisp tile-contact click edge (AntiqueLock dry high click 1.8..8.5 kHz for clear outdoor/HRTF presence)
      3) Light forefoot sole tap (+22..27ms heel-to-toe double articulation on hard paving)
      4) Subtle airy mineral surface dust (2.4..8.8 kHz, open LPF at 9.2 kHz)
      5) Tight grounded heel core (200..420 Hz + 420..1250 Hz, restrained so solid tile feel with zero boxy mud)
    Target spectrum: fc ~ 2500..2900 Hz, lo ~ 0.03..0.07, mid ~ 0.34..0.46, hi ~ 0.44..0.58, air ~ 0.05..0.10.
    Target loudness: whole-clip RMS ~-17.4 dBFS, peak ~-2.4..-3.2 dBFS (matches Dirt/Grass/Wood/Leaves/Water).
    """
    granite_path = FREESFX_DIR / "Luftrum" / "Remaining" / "27_DPA_Walking_in_Granite.wav"
    barefoot_dir = FREESFX_DIR / "FreeToUseSounds" / "Barefoot"
    wood_path = FREESFX_DIR / "SonnissGDC2026" / "Combat" / "WoodWeaponImpact.wav"
    lock_path = FREESFX_DIR / "SonnissGDC2026" / "Foley" / "AntiqueLock.wav"
    body_path = FREESFX_DIR / "SonnissGDC2026" / "Combat" / "BodyPunchSequence.wav"

    lock_raw = read_excerpt_mono(lock_path, 3.28, 0.16, SFX_SR)

    stone_specs = [
        # (wood_off, tap_pitch, lock_pitch, barefoot_file, h_off, body_off, granite_off, toe_ms, dur)
        (0.045, 1.36, 0.96, barefoot_dir / "Barefoot06.wav", 0.34, 0.65, 21.35, 23.0, 0.136),
        (0.650, 1.42, 1.04, barefoot_dir / "Barefoot08.wav", 0.27, 2.75,  6.04, 26.0, 0.140),
        (2.570, 1.32, 0.92, barefoot_dir / "Barefoot06.wav", 0.98, 3.25,  7.30, 24.0, 0.138),
        (3.460, 1.39, 1.01, barefoot_dir / "Barefoot08.wav", 0.64, 0.65, 15.23, 27.0, 0.142),
        (4.375, 1.44, 0.98, barefoot_dir / "Barefoot05.wav", 0.86, 2.75, 23.07, 25.0, 0.138),
    ]

    for idx, (imp_off, tap_pitch, lock_pitch, h_path, h_off, b_off, g_off, toe_ms, dur) in enumerate(stone_specs):
        n = int(SFX_SR * dur)
        t = np.arange(n) / SFX_SR

        # 1. Hard stone-tile heel tap (mid body 480..2000 Hz + crisp snap 2000..5800 Hz)
        imp_raw = read_excerpt_mono(wood_path, imp_off, 0.18, SFX_SR)
        imp_aligned = _align_to_onset(_resample_pitch(imp_raw, tap_pitch), SFX_SR, n, lead_ms=1.5)
        tap_env = np.minimum(1.0, t / 0.0014) * np.exp(-28.0 * np.maximum(0.0, t - 0.004))
        stone_mid = _unit_rms(bandpass(imp_aligned, SFX_SR, 480.0, 2000.0) * tap_env)
        stone_hi = _unit_rms(bandpass(imp_aligned, SFX_SR, 2000.0, 5800.0) * tap_env)

        # 2. Crisp tile-contact click edge (1.8..8.5 kHz open top end that survives Steam Audio downward HRTF)
        lk_aligned = _align_to_onset(_resample_pitch(lock_raw, lock_pitch), SFX_SR, n, lead_ms=1.5)
        click_env = np.minimum(1.0, t / 0.0010) * np.exp(-44.0 * np.maximum(0.0, t - 0.002))
        tile_click = _unit_rms(bandpass(lk_aligned, SFX_SR, 1800.0, 8500.0) * click_env)

        # 3. Natural forefoot sole tap (+23..27ms) — slightly brighter, softer second contact on hard paving
        toe_shift = int(SFX_SR * toe_ms / 1000.0)
        t_toe = np.maximum(0.0, t - toe_ms / 1000.0)
        toe_env = np.where(t >= toe_ms / 1000.0, np.minimum(1.0, t_toe / 0.0025) * np.exp(-30.0 * t_toe), 0.0)
        toe_src = bandpass(_align_to_onset(_resample_pitch(imp_raw, tap_pitch * 1.10), SFX_SR, n, lead_ms=1.5),
                           SFX_SR, 650.0, 5600.0)
        toe_shifted = np.roll(toe_src, toe_shift)
        toe_shifted[:toe_shift] = 0.0
        toe_tap = _unit_rms(toe_shifted * toe_env)

        # 4. Subtle dry stone surface air micro-texture (3.2..9.0 kHz)
        air_env = np.minimum(1.0, t / 0.0025) * np.exp(-28.0 * np.maximum(0.0, t - 0.008))
        g_air = _unit_rms(_extract_unit_layer(granite_path, g_off, 0.20, n, 3200.0, 9000.0, lead_ms=1.8) * air_env)

        # 5. Tight grounded heel weight (200..420 Hz + 420..1250 Hz) — firm tile impact without boxy mud
        heel_env = np.minimum(1.0, t / 0.0020) * np.exp(-36.0 * np.maximum(0.0, t - 0.004))
        heel = _unit_rms(_extract_unit_layer(h_path, h_off, 0.18, n, 200.0, 420.0, lead_ms=1.8) * heel_env)
        sole_core = _unit_rms(_extract_unit_layer(body_path, b_off, 0.18, n, 420.0, 1250.0, lead_ms=1.8) * heel_env)

        step = (
            0.84 * stone_mid
            + 0.62 * stone_hi
            + 0.38 * tile_click
            + 0.56 * toe_tap
            + 0.30 * g_air
            + 0.50 * heel
            + 0.36 * sole_core
        )
        # Clean HPF at 170 Hz removes boxy mud; open LPF at 9.2 kHz preserves crisp stone-tile presence
        step = one_pole_highpass(step, SFX_SR, 170.0)
        step = one_pole_lowpass(step, SFX_SR, 9200.0)
        step = np.tanh(_unit_rms(step) * 0.24)
        step = _normalize_clip_rms(apply_fades(step, SFX_SR, 1.2, 26.0), -17.4, -2.2)
        report.append(write_wav_pcm16(GAMEPLAY_SFX_DIR / f"StoneFootstep0{idx + 1}.wav", step, SFX_SR))


def build_dirt_footsteps(report: list) -> None:
    """
    Build 5 natural, unmuffled single-step dry dirt/earth-path footsteps (DirtFootstep01..05.wav).

    Clearly distinct from Stone/Tile (softer earth crush + dry dust scuff, no hard click) and from Grass/Leaves:
      1) Packed-earth & fine-sand contact (real DPA walking grain, split mid 480..2000 Hz + dry grit 2000..5600 Hz)
      2) Dry soil compression crunch (IceCrush mid grain 550..3600 Hz)
      3) Grounded earth cushion (Socks/Barefoot 155..390 Hz + dry BodyPunch 380..1250 Hz; cohesive across all 5)
      4) Dry dust scuff push-off (+22..27ms natural soil drag 900..5600 Hz)
    Target spectrum: fc ~ 1700..2100 Hz, lo ~ 0.08..0.13, mid ~ 0.52..0.62, hi ~ 0.22..0.30, air ~ 0.06..0.11.
    Target loudness: whole-clip RMS ~-17.0 dBFS, peak ~-2.8..-3.6 dBFS (matches Stone/Grass/Wood/Leaves/Water).
    """
    granite_path = FREESFX_DIR / "Luftrum" / "Remaining" / "27_DPA_Walking_in_Granite.wav"
    barefoot_dir = FREESFX_DIR / "FreeToUseSounds" / "Barefoot"
    socks_dir = FREESFX_DIR / "FreeToUseSounds" / "Socks"
    crush_path = FREESFX_DIR / "SonnissGDC2026" / "Magic" / "IceCrush.wav"
    body_path = FREESFX_DIR / "SonnissGDC2026" / "Combat" / "BodyPunchSequence.wav"

    dirt_specs = [
        # (granite_off, g_pitch, crush_off, c_pitch, barefoot_file, h_off, body_off, scuff_ms, dur)
        (21.35, 1.06, 0.52, 1.02, socks_dir / "Socks07.wav",       0.76, 0.65, 22.0, 0.156),
        ( 6.04, 1.12, 0.87, 0.97, barefoot_dir / "Barefoot08.wav", 0.27, 2.75, 26.0, 0.160),
        ( 7.30, 1.08, 1.14, 1.05, socks_dir / "Socks06.wav",       0.54, 3.25, 24.0, 0.158),
        (15.23, 1.10, 1.44, 0.99, barefoot_dir / "Barefoot08.wav", 0.64, 0.65, 27.0, 0.162),
        (23.07, 1.04, 0.52, 1.08, socks_dir / "Socks07.wav",       0.76, 2.75, 23.0, 0.157),
    ]

    for idx, (g_off, g_pitch, c_off, c_pitch, h_path, h_off, b_off, scuff_ms, dur) in enumerate(dirt_specs):
        n = int(SFX_SR * dur)
        t = np.arange(n) / SFX_SR

        # 1. Packed dirt & fine grit contact (tight natural earth-step decay, zero muddy tail)
        g_raw = read_excerpt_mono(granite_path, g_off, 0.24, SFX_SR)
        g_aligned = _align_to_onset(_resample_pitch(g_raw, g_pitch), SFX_SR, n, lead_ms=3.0)
        dirt_env = np.minimum(1.0, t / 0.0045) * np.exp(-26.0 * np.maximum(0.0, t - 0.012))
        dirt_mid = _unit_rms(bandpass(g_aligned, SFX_SR, 480.0, 2000.0) * dirt_env)
        dirt_hi = _unit_rms(bandpass(g_aligned, SFX_SR, 2000.0, 5600.0) * dirt_env)

        # 2. Dry soil compression body (550..3600 Hz -> 'saku/zaku' earth density)
        c_raw = read_excerpt_mono(crush_path, c_off, 0.22, SFX_SR)
        c_aligned = _align_to_onset(_resample_pitch(c_raw, c_pitch), SFX_SR, n, lead_ms=3.5)
        soil_crunch_env = np.minimum(1.0, t / 0.0040) * np.exp(-30.0 * np.maximum(0.0, t - 0.010))
        soil_crunch = _unit_rms(bandpass(c_aligned, SFX_SR, 550.0, 3600.0) * soil_crunch_env)

        # 3. Clean grounded earth cushion (155..390 Hz + 380..1250 Hz dry boot pressure; cohesive, zero boom)
        cushion_env = np.minimum(1.0, t / 0.0040) * np.exp(-32.0 * np.maximum(0.0, t - 0.006))
        heel = _unit_rms(_extract_unit_layer(h_path, h_off, 0.22, n, 155.0, 390.0, lead_ms=3.0) * cushion_env)
        sole_press = _unit_rms(_extract_unit_layer(body_path, b_off, 0.22, n, 380.0, 1250.0, lead_ms=3.0) * cushion_env)

        # 4. Dry dust scuff push-off (+22..27ms) — unmistakably dirt path, not stone tile
        scuff_shift = int(SFX_SR * scuff_ms / 1000.0)
        t_scuff = np.maximum(0.0, t - scuff_ms / 1000.0)
        scuff_env = np.where(t >= scuff_ms / 1000.0, np.minimum(1.0, t_scuff / 0.008) * np.exp(-26.0 * t_scuff), 0.0)
        scuff_src = np.roll(bandpass(g_aligned, SFX_SR, 900.0, 5600.0), scuff_shift)
        scuff_src[:scuff_shift] = 0.0
        dust_scuff = _unit_rms(scuff_src * scuff_env)

        step = (
            0.84 * dirt_mid
            + 0.42 * dirt_hi
            + 0.46 * soil_crunch
            + 0.50 * heel
            + 0.50 * sole_press
            + 0.42 * dust_scuff
        )
        # Clean HPF at 140 Hz keeps earth weight tidy; open LPF at 7.2 kHz keeps crisp dust air without gravel hiss
        step = one_pole_highpass(step, SFX_SR, 140.0)
        step = one_pole_lowpass(step, SFX_SR, 7200.0)
        step = np.tanh(_unit_rms(step) * 0.26)
        step = _normalize_clip_rms(apply_fades(step, SFX_SR, 2.5, 36.0), -17.0, -2.2)
        report.append(write_wav_pcm16(GAMEPLAY_SFX_DIR / f"DirtFootstep0{idx + 1}.wav", step, SFX_SR))


def build_grass_footsteps(report: list) -> None:
    """
    Build 5 clear, soft meadow-grass footsteps (GrassFootstep01..05.wav) without muffled sub-bass boom.
    Target spectrum: fc ~ 1400..1800 Hz, lo ~ 0.14..0.22, mid ~ 0.50..0.60, hi ~ 0.18..0.28, air ~ 0.02..0.06.
    Target loudness: whole-clip RMS ~-17.2 dBFS, peak ~-2.5..-4.0 dBFS.
    """
    dry_leaves_dir = FREESFX_DIR / "FreeToUseSounds" / "DryLeaves"
    barefoot_dir = FREESFX_DIR / "FreeToUseSounds" / "Barefoot"
    socks_dir = FREESFX_DIR / "FreeToUseSounds" / "Socks"
    grass_socks = [
        (socks_dir / "Socks04.wav", 0.22),
        (socks_dir / "Socks05.wav", 0.13),
        (socks_dir / "Socks06.wav", 0.54),
        (socks_dir / "Socks07.wav", 0.76),
        (barefoot_dir / "Barefoot05.wav", 0.86),
    ]
    grass_foliage = [
        (dry_leaves_dir / "DryLeaves01.wav", 0.09),
        (dry_leaves_dir / "DryLeaves02.wav", 0.12),
        (dry_leaves_dir / "DryLeaves03.wav", 0.13),
        (dry_leaves_dir / "DryLeaves04.wav", 0.08),
        (dry_leaves_dir / "DryLeaves09.wav", 0.33),
    ]
    for idx in range(5):
        dur = 0.168 + 0.005 * (idx % 3)
        n = int(SFX_SR * dur)
        t = np.arange(n) / SFX_SR

        cushion_env = np.minimum(1.0, t / 0.010) * np.exp(-20.0 * np.maximum(0.0, t - 0.014))
        swish_env = (np.minimum(1.0, t / 0.014) ** 1.1) * np.exp(-18.5 * np.maximum(0.0, t - 0.022))

        s_path, s_off = grass_socks[idx]
        soil = _unit_rms(_extract_unit_layer(s_path, s_off, 0.24, n, 145.0, 520.0, lead_ms=5.0) * cushion_env)

        f_path, f_off = grass_foliage[idx]
        foliage_mid = _unit_rms(np.tanh(_extract_unit_layer(f_path, f_off, 0.25, n, 480.0, 2200.0, lead_ms=7.0) * 0.85) * swish_env)
        foliage_hi = _unit_rms(np.tanh(_extract_unit_layer(f_path, f_off + 0.02, 0.24, n, 1800.0, 6200.0, lead_ms=9.0) * 0.75) * swish_env)

        step = 0.62 * soil + 0.78 * foliage_mid + 0.30 * foliage_hi
        step = one_pole_lowpass(one_pole_highpass(step, SFX_SR, 125.0), SFX_SR, 5800.0)
        step = np.tanh(_unit_rms(step) * 0.12)
        step = _normalize_clip_rms(apply_fades(step, SFX_SR, 5.0, 48.0), -17.2, -2.2)
        report.append(write_wav_pcm16(GAMEPLAY_SFX_DIR / f"GrassFootstep0{idx + 1}.wav", step, SFX_SR))


def build_wood_footsteps(report: list) -> None:
    """
    Build 5 clear, resonant wooden-bridge/plank footsteps (WoodFootstep01..05.wav) matched to road/grass loudness.
    Target spectrum: fc ~ 1350..1800 Hz, warm plank resonance + dry boot-on-plank tap (zero muffled low-pass veil).
    Target loudness: whole-clip RMS ~-17.2 dBFS, peak ~-2.5..-3.8 dBFS.
    """
    barefoot_dir = FREESFX_DIR / "FreeToUseSounds" / "Barefoot"
    wood_path = FREESFX_DIR / "SonnissGDC2026" / "Combat" / "WoodWeaponImpact.wav"
    heel_sources = [
        (barefoot_dir / "Barefoot06.wav", 0.34),
        (barefoot_dir / "Barefoot06.wav", 0.98),
        (barefoot_dir / "Barefoot06.wav", 1.62),
        (barefoot_dir / "Barefoot08.wav", 0.27),
        (barefoot_dir / "Barefoot08.wav", 0.64),
    ]
    wood_offsets = [0.045, 0.650, 1.340, 2.570, 3.460]
    for idx, w_off in enumerate(wood_offsets):
        dur = 0.144 + 0.004 * (idx % 3)
        n = int(SFX_SR * dur)
        t = np.arange(n) / SFX_SR

        plank_env = np.minimum(1.0, t / 0.0025) * np.exp(-20.0 * np.maximum(0.0, t - 0.016))
        tap_env = np.minimum(1.0, t / 0.0018) * np.exp(-32.0 * np.maximum(0.0, t - 0.005))
        thump_env = np.minimum(1.0, t / 0.0025) * np.exp(-26.0 * t)

        wood_body = _unit_rms(_extract_unit_layer(wood_path, w_off, 0.22, n, 180.0, 2000.0, lead_ms=2.2) * plank_env)
        wood_tap = _unit_rms(_extract_unit_layer(wood_path, w_off, 0.22, n, 1800.0, 6200.0, lead_ms=2.0) * tap_env)
        h_path, h_off = heel_sources[idx % len(heel_sources)]
        floor_thump = _unit_rms(_extract_unit_layer(h_path, h_off, 0.22, n, 125.0, 380.0, lead_ms=2.2) * thump_env)

        step = 0.78 * wood_body + 0.50 * wood_tap + 0.44 * floor_thump
        step = one_pole_lowpass(one_pole_highpass(step, SFX_SR, 120.0), SFX_SR, 7400.0)
        step = np.tanh(_unit_rms(step) * 0.30)
        step = _normalize_clip_rms(apply_fades(step, SFX_SR, 2.0, 38.0), -17.2, -2.2)
        report.append(write_wav_pcm16(GAMEPLAY_SFX_DIR / f"WoodFootstep0{idx + 1}.wav", step, SFX_SR))


def build_footstep_sfx(report: list) -> None:
    """
    Build 29 natural, single-step, zero-overlap footstep clips from authentic recordings in FreeSfx20260928:
      - StoneFootstep01..05 (0.14s): Crisp, unmuffled boot-on-stone/tile/cobblestone steps
      - DirtFootstep01..05  (0.16s): Dry packed-earth & fine-sand dirt-road steps
      - GrassFootstep01..05 (0.17s): Clear soft meadow grass cushion + gentle blade brush
      - Footstep01..09      (0.18s): Real single-step DryLeaves01..09 forest floor crunch + soft loam weight
      - WoodFootstep01..05  (0.15s): Clear hollow wooden-bridge/plank resonance + dry boot tap

    All clips have immediate onset (<=8ms), strictly single-step duration (<=0.19s < 0.20s FootstepMinInterval),
    and clear, balanced loudness so footsteps read naturally over BGM & ambience without overpowering combat.
    """
    print("[Footsteps] Building 29 authentic single-step foley footstep clips...")
    dry_leaves_dir = FREESFX_DIR / "FreeToUseSounds" / "DryLeaves"
    barefoot_dir = FREESFX_DIR / "FreeToUseSounds" / "Barefoot"
    socks_dir = FREESFX_DIR / "FreeToUseSounds" / "Socks"

    # Real recorded heel-weight sources (authentic foot-plant thud, zero pure-sine buzz)
    heel_sources = [
        (barefoot_dir / "Barefoot06.wav", 0.34),
        (barefoot_dir / "Barefoot06.wav", 0.98),
        (barefoot_dir / "Barefoot06.wav", 1.62),
        (barefoot_dir / "Barefoot08.wav", 0.27),
        (barefoot_dir / "Barefoot08.wav", 0.64),
        (barefoot_dir / "Barefoot08.wav", 1.35),
        (barefoot_dir / "Barefoot05.wav", 0.86),
        (socks_dir / "Socks07.wav", 0.76),
        (socks_dir / "Socks06.wav", 0.54),
    ]

    # --- 1. Stone / Tile / Cobblestone & Dirt / Earth Path ---
    build_stone_footsteps(report)
    build_dirt_footsteps(report)

    # --- 2. Grass / Meadow (GrassFootstep01..05.wav) ---
    build_grass_footsteps(report)

    # --- 3. Forest Floor / Fallen Leaves / Default (Footstep01..09.wav) ---
    # Authentic 192kHz DryLeaves01..09 single-step crunch windows (ZERO multi-step overlap!) + real soil weight
    dry_leaf_onsets = [0.075, 0.105, 0.115, 0.065, 0.115, 0.095, 0.105, 0.125, 0.315]
    for idx, dl_off in enumerate(dry_leaf_onsets):
        dur = 0.176 + 0.004 * (idx % 4)
        n = int(SFX_SR * dur)
        t = np.arange(n) / SFX_SR

        # Single-step crunch decay: crisp natural leaf compression in 0..120ms, clean decay out before 188ms
        crunch_env = np.minimum(1.0, t / 0.005) * np.exp(-12.5 * np.maximum(0.0, t - 0.040))
        loam_env = np.minimum(1.0, t / 0.006) * np.exp(-16.0 * t)

        dl_path = dry_leaves_dir / f"DryLeaves{idx + 1:02d}.wav"
        # Extract directly from the verified onset (don't shift away from chosen single-step window)
        raw_dl = read_excerpt_mono(dl_path, dl_off, dur + 0.04, SFX_SR)[:n]
        if len(raw_dl) < n:
            raw_dl = np.pad(raw_dl, (0, n - len(raw_dl)))
        leaves = bandpass(raw_dl, SFX_SR, 260.0, 5800.0)
        leaves = (leaves / (float(np.sqrt(np.mean(leaves * leaves))) + 1e-9)) * crunch_env

        # Real soft forest-loam earth step underneath so leaves feel grounded, not thin hiss
        h_path, h_off = heel_sources[idx % len(heel_sources)]
        loam = _extract_unit_layer(h_path, h_off, 0.22, n, 85.0, 420.0, lead_ms=4.0) * loam_env

        step = 0.78 * leaves + 0.72 * loam
        step = one_pole_lowpass(one_pole_highpass(step, SFX_SR, 80.0), SFX_SR, 5800.0)
        step = normalize_rms_with_peak_ceiling(apply_fades(step, SFX_SR, 4.0, 52.0), -15.2, -2.5)
        report.append(write_wav_pcm16(GAMEPLAY_SFX_DIR / f"Footstep0{idx + 1}.wav", step, SFX_SR))

    # --- 4. Wooden Bridges / Planks / Indoor Floors (WoodFootstep01..05.wav) ---
    build_wood_footsteps(report)


def _resample_pitch(x: np.ndarray, ratio: float) -> np.ndarray:
    """Simple linear pitch-shift resample for organic foley variation."""
    if abs(ratio - 1.0) < 1e-4 or len(x) < 4:
        return x.copy()
    idx = np.arange(0.0, len(x) - 1.0, ratio)
    return np.interp(idx, np.arange(len(x)), x)


def build_water_sfx(report: list) -> None:
    """
    Build authentic real-recording water audio assets for 3D HRTF ambience and shallow-water footsteps:
      - WaterStreamBed.wav    (~18s mono seamless loop): Gentle babbling creek / river stream
      - WaterFountainBed.wav  (~14s mono seamless loop): Sparkling stone-fountain cascade & droplets
      - WaterFootstep01..05   (0.18s mono single-step): Crisp shallow-water wading splash footsteps
    """
    print("[Water] Building 3D water ambience beds (Stream, Fountain) and 5 wading footsteps...")
    strand_path = FREESFX_DIR / "Luftrum" / "Remaining" / "51_DPA_Saltb_Strand.wav"
    rush_path = FREESFX_DIR / "Luftrum" / "Remaining" / "57_HYD_Hydrophone_Rush.wav"
    puddles_path = FREESFX_DIR / "Luftrum" / "Remaining" / "11_HYD_Hydrophone_Puddles.wav"
    drip_path = FREESFX_DIR / "Luftrum" / "Remaining" / "34_ZH2_Dripping.wav"
    impact_path = FREESFX_DIR / "SonnissGDC2026" / "Magic" / "WaterImpact.wav"
    granite_path = FREESFX_DIR / "Luftrum" / "Remaining" / "27_DPA_Walking_in_Granite.wav"

    # --- 1. WaterStreamBed.wav (~18s mono seamless loop for 3D HRTF creek/river/pond) ---
    dur_stream = 19.8
    n_stream = int(SFX_SR * dur_stream)
    # Blend two offset DPA water streams to smooth out wave surges into a steady babbling creek
    s1 = read_excerpt_mono(strand_path, 14.0, dur_stream, SFX_SR)[:n_stream]
    s2 = read_excerpt_mono(strand_path, 68.0, dur_stream, SFX_SR)[:n_stream]
    if len(s1) < n_stream:
        s1 = np.pad(s1, (0, n_stream - len(s1)))
    if len(s2) < n_stream:
        s2 = np.pad(s2, (0, n_stream - len(s2)))
    flow = bandpass(0.55 * s1 + 0.45 * s2, SFX_SR, 180.0, 5600.0)
    flow /= float(np.sqrt(np.mean(flow * flow))) + 1e-9

    # Continuous gentle undercurrent from hydrophone rush (looped cleanly across 19.8s)
    rush_raw = read_excerpt_mono(rush_path, 0.5, 9.2, SFX_SR)
    rush_loop = make_seamless_loop(rush_raw, SFX_SR, 1.0)
    rush_tiled = np.tile(rush_loop, int(np.ceil(n_stream / len(rush_loop))) + 1)[:n_stream]
    undercurrent = bandpass(rush_tiled, SFX_SR, 120.0, 1100.0)
    undercurrent /= float(np.sqrt(np.mean(undercurrent * undercurrent))) + 1e-9

    # Babbling creek riffle sparkle from Hydrophone_Puddles
    babble_a = read_excerpt_mono(puddles_path, 10.0, dur_stream, SFX_SR)[:n_stream]
    babble_b = read_excerpt_mono(puddles_path, 35.0, dur_stream, SFX_SR)[:n_stream]
    if len(babble_a) < n_stream:
        babble_a = np.pad(babble_a, (0, n_stream - len(babble_a)))
    if len(babble_b) < n_stream:
        babble_b = np.pad(babble_b, (0, n_stream - len(babble_b)))
    babble = bandpass(0.55 * babble_a + 0.45 * babble_b, SFX_SR, 650.0, 5200.0)
    babble /= float(np.sqrt(np.mean(babble * babble))) + 1e-9

    stream = 0.62 * flow + 0.34 * undercurrent + 0.36 * babble
    stream = one_pole_lowpass(one_pole_highpass(stream, SFX_SR, 120.0), SFX_SR, 6200.0)
    stream = make_seamless_loop(stream, SFX_SR, 1.8)
    # Smooth soft-knee ceiling and -22.0 dBFS RMS so 3D spatial creek feels lush & organic
    stream = normalize_rms_with_peak_ceiling(stream, -22.0, -6.5)
    report.append(write_wav_pcm16(GAMEPLAY_SFX_DIR / "WaterStreamBed.wav", stream, SFX_SR))

    # --- 2. WaterFountainBed.wav (~14s mono seamless loop for 3D HRTF town fountain) ---
    dur_fnt = 15.5
    n_fnt = int(SFX_SR * dur_fnt)
    p1 = read_excerpt_mono(puddles_path, 16.5, dur_fnt, SFX_SR)[:n_fnt]
    p2 = read_excerpt_mono(puddles_path, 42.0, dur_fnt, SFX_SR)[:n_fnt]
    if len(p1) < n_fnt:
        p1 = np.pad(p1, (0, n_fnt - len(p1)))
    if len(p2) < n_fnt:
        p2 = np.pad(p2, (0, n_fnt - len(p2)))
    splash_bed = bandpass(0.55 * p1 + 0.45 * p2, SFX_SR, 520.0, 6200.0)
    splash_bed /= float(np.sqrt(np.mean(splash_bed * splash_bed))) + 1e-9

    # Crisp fountain water droplets from Dripping.wav tiled with slight offsets
    drip_raw = read_excerpt_mono(drip_path, 0.2, 6.4, SFX_SR)
    drip_loop = make_seamless_loop(drip_raw, SFX_SR, 0.6)
    drip_a = np.tile(drip_loop, int(np.ceil(n_fnt / len(drip_loop))) + 1)[:n_fnt]
    drip_b = np.roll(drip_a, int(SFX_SR * 2.7))
    droplets = bandpass(0.60 * drip_a + 0.40 * drip_b, SFX_SR, 850.0, 6800.0)
    droplets /= float(np.sqrt(np.mean(droplets * droplets))) + 1e-9

    # Soft cascade mist (brighter & lighter than the river so fountain reads distinctly)
    mist_raw = read_excerpt_mono(strand_path, 96.0, dur_fnt, SFX_SR)[:n_fnt]
    if len(mist_raw) < n_fnt:
        mist_raw = np.pad(mist_raw, (0, n_fnt - len(mist_raw)))
    mist = bandpass(mist_raw, SFX_SR, 480.0, 5800.0)
    mist /= float(np.sqrt(np.mean(mist * mist))) + 1e-9

    fountain = 0.56 * splash_bed + 0.30 * droplets + 0.42 * mist
    fountain = one_pole_lowpass(one_pole_highpass(fountain, SFX_SR, 260.0), SFX_SR, 7200.0)
    fountain = make_seamless_loop(fountain, SFX_SR, 1.5)
    fountain = normalize_rms_with_peak_ceiling(fountain, -22.5, -6.5)
    report.append(write_wav_pcm16(GAMEPLAY_SFX_DIR / "WaterFountainBed.wav", fountain, SFX_SR))

    # --- 3. WaterFootstep01..05.wav (0.18s single-step shallow-water wading splash) ---
    impact_raw = read_excerpt_mono(impact_path, 0.12, 0.42, SFX_SR)
    puddle_offsets = [36.05, 17.55, 31.55, 10.05, 19.05]
    granite_offsets = [21.35, 6.04, 7.30, 15.23, 23.07]
    pitch_ratios = [0.94, 1.00, 1.07, 0.97, 1.04]
    impact_shifts = [0.000, 0.012, 0.024, 0.006, 0.018]

    for idx in range(5):
        dur = 0.176 + 0.004 * (idx % 3)
        n = int(SFX_SR * dur)
        t = np.arange(n) / SFX_SR

        # Crisp water entry + splash spray decay, strictly finishing within 0.19s (< 0.20s FootstepMinInterval)
        splash_env = np.minimum(1.0, t / 0.005) * np.exp(-12.0 * np.maximum(0.0, t - 0.032))
        bubble_env = np.minimum(1.0, t / 0.014) * np.exp(-13.0 * np.maximum(0.0, t - 0.035))
        bed_env = np.minimum(1.0, t / 0.003) * np.exp(-24.0 * t)

        # Primary authentic water splash from 96kHz WaterImpact.wav (varied pitch & start offset)
        shifted = _resample_pitch(impact_raw, pitch_ratios[idx])
        s_start = int(impact_shifts[idx] * SFX_SR)
        w_slice = shifted[s_start:s_start + n]
        if len(w_slice) < n:
            w_slice = np.pad(w_slice, (0, n - len(w_slice)))
        w_splash = bandpass(w_slice, SFX_SR, 240.0, 6800.0)
        w_splash = (w_splash / (float(np.sqrt(np.mean(w_splash * w_splash))) + 1e-9)) * splash_env

        # Bubbly shallow-water droplets from Hydrophone_Puddles.wav
        p_raw = read_excerpt_mono(puddles_path, puddle_offsets[idx], dur + 0.05, SFX_SR)[:n]
        if len(p_raw) < n:
            p_raw = np.pad(p_raw, (0, n - len(p_raw)))
        w_bubbles = bandpass(p_raw, SFX_SR, 620.0, 5600.0)
        w_bubbles = (w_bubbles / (float(np.sqrt(np.mean(w_bubbles * w_bubbles))) + 1e-9)) * bubble_env

        # Subtle submerged riverbed pebble-step weight underneath
        bed = _extract_unit_layer(granite_path, granite_offsets[idx], 0.22, n, 110.0, 950.0, lead_ms=2.5) * bed_env

        step = 0.78 * w_splash + 0.56 * w_bubbles + 0.30 * bed
        step = one_pole_lowpass(one_pole_highpass(step, SFX_SR, 110.0), SFX_SR, 6800.0)
        step = normalize_rms_with_peak_ceiling(apply_fades(step, SFX_SR, 3.0, 48.0), -14.8, -2.2)
        report.append(write_wav_pcm16(GAMEPLAY_SFX_DIR / f"WaterFootstep0{idx + 1}.wav", step, SFX_SR))


def main() -> None:
    remaster_only = "--remaster-only" in sys.argv
    footsteps_only = "--footsteps-only" in sys.argv
    roads_only = "--roads-only" in sys.argv
    stone_only = "--stone-only" in sys.argv
    water_only = "--water-only" in sys.argv
    report: list = []
    if roads_only:
        build_stone_footsteps(report)
        build_dirt_footsteps(report)
    elif stone_only:
        build_stone_footsteps(report)
    elif water_only:
        build_water_sfx(report)
    elif footsteps_only:
        build_footstep_sfx(report)
        build_water_sfx(report)
    else:
        remaster_existing_assets(report)
        build_footstep_sfx(report)
        build_water_sfx(report)
        if not remaster_only:
            build_new_sfx(report)
            build_bgm_tracks(report)

    print("\n=== AUDIO LOUDNESS & QUALITY REPORT ===")
    clipped_total = 0
    for item in report:
        clipped_total += item["clipped"]
        print(f"{item['file']:68s} {item['channels']}ch {item['sampleRate']:5d}Hz {item['duration']:6.2f}s "
              f"peak={item['peakDbfs']:6.2f}dB rms={item['rmsDbfs']:6.2f}dB clip={item['clipped']}")
    print(f"Total assets processed: {len(report)}, total clipped samples: {clipped_total}")
    if clipped_total > 0:
        raise SystemExit("ERROR: Clipped samples detected!")


if __name__ == "__main__":
    main()
