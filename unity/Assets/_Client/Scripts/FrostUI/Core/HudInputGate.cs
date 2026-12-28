using System.Collections.Generic;

/// <summary>
/// 文字入力中に、他の HUD のショートカットが誤爆しないようにするための共有フラグ。
///
/// チャット入力欄を開いている間に <c>J</c> や <c>P</c> がそのままショートカットとして
/// 解釈されると、文字を打つだけでパネルが開閉してしまう。各 HUD はキー処理の冒頭で
/// <see cref="IsComposingText"/> を確認する（docs/chat-system-spec.md 第 6 章）。
/// </summary>
public static class HudInputGate
{
    /// <summary>
    /// マウス操作を要求している HUD の名前。
    ///
    /// 「今いくつのパネルが開いているか」ではなく**どのパネルが開いているか**を持つ。
    /// 単純なカウンタだと、同じパネルが二重に閉じたときに数がずれてカーソルが
    /// 解放されっぱなしになる。
    /// </summary>
    private static readonly HashSet<string> PointerRequesters = new();

    /// <summary>チャット入力欄などで文字を入力中かどうか。</summary>
    public static bool IsComposingText { get; set; }

    /// <summary>
    /// メニューなどのモーダル画面が開いているかどうか（docs/quest-journal-spec.md 第 4 章）。
    ///
    /// メニューとクエスト管理画面はどちらも矢印キーを使うため、モーダルが開いている間は
    /// 他の HUD がキー入力を受け付けない。モーダル自身はこのフラグを見ない
    /// （見ると自分で閉じられなくなるため）。
    /// </summary>
    public static bool IsModalOpen { get; set; }

    /// <summary>
    /// マウスカーソルを解放すべきかどうか。
    ///
    /// <see cref="ThirdPersonCamera"/> の <c>AlwaysRotate</c> モードはカーソルを常時
    /// 画面中央へロックするため、そのままでは HUD をクリックできない。パネルが開いている
    /// 間だけカメラ側がロックを見送る。
    /// </summary>
    public static bool WantsPointer => PointerRequesters.Count > 0;

    /// <summary>
    /// パネルの表示状態を登録する。<see cref="HudPanel.SetVisible"/> から呼ばれる。
    /// </summary>
    /// <param name="key">パネルの識別子。</param>
    /// <param name="required">表示中なら true。</param>
    public static void SetPointerRequired(string key, bool required)
    {
        if (string.IsNullOrEmpty(key))
            return;

        if (required)
            PointerRequesters.Add(key);
        else
            PointerRequesters.Remove(key);
    }

    /// <summary>
    /// テスト用に状態を初期化する。実行時には呼ばない。
    /// </summary>
    public static void ResetForTests()
    {
        PointerRequesters.Clear();
        IsComposingText = false;
        IsModalOpen = false;
    }
}
