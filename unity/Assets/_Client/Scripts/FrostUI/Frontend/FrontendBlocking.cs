using UnityEngine;

/// <summary>
/// タイトル・ログイン画面がゲーム操作を止めているかを Frost のフロントエンド実装から判定する。
/// デバッグ系はこのファサードだけを参照する。
/// </summary>
public static class FrontendBlocking
{
    /// <summary>タイトル・ログイン画面が表示中でゲーム操作を止めているか。</summary>
    public static bool IsBlocking => FrostFrontendPresenter.IsBlocking;

    /// <summary>オフラインデバッグのためにタイトル・ログイン画面を閉じる。</summary>
    public static void DismissForOfflineDebug()
    {
        Object.FindFirstObjectByType<FrostFrontendPresenter>()?.DismissForOfflineDebug();
    }

    /// <summary>取引実証のデモが認証を済ませた後にタイトル・ログイン画面を閉じる。</summary>
    public static void DismissForAuthenticatedTradeProof()
    {
        Object.FindFirstObjectByType<FrostFrontendPresenter>()?.DismissForAuthenticatedTradeProof();
    }
}
