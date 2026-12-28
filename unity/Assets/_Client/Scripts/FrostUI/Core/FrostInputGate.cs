using System;
using System.Collections.Generic;

/// <summary>
/// <see cref="ScreenStack"/> の状態を <see cref="HudInputGate"/> へ反映する。
/// モーダル画面がある間はモーダル、積まれた各画面は "frost.&lt;画面名&gt;" でポインタを要求する。
/// 解放時は取得前の値へ必ず戻す。
/// </summary>
public sealed class FrostInputGate : IDisposable
{
    private readonly ScreenStack _stack;
    private readonly HashSet<string> _pointerKeys = new(StringComparer.Ordinal);
    private bool _ownsModal;
    private bool _modalBefore;
    private bool _ownsComposing;
    private bool _composingBefore;
    private bool _disposed;

    /// <summary>スタックを監視するゲートを作成する。</summary>
    public FrostInputGate(ScreenStack stack)
    {
        _stack = stack ?? throw new ArgumentNullException(nameof(stack));
        _stack.Changed += Sync;
        Sync();
    }

    /// <summary>テキスト入力中としてゲーム操作を止めるかを設定する。</summary>
    public void SetComposingText(bool composing)
    {
        if (_disposed)
            return;

        if (composing && !_ownsComposing)
        {
            _ownsComposing = true;
            _composingBefore = HudInputGate.IsComposingText;
            HudInputGate.IsComposingText = true;
        }
        else if (!composing && _ownsComposing)
        {
            _ownsComposing = false;
            HudInputGate.IsComposingText = _composingBefore;
        }
    }

    /// <summary>登録したすべての入力要求を取得前の状態へ戻す。</summary>
    public void Dispose()
    {
        if (_disposed)
            return;

        _stack.Changed -= Sync;
        SetComposingText(false);
        Release();
        _disposed = true;
    }

    private void Sync()
    {
        if (_disposed)
            return;

        bool modal = _stack.AnyModal;
        if (modal && !_ownsModal)
        {
            _ownsModal = true;
            _modalBefore = HudInputGate.IsModalOpen;
            HudInputGate.IsModalOpen = true;
        }
        else if (!modal && _ownsModal)
        {
            _ownsModal = false;
            HudInputGate.IsModalOpen = _modalBefore;
        }

        foreach (string key in _pointerKeys)
            HudInputGate.SetPointerRequired(key, false);
        _pointerKeys.Clear();
        foreach (string name in _stack.Names)
        {
            string key = "frost." + name;
            _pointerKeys.Add(key);
            HudInputGate.SetPointerRequired(key, true);
        }
    }

    private void Release()
    {
        if (_ownsModal)
        {
            _ownsModal = false;
            HudInputGate.IsModalOpen = _modalBefore;
        }

        foreach (string key in _pointerKeys)
            HudInputGate.SetPointerRequired(key, false);
        _pointerKeys.Clear();
    }
}
