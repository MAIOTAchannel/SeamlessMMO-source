using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>設定画面の分類。宣言順は設定画面のタブ順でもある。</summary>
public enum ClientSettingCategory { Display, Graphics, Audio, Controls, KeyBindings, Camera, Interface, Network, Accessibility, System }
/// <summary>設定画面に表示する入力方法。</summary>
public enum ClientSettingKind { Toggle, Choice, Slider, Resolution, KeyBinding, Action }
/// <summary>数値設定の表示単位。</summary>
public enum ClientSettingFormat { Decimal, Integer, Percent, Multiplier, Degrees, Meters, Megabytes, People, Lines }

/// <summary>カタログ内で一意な設定項目の識別子。</summary>
public enum ClientSettingId
{
    ScreenMode, Resolution, FrameRateLimit, VSync, Brightness, QualityLevel, ShadowQuality, TextureQuality, TextureStreaming, TextureStreamingBudget, AntiAliasing, RenderScale, PostProcessing, Bloom, MotionBlur, DepthOfField, FilmGrain, ChromaticAberration, Vignette, AnisotropicFiltering, ShadowDistance, ShadowCascades, LodBias, RealtimeReflectionProbes, SoftParticles, Hdr,
    MasterVolume, MusicVolume, SoundEffectVolume, UserInterfaceVolume, VoiceVolume, MuteWhenUnfocused, CameraSensitivity, InvertCameraY, CameraRotateMode, ToggleSprint, AutoRun,
    // スキルスロット数は Backend の SkillService.LoadoutSlotCount(=6) が正。
    // 拡張するときはカタログ・入力UI・保存・Client・Backend を同時に更新すること。
    MenuKey, AutoRunKey, MoveForwardKey, MoveBackKey, MoveLeftKey, MoveRightKey, JumpKey, SprintKey, SkillSlot1Key, SkillSlot2Key, SkillSlot3Key, SkillSlot4Key, SkillSlot5Key, SkillSlot6Key, InteractKey,
    FieldOfView, CameraDistance, CameraShoulderOffset, CameraFollowDamping, CameraCollision, HudScale, HudOpacity, LockHudLayout, ResetHudLayout, ShowPlayerNames, ShowDamageNumbers, ChatFontSize, ChatLogFilter,
    VisibilityDistance, MaxOtherPlayers, InterpolationDelay, NetworkDiagnostics, ReduceMotion, HighContrast, LargeText, ScreenShake, RestoreDefaults, QuitGame, ConfirmOnQuit,
    ParticleQuality,
}

/// <summary>設定一項目のUI・保存・範囲に関する不変メタデータ。</summary>
public sealed class ClientSettingDefinition
{
    public ClientSettingId Id { get; }
    public ClientSettingCategory Category { get; }
    public string Label { get; }
    public ClientSettingKind Kind { get; }
    public string PreferenceKey { get; }
    public float DefaultValue { get; }
    public float Minimum { get; }
    public float Maximum { get; }
    public float Step { get; }
    public ClientSettingFormat Format { get; }
    public IReadOnlyList<string> Choices { get; }
    public string Description { get; }
    public bool RequiresRestart { get; }
    public bool HasValue => Kind != ClientSettingKind.Action;
    public bool IsIntegerPreference => Kind == ClientSettingKind.Toggle || Kind == ClientSettingKind.Choice || Kind == ClientSettingKind.KeyBinding;

    public ClientSettingDefinition(ClientSettingId id, ClientSettingCategory category, string label, ClientSettingKind kind, string preferenceKey, float defaultValue, string[] choices, string description, bool requiresRestart = false)
    {
        Id = id; Category = category; Label = label ?? string.Empty; Kind = kind; PreferenceKey = preferenceKey; DefaultValue = defaultValue;
        Choices = choices ?? Array.Empty<string>(); Description = description ?? string.Empty; Format = ClientSettingFormat.Integer;
        Minimum = 0f; Maximum = Choices.Count > 0 ? Choices.Count - 1 : 1f; Step = 1f; RequiresRestart = requiresRestart;
    }

    public ClientSettingDefinition(ClientSettingId id, ClientSettingCategory category, string label, string preferenceKey, float defaultValue, float minimum, float maximum, float step, ClientSettingFormat format, string description, bool requiresRestart = false)
    {
        Id = id; Category = category; Label = label ?? string.Empty; Kind = ClientSettingKind.Slider; PreferenceKey = preferenceKey; DefaultValue = defaultValue;
        Minimum = Math.Min(minimum, maximum); Maximum = Math.Max(minimum, maximum); Step = step > 0f ? step : 1f; Format = format;
        Choices = Array.Empty<string>(); Description = description ?? string.Empty; RequiresRestart = requiresRestart;
    }
}

/// <summary>クライアント設定の唯一の項目一覧。追加時はここへ定義し、個別UIへ定数を増やさない。</summary>
public static class ClientSettingsCatalog
{
    private const string Prefix = "Client.Settings.";
    private static readonly string[] DisplayModes = { "ウィンドウ", "ボーダーレス", "フルスクリーン" };
    private static readonly string[] FrameRates = { "30", "60", "120", "144", "240", "無制限" };
    private static readonly string[] OnOff = { "オフ", "オン" };
    private static readonly string[] Quality = { "Mobile", "PC" };
    private static readonly string[] TextureQuality = { "低", "中", "高", "最高" };
    private static readonly string[] Shadow = { "なし", "低", "中", "高" };
    private static readonly string[] Rotate = { "常時回転", "右クリック中" };
    /// <summary>衝突しにくく、ゲーム入力として扱える再割当候補。</summary>
    public static readonly string[] SafeKeyChoices = { "Escape", "F1", "F2", "F3", "F4", "F5", "F6", "F7", "F8", "F9", "F10", "Digit1", "Digit2", "Digit3", "Digit4", "Digit5", "Digit6", "Digit7", "Digit8", "Digit9", "Digit0", "Q", "E", "R", "T", "Y", "U", "I", "O", "P", "W", "A", "S", "D", "Space", "LeftShift" };

    public static readonly IReadOnlyList<ClientSettingDefinition> All = new ClientSettingDefinition[]
    {
        C(ClientSettingId.ScreenMode, ClientSettingCategory.Display, "画面モード", DisplayModes, 1, "画面の表示方法を切り替えます。"), R(), C(ClientSettingId.FrameRateLimit, ClientSettingCategory.Display, "FPS 上限", FrameRates, 1, "無制限は消費電力と発熱が増える場合があります。"), C(ClientSettingId.VSync, ClientSettingCategory.Display, "垂直同期", OnOff, 0, "画面のちらつきを抑えます。"), S(ClientSettingId.Brightness, ClientSettingCategory.Display, "明るさ", 1, .5f, 1.5f, .1f, ClientSettingFormat.Multiplier, "Volumeの露出補正へ即時反映します。"),
        C(ClientSettingId.QualityLevel, ClientSettingCategory.Graphics, "画質プリセット", Quality, 1, "プロジェクトのMobile/PC品質を適用します。"), C(ClientSettingId.ShadowQuality, ClientSettingCategory.Graphics, "影の品質", Shadow, 3, "主光源・追加光源・ソフト影と影解像度を変更します。"), C(ClientSettingId.TextureQuality, ClientSettingCategory.Graphics, "テクスチャ品質", TextureQuality, 3, "グローバルmipmap制限を即時変更します。"), C(ClientSettingId.TextureStreaming, ClientSettingCategory.Graphics, "テクスチャストリーミング", OnOff, 0, "mipmapストリーミングを切り替えます。"), S(ClientSettingId.TextureStreamingBudget, ClientSettingCategory.Graphics, "ストリーミング予算", 512, 128, 2048, 128, ClientSettingFormat.Megabytes, "mipmapストリーミングのメモリ予算を変更します。"), C(ClientSettingId.AntiAliasing, ClientSettingCategory.Graphics, "アンチエイリアス", new [] { "なし", "FXAA", "SMAA", "TAA" }, 2, "全ゲームカメラのURP AAを変更します。"), S(ClientSettingId.RenderScale, ClientSettingCategory.Graphics, "描画倍率", 1, .5f, 1.5f, .1f, ClientSettingFormat.Multiplier, "ランタイムURP複製の描画倍率を変更します。"), C(ClientSettingId.PostProcessing, ClientSettingCategory.Graphics, "ポスト処理", OnOff, 1, "ゲームカメラのポスト処理を切り替えます。"), C(ClientSettingId.Bloom, ClientSettingCategory.Graphics, "ブルーム", OnOff, 1, "シーンVolumeに存在するブルームを切り替えます。"), C(ClientSettingId.MotionBlur, ClientSettingCategory.Graphics, "モーションブラー", OnOff, 0, "シーンVolumeに存在するモーションブラーを切り替えます。"), C(ClientSettingId.DepthOfField, ClientSettingCategory.Graphics, "被写界深度", OnOff, 0, "シーンVolumeに存在する被写界深度を切り替えます。"), C(ClientSettingId.FilmGrain, ClientSettingCategory.Graphics, "フィルム粒子", OnOff, 0, "シーンVolumeに存在するフィルム粒子を切り替えます。"), C(ClientSettingId.ChromaticAberration, ClientSettingCategory.Graphics, "色収差", OnOff, 0, "シーンVolumeに存在する色収差を切り替えます。"), C(ClientSettingId.Vignette, ClientSettingCategory.Graphics, "ビネット", OnOff, 1, "シーンVolumeに存在するビネットを切り替えます。"), C(ClientSettingId.AnisotropicFiltering, ClientSettingCategory.Graphics, "異方性フィルタ", new [] { "無効", "有効", "強制" }, 2, "ランタイム品質の異方性フィルタを変更します。"), S(ClientSettingId.ShadowDistance, ClientSettingCategory.Graphics, "影距離", 120, 0, 200, 10, ClientSettingFormat.Meters, "ランタイムURP複製の影距離を変更します。"), C(ClientSettingId.ShadowCascades, ClientSettingCategory.Graphics, "影カスケード", new [] { "1", "2", "3", "4" }, 3, "ランタイムURP複製のカスケード数を変更します。"), S(ClientSettingId.LodBias, ClientSettingCategory.Graphics, "LOD倍率", 2, .25f, 3, .25f, ClientSettingFormat.Multiplier, "品質LOD倍率を変更します。"), C(ClientSettingId.RealtimeReflectionProbes, ClientSettingCategory.Graphics, "反射プローブ", OnOff, 0, "リアルタイム反射プローブを切り替えます。"), C(ClientSettingId.SoftParticles, ClientSettingCategory.Graphics, "ソフトパーティクル", OnOff, 0, "品質ソフトパーティクルを切り替えます。"), C(ClientSettingId.Hdr, ClientSettingCategory.Graphics, "HDR", OnOff, 1, "ゲームカメラのHDRを切り替えます。"),
        S(ClientSettingId.MasterVolume, ClientSettingCategory.Audio, "マスター音量", 1, 0, 1, .1f, ClientSettingFormat.Percent, "全体の音量を即時変更します。"), S(ClientSettingId.MusicVolume, ClientSettingCategory.Audio, "BGM 音量", 1, 0, 1, .1f, ClientSettingFormat.Percent, "ループ音源またはMusicマーカーへ反映します。"), S(ClientSettingId.SoundEffectVolume, ClientSettingCategory.Audio, "SE 音量", 1, 0, 1, .1f, ClientSettingFormat.Percent, "非ループ音源またはSEマーカーへ反映します。"), S(ClientSettingId.UserInterfaceVolume, ClientSettingCategory.Audio, "UI 音量", 1, 0, 1, .1f, ClientSettingFormat.Percent, "UIマーカー音源へ反映します。"), S(ClientSettingId.VoiceVolume, ClientSettingCategory.Audio, "ボイス音量", 1, 0, 1, .1f, ClientSettingFormat.Percent, "Voiceマーカー音源へ反映します。"), C(ClientSettingId.MuteWhenUnfocused, ClientSettingCategory.Audio, "非アクティブ時ミュート", OnOff, 0, "ウィンドウが非アクティブ時の音を抑えます。"),
        S(ClientSettingId.CameraSensitivity, ClientSettingCategory.Controls, "カメラ感度", 1, .1f, 3, .1f, ClientSettingFormat.Decimal, "カメラ回転速度の倍率です。"), C(ClientSettingId.InvertCameraY, ClientSettingCategory.Controls, "Y軸反転", OnOff, 0, "上下のカメラ操作を反転します。"), C(ClientSettingId.CameraRotateMode, ClientSettingCategory.Controls, "回転操作", Rotate, 0, "カメラを回転できる操作方法です。"), C(ClientSettingId.ToggleSprint, ClientSettingCategory.Controls, "ダッシュ切替", OnOff, 0, "ダッシュキーを押し続ける方式と切替方式で変更します。"), C(ClientSettingId.AutoRun, ClientSettingCategory.Controls, "自動前進", OnOff, 0, "自動前進キーによる切替を有効にします。"),
        K(ClientSettingId.MenuKey, "メニューキー", "Escape", "統合メニューを開くキーです。"), K(ClientSettingId.AutoRunKey, "自動前進キー", "R", "自動前進を切り替えます。"), K(ClientSettingId.MoveForwardKey, "前進キー", "W", "Move入力の前進バインドを変更します。"), K(ClientSettingId.MoveBackKey, "後退キー", "S", "Move入力の後退バインドを変更します。"), K(ClientSettingId.MoveLeftKey, "左移動キー", "A", "Move入力の左バインドを変更します。"), K(ClientSettingId.MoveRightKey, "右移動キー", "D", "Move入力の右バインドを変更します。"), K(ClientSettingId.JumpKey, "ジャンプキー", "Space", "Jumpアクションを変更します。"), K(ClientSettingId.SprintKey, "ダッシュキー", "LeftShift", "Sprintアクションを変更します。"), K(ClientSettingId.SkillSlot1Key, "スキル1キー", "Digit1", "スキルバー1番を使用します。"), K(ClientSettingId.SkillSlot2Key, "スキル2キー", "Digit2", "スキルバー2番を使用します。"), K(ClientSettingId.SkillSlot3Key, "スキル3キー", "Digit3", "スキルバー3番を使用します。"), K(ClientSettingId.SkillSlot4Key, "スキル4キー", "Digit4", "スキルバー4番を使用します。"), K(ClientSettingId.SkillSlot5Key, "スキル5キー", "Digit5", "スキルバー5番を使用します。"), K(ClientSettingId.SkillSlot6Key, "スキル6キー", "Digit6", "スキルバー6番を使用します。"), K(ClientSettingId.InteractKey, "調べるキー", "E", "Interactアクションを変更します。"),
        S(ClientSettingId.FieldOfView, ClientSettingCategory.Camera, "視野角", 70, 50, 100, 5, ClientSettingFormat.Degrees, "カメラの視野角を即時変更します。"), S(ClientSettingId.CameraDistance, ClientSettingCategory.Camera, "カメラ距離", 5, 1.5f, 6, .5f, ClientSettingFormat.Meters, "カメラとの距離を即時変更します。"), S(ClientSettingId.CameraShoulderOffset, ClientSettingCategory.Camera, "肩オフセット", 0, -1, 1, .1f, ClientSettingFormat.Decimal, "カメラの横方向オフセットを即時変更します。"), S(ClientSettingId.CameraFollowDamping, ClientSettingCategory.Camera, "追従スムージング", .05f, 0, .5f, .05f, ClientSettingFormat.Decimal, "カメラの追従を滑らかにします。"), C(ClientSettingId.CameraCollision, ClientSettingCategory.Camera, "壁抜け防止", OnOff, 1, "カメラ衝突判定を有効にします。"),
        S(ClientSettingId.HudScale, ClientSettingCategory.Interface, "HUD倍率", 1, .75f, 1.5f, .05f, ClientSettingFormat.Multiplier, "ゲームHUDのCanvas倍率へ反映します。"), S(ClientSettingId.HudOpacity, ClientSettingCategory.Interface, "HUD不透明度", 1, .3f, 1, .1f, ClientSettingFormat.Percent, "ゲームHUDのCanvasGroupへ反映します。"), C(ClientSettingId.LockHudLayout, ClientSettingCategory.Interface, "HUD配置をロック", OnOff, 0, "オンにすると配置編集画面でもHUDをドラッグできなくなります。"), A(ClientSettingId.ResetHudLayout, ClientSettingCategory.Interface, "UI配置を変更", "専用の配置編集画面を開き、適用するまで保存しません。"), C(ClientSettingId.ShowPlayerNames, ClientSettingCategory.Interface, "プレイヤー名表示", OnOff, 1, "登録済みネームプレートの表示を切り替えます。"), C(ClientSettingId.ShowDamageNumbers, ClientSettingCategory.Interface, "ダメージ数値表示", OnOff, 1, "登録済みダメージ数値UIの表示を切り替えます。"), S(ClientSettingId.ChatFontSize, ClientSettingCategory.Interface, "チャット文字サイズ", 20, 14, 30, 1, ClientSettingFormat.Integer, "チャットHUDの文字サイズへ反映します。"), C(ClientSettingId.ChatLogFilter, ClientSettingCategory.Interface, "チャット表示", new [] { "すべて", "チャット", "ログ" }, 0, "チャットHUDに表示する種類を切り替えます。"),
        S(ClientSettingId.VisibilityDistance, ClientSettingCategory.Network, "表示距離", 100, 10, 300, 10, ClientSettingFormat.Meters, "他プレイヤーの受信範囲を即時変更します。"), S(ClientSettingId.MaxOtherPlayers, ClientSettingCategory.Network, "最大表示人数", 32, 0, 128, 4, ClientSettingFormat.People, "同時に受信する他プレイヤー数です。"), S(ClientSettingId.InterpolationDelay, ClientSettingCategory.Network, "補間遅延", 100, 0, 250, 10, ClientSettingFormat.Integer, "リモート個体の補間と短期外挿へ反映します。"), C(ClientSettingId.NetworkDiagnostics, ClientSettingCategory.Network, "通信診断表示", OnOff, 0, "接続状態・Ping・受信範囲HUDを切り替えます。"),
        C(ClientSettingId.ReduceMotion, ClientSettingCategory.Accessibility, "動きを減らす", OnOff, 0, "カメラ追従を穏やかにし、揺れとモーションブラーを無効化します。"), C(ClientSettingId.HighContrast, ClientSettingCategory.Accessibility, "高コントラスト", OnOff, 0, "HUD文字へ高コントラストの輪郭を付けます。"), C(ClientSettingId.LargeText, ClientSettingCategory.Accessibility, "大きい文字", OnOff, 0, "HUD文字を20%拡大します。"), C(ClientSettingId.ScreenShake, ClientSettingCategory.Accessibility, "画面揺れ", OnOff, 1, "カメラ演出から追加される画面揺れを切り替えます。"),
        C(ClientSettingId.ParticleQuality, ClientSettingCategory.Graphics, "パーティクル品質", new [] { "オフ", "低", "高" }, 2, "戦闘、採取、移動、環境のパーティクル密度を変更します。"),
        A(ClientSettingId.RestoreDefaults, ClientSettingCategory.System, "初期設定に戻す", "全てのローカル設定を既定値へ戻します。"), A(ClientSettingId.QuitGame, ClientSettingCategory.System, "ゲームを終了", "ゲームを終了します。"), C(ClientSettingId.ConfirmOnQuit, ClientSettingCategory.System, "終了前に確認", OnOff, 1, "終了操作を二段階確認にします。"),
    };

    private static readonly Dictionary<ClientSettingId, ClientSettingDefinition> ById = All.ToDictionary(value => value.Id);
    public static ClientSettingDefinition Get(ClientSettingId id) => ById[id];
    public static bool TryGet(ClientSettingId id, out ClientSettingDefinition definition) => ById.TryGetValue(id, out definition);
    public static IReadOnlyList<ClientSettingDefinition> GetCategory(ClientSettingCategory category) => All.Where(value => value.Category == category).ToArray();
    private static ClientSettingDefinition C(ClientSettingId id, ClientSettingCategory category, string label, string[] choices, float value, string description, bool restart = false) => new(id, category, label, ReferenceEquals(choices, OnOff) ? ClientSettingKind.Toggle : ClientSettingKind.Choice, Prefix + id, value, choices, description, restart);
    private static ClientSettingDefinition R() => new(ClientSettingId.Resolution, ClientSettingCategory.Display, "解像度", ClientSettingKind.Resolution, Prefix + ClientSettingId.Resolution, 0, Array.Empty<string>(), "実行環境で利用可能な解像度を選びます。");
    private static ClientSettingDefinition S(ClientSettingId id, ClientSettingCategory category, string label, float value, float min, float max, float step, ClientSettingFormat format, string description) => new(id, category, label, Prefix + id, value, min, max, step, format, description);
    private static ClientSettingDefinition K(ClientSettingId id, string label, string defaultKey, string description) => new(id, ClientSettingCategory.KeyBindings, label, ClientSettingKind.KeyBinding, Prefix + id, Array.IndexOf(SafeKeyChoices, defaultKey), SafeKeyChoices, description);
    private static ClientSettingDefinition A(ClientSettingId id, ClientSettingCategory category, string label, string description) => new(id, category, label, ClientSettingKind.Action, null, 0, Array.Empty<string>(), description);
}
