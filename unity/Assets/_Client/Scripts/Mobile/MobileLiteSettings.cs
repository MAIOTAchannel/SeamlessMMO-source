/// <summary>
/// モバイル端末向けの軽量な描画・負荷設定。設定カタログの既定値は PC 向け（影距離 120m・カスケード 4・
/// SMAA・描画倍率 1.0・HDR/ブルーム有効）で、実行時にそれが Mobile 用の URP 設定を上書きするため、
/// スマホでは重くなる。初回（このバージョンの設定が未適用）だけ、この軽量値を設定へ書き込む。
/// 以後は設定画面で自由に変更でき、保存値が優先される。
/// </summary>
public static class MobileLiteSettings
{
    /// <summary>適用済みを示す PlayerPrefs キー。値を上げると全端末で再適用される。</summary>
    public const string AppliedKey = "Client.Settings.MobileLiteV1";

    /// <summary>FPS 上限。発熱と消費電力を抑え、フレーム時間を安定させる。</summary>
    public const int FrameRateLimit = 30;

    /// <summary>他プレイヤー・オブジェクトの表示距離（m）。</summary>
    public const float VisibilityDistance = 60f;

    /// <summary>同時に表示する他プレイヤーの上限。</summary>
    public const int MaxOtherPlayers = 16;

    /// <summary>軽量設定を適用すべきか。実機のモバイルで、まだ適用していない場合に true。</summary>
    public static bool ShouldApply(bool isMobilePlatform, int appliedFlag)
    {
        return isMobilePlatform && appliedFlag == 0;
    }

    /// <summary>カタログ設定の軽量値を返す。対象外の設定は false。</summary>
    public static bool TryGetCatalogValue(ClientSettingId id, out float value)
    {
        switch (id)
        {
            case ClientSettingId.RenderScale: value = 0.7f; return true;       // 2560x1096 の約半分の画素数
            case ClientSettingId.ShadowQuality: value = 1f; return true;       // 低（ハード影・1024）
            case ClientSettingId.ShadowDistance: value = 30f; return true;
            case ClientSettingId.ShadowCascades: value = 0f; return true;      // 1 カスケード
            case ClientSettingId.AntiAliasing: value = 0f; return true;        // なし
            case ClientSettingId.PostProcessing: value = 0f; return true;
            case ClientSettingId.Bloom: value = 0f; return true;
            case ClientSettingId.Vignette: value = 0f; return true;
            case ClientSettingId.Hdr: value = 0f; return true;
            case ClientSettingId.LodBias: value = 1f; return true;
            case ClientSettingId.TextureQuality: value = 2f; return true;      // 高（mip を 1 段落とす）
            default: value = 0f; return false;
        }
    }
}
