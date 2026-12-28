using UnityEngine.InputSystem;
using UnityEngine.UIElements;

/// <summary>Frost 統合メニューの 1 タブを担当するページ契約。</summary>
public interface IFrostMenuPage
{
    /// <summary>プログラムから指定するページ識別子（例: "character", "bag"）。</summary>
    string PageId { get; }

    /// <summary>上部タブに表示する名前（<see cref="FrostText.MenuTabTitles"/> と一致させる）。</summary>
    string TabTitle { get; }

    /// <summary>このページ表示中のアバターカメラ距離。</summary>
    FrostAvatarCameraMode AvatarCameraMode { get; }

    /// <summary>右下に表示するキー案内。</summary>
    string KeyHint { get; }

    /// <summary>未保存の変更があるか（設定画面などで確認ダイアログを出すために使う）。</summary>
    bool HasUnsavedChanges { get; }

    /// <summary>右側シートに載せるページ本体を構築して返す。</summary>
    VisualElement BuildView();

    /// <summary>左側アバター横に重ねる補助要素を構築して返す。不要なら <see langword="null"/>。</summary>
    VisualElement BuildLeftOverlay();

    /// <summary>ページが選択されたときに呼ばれる。</summary>
    void OnOpened();

    /// <summary>他ページへ切り替わるかメニューが閉じるときに呼ばれる。</summary>
    void OnClosed();

    /// <summary>表示を最新のサーバー配信値へ更新する。</summary>
    void Refresh();

    /// <summary>未保存の変更を破棄する。</summary>
    void DiscardUnsavedChanges();

    /// <summary>ページ固有のキーボード入力を処理する。再描画が必要なら <see langword="true"/>。</summary>
    bool HandleInput(Keyboard keyboard);
}

/// <summary>未保存の変更を保存して確定できるページ契約（設定・UI配置編集など）。</summary>
public interface IFrostSaveableMenuPage : IFrostMenuPage
{
    /// <summary>未保存の変更を保存・適用する。</summary>
    void SaveUnsavedChanges();
}
