using UnityEngine;

/// <summary>
/// モバイル（Android / iOS）向けのタッチ操作オーバーレイを起動時に構築する入口。
/// 実体は UI Toolkit ベースの <see cref="FrostMobileInputOverlay"/> が仮想 Gamepad を駆動する。
/// タイトル・ログイン画面では <see cref="SetVisible"/> で非表示にする。
/// </summary>
public static class MobileInputOverlay
{
    private static bool _visible = true;

    /// <summary>オーバーレイ生成の判定。モバイル端末、または -touchOverlay 指定時に true。</summary>
    public static bool ShouldCreate => MobilePlatform.TouchControlsRequired;

    /// <summary>オーバーレイの表示/非表示を切り替える（タイトル・ログイン画面では隠す）。</summary>
    public static void SetVisible(bool visible)
    {
        _visible = visible;
        if (FrostMobileInputOverlay.Instance != null)
            FrostMobileInputOverlay.Instance.SetVisible(visible);
    }

    /// <summary>アプリ起動時に 1 回だけオーバーレイを構築する。</summary>
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        if (!ShouldCreate)
            return;

        Debug.Log("[MobileInputOverlay] touch overlay enabled");
        LockLandscapeOrientation();

        FrostMobileInputOverlay overlay = FrostMobileInputOverlay.EnsureInstance();
        overlay.SetVisible(_visible);
    }

    /// <summary>モバイルでは横向き（両方向）に固定する。</summary>
    private static void LockLandscapeOrientation()
    {
        Screen.autorotateToLandscapeLeft = true;
        Screen.autorotateToLandscapeRight = true;
        Screen.autorotateToPortrait = false;
        Screen.autorotateToPortraitUpsideDown = false;
        Screen.orientation = ScreenOrientation.LandscapeLeft;
    }
}
