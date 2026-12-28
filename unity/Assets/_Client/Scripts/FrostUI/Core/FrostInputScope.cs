using System;
using System.Collections.Generic;

/// <summary>
/// 独立オーバーレイ（デバッグ表示など）の入力要求を <see cref="HudInputGate"/> へ反映し、
/// 解放時に取得前の所有者状態を必ず復元するスコープ。
/// </summary>
public sealed class FrostInputScope : IDisposable
{
    private static readonly HashSet<string> ModalKeys = new(StringComparer.Ordinal);
    private static readonly HashSet<string> ComposingKeys = new(StringComparer.Ordinal);

    private static bool _modalValueBefore;
    private static bool _composingValueBefore;
    private static bool _ownsModalValue;
    private static bool _ownsComposingValue;

    private readonly string _key;
    private bool _modalOpen;
    private bool _composingText;
    private bool _pointerRequired;
    private bool _disposed;

    /// <summary>指定したキーで入力要求スコープを作成する。</summary>
    public FrostInputScope(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            throw new ArgumentException("入力要求キーを指定してください。", nameof(key));

        _key = key.StartsWith("frost.", StringComparison.Ordinal) ? key : "frost." + key;
    }

    /// <summary>モーダル画面としてゲーム操作を止めるかを設定する。</summary>
    public void SetModalOpen(bool required)
    {
        ThrowIfDisposed();
        _modalOpen = required;
        UpdateModalState();
    }

    /// <summary>テキスト入力中としてゲーム操作を止めるかを設定する。</summary>
    public void SetComposingText(bool required)
    {
        ThrowIfDisposed();
        _composingText = required;
        UpdateComposingState();
    }

    /// <summary>ポインターを利用するかを設定する。</summary>
    public void SetPointerRequired(bool required)
    {
        ThrowIfDisposed();
        _pointerRequired = required;
        HudInputGate.SetPointerRequired(_key, required);
    }

    /// <summary>登録したすべての入力要求を解放する。</summary>
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _modalOpen = false;
        _composingText = false;
        _pointerRequired = false;
        UpdateModalState();
        UpdateComposingState();
        HudInputGate.SetPointerRequired(_key, false);
        GC.SuppressFinalize(this);
    }

    /// <summary>テスト用に登録済みのスコープ状態を初期化する。</summary>
    public static void ResetForTests()
    {
        ModalKeys.Clear();
        ComposingKeys.Clear();
        _modalValueBefore = false;
        _composingValueBefore = false;
        _ownsModalValue = false;
        _ownsComposingValue = false;
    }

    private void UpdateModalState()
    {
        if (_modalOpen)
        {
            if (ModalKeys.Add(_key) && ModalKeys.Count == 1)
            {
                _modalValueBefore = HudInputGate.IsModalOpen;
                _ownsModalValue = true;
            }

            HudInputGate.IsModalOpen = true;
            return;
        }

        if (ModalKeys.Remove(_key) && ModalKeys.Count == 0)
            ReleaseModalValue();
    }

    private void UpdateComposingState()
    {
        if (_composingText)
        {
            if (ComposingKeys.Add(_key) && ComposingKeys.Count == 1)
            {
                _composingValueBefore = HudInputGate.IsComposingText;
                _ownsComposingValue = true;
            }

            HudInputGate.IsComposingText = true;
            return;
        }

        if (ComposingKeys.Remove(_key) && ComposingKeys.Count == 0)
            ReleaseComposingValue();
    }

    private static void ReleaseModalValue()
    {
        if (_ownsModalValue && HudInputGate.IsModalOpen)
            HudInputGate.IsModalOpen = _modalValueBefore;

        _modalValueBefore = false;
        _ownsModalValue = false;
    }

    private static void ReleaseComposingValue()
    {
        if (_ownsComposingValue && HudInputGate.IsComposingText)
            HudInputGate.IsComposingText = _composingValueBefore;

        _composingValueBefore = false;
        _ownsComposingValue = false;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(FrostInputScope));
    }
}
