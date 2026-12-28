using System;
using System.Runtime.InteropServices;
using UnityEngine;

/// <summary>
/// Windows のネイティブ IME コンテキストを、ゲーム内の文字入力開始時だけ開く補助。
///
/// <para>
/// Input System の <c>Keyboard.SetIMEEnabled</c> はアプリが IME 変換文字列を受け取る
/// 準備をする API であり、選択中の Windows IME を「入力オン」にするものではない。
/// 日本語キーボードの半角／全角・カタカナ／ひらがなキーは OS が処理するため、本クラスは
/// そのキーを横取りせず、チャットを開いたときだけ現在の IME コンテキストを開く。
/// </para>
///
/// <para>
/// IME が未インストールのレイアウトでは何も変更しない。Windows 以外では常に安全な
/// no-op となる。
/// </para>
/// </summary>
public static class WindowsImeSupport
{
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr windowHandle, out uint processId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentProcessId();

    [DllImport("imm32.dll")]
    private static extern IntPtr ImmGetContext(IntPtr windowHandle);

    [DllImport("imm32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ImmSetOpenStatus(IntPtr inputContext, [MarshalAs(UnmanagedType.Bool)] bool open);

    [DllImport("imm32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ImmReleaseContext(IntPtr windowHandle, IntPtr inputContext);
#endif

    /// <summary>
    /// フォアグラウンドにある自アプリの現在の IME を入力オンにする。
    /// 未対応環境、フォーカス外、IME 非搭載レイアウトでは <c>false</c> を返す。
    /// </summary>
    public static bool TryOpenCurrentIme()
    {
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
        if (!Application.isFocused)
            return false;

        IntPtr windowHandle = GetForegroundWindow();
        if (windowHandle == IntPtr.Zero)
            return false;

        GetWindowThreadProcessId(windowHandle, out uint windowProcessId);
        if (windowProcessId != GetCurrentProcessId())
            return false;

        IntPtr inputContext = ImmGetContext(windowHandle);
        if (inputContext == IntPtr.Zero)
            return false;

        try
        {
            return ImmSetOpenStatus(inputContext, open: true);
        }
        finally
        {
            ImmReleaseContext(windowHandle, inputContext);
        }
#else
        return false;
#endif
    }
}
