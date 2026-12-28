using System;
using UnityEngine;

/// <summary>
/// 端末種別とタッチ操作の有効判定を一元管理します。
///
/// 実機のモバイルでは常にタッチ操作を使います。Windows/Linux のエディタ・Player では
/// <c>-touchControls</c> 引数または環境変数 <c>SEAMLESS_FORCE_TOUCH</c> を指定したときだけ
/// 有効になるため、通常のデスクトップ操作へ影響しません。
/// </summary>
public static class MobilePlatform
{
    /// <summary>エディタでタッチ操作を確認するための起動引数。</summary>
    public const string ForceArgument = "-touchControls";

    /// <summary>エディタでタッチ操作を確認するための環境変数名。</summary>
    public const string ForceEnvironmentVariable = "SEAMLESS_FORCE_TOUCH";

    private static bool? forceOverrideForTests;

    /// <summary>実行中のプラットフォームがモバイルかどうか。</summary>
    public static bool IsMobileDevice =>
        Application.isMobilePlatform || SystemInfo.deviceType == DeviceType.Handheld;

    /// <summary>タッチ操作 UI を有効にすべきかどうか。</summary>
    public static bool TouchControlsRequired => IsMobileDevice || IsForced;

    /// <summary>エディタ確認用の強制フラグ。</summary>
    public static bool IsForced
    {
        get
        {
            if (forceOverrideForTests.HasValue)
                return forceOverrideForTests.Value;

            if (HasLaunchArgument(ForceArgument))
                return true;

            // 従来の確認用引数 -touchOverlay も同じ強制扱いにする（判定を一箇所へ集約）。
            if (HasLaunchArgument("-touchOverlay"))
                return true;

            string value = GetEnvironmentVariable(ForceEnvironmentVariable);
            return string.Equals(value, "1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>テストから強制フラグを固定します。<see langword="null"/> で解除します。</summary>
    public static void SetForcedForTests(bool? forced)
    {
        forceOverrideForTests = forced;
    }

    private static bool HasLaunchArgument(string name)
    {
        string[] arguments = Environment.GetCommandLineArgs();
        for (int index = 0; index < arguments.Length; index++)
        {
            if (string.Equals(arguments[index], name, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static string GetEnvironmentVariable(string name)
    {
        try
        {
            return Environment.GetEnvironmentVariable(name);
        }
        catch (Exception)
        {
            return null;
        }
    }
}
