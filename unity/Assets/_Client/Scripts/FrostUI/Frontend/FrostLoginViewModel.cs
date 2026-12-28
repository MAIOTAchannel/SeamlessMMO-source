using System;

/// <summary>ログイン面の状態遷移と表示文言を扱う。UnityEngine に依存しない。</summary>
/// <remarks>入力値の形式検証は <see cref="ClientLoginFlow.ValidateCredentials"/> に揃える。</remarks>
public sealed class FrostLoginViewModel
{
    /// <summary>面の段階。</summary>
    public enum Phase
    {
        /// <summary>入力を受け付ける。</summary>
        Editing,

        /// <summary>認証・接続の応答待ち。</summary>
        Submitting,

        /// <summary>セッション確立済み。</summary>
        Succeeded,
    }

    /// <summary>状態行の色分け。</summary>
    public enum StatusTone
    {
        /// <summary>何も表示しない。</summary>
        None,

        /// <summary>くるくる付きの待機表示。</summary>
        Busy,

        /// <summary>成功。</summary>
        Success,

        /// <summary>失敗。</summary>
        Error,
    }

    /// <summary>現在の段階。</summary>
    public Phase CurrentPhase { get; private set; } = Phase.Editing;

    /// <summary>状態行の色分け。</summary>
    public StatusTone Tone { get; private set; } = StatusTone.None;

    /// <summary>状態行の文言。</summary>
    public string StatusText { get; private set; } = string.Empty;

    /// <summary>次にフォーカスすべき入力欄。</summary>
    public ClientLoginFlow.Field FocusField { get; private set; } = ClientLoginFlow.Field.Username;

    /// <summary>応答待ちの送信操作。</summary>
    public ClientLoginFlow.Submit PendingSubmit { get; private set; } = ClientLoginFlow.Submit.SignIn;

    /// <summary>入力欄とボタンを操作できるか。</summary>
    public bool CanEdit => CurrentPhase == Phase.Editing;

    /// <summary>状態が変わったときに通知する。</summary>
    public event Action Changed;

    /// <summary>初期表示のユーザー名を決め、最初にフォーカスする欄を決める。</summary>
    public string Prefill(string savedUsername, string configuredUsername)
    {
        string username = !string.IsNullOrWhiteSpace(savedUsername) ? savedUsername.Trim() : (configuredUsername ?? string.Empty).Trim();
        if (username.Length > ClientLoginFlow.MaxUsernameLength)
            username = username.Substring(0, ClientLoginFlow.MaxUsernameLength);

        FocusField = username.Length > 0 ? ClientLoginFlow.Field.Password : ClientLoginFlow.Field.Username;
        Changed?.Invoke();
        return username;
    }

    /// <summary>入力を検証し、問題なければ応答待ちへ移る。</summary>
    public bool TryBeginSubmit(string username, string password, ClientLoginFlow.Submit submit)
    {
        if (!CanEdit)
            return false;

        string error = ClientLoginFlow.ValidateCredentials(username, password);
        if (error != null)
        {
            FocusField = IsUsernameValid(username) ? ClientLoginFlow.Field.Password : ClientLoginFlow.Field.Username;
            SetStatus(StatusTone.Error, error);
            return false;
        }

        CurrentPhase = Phase.Submitting;
        PendingSubmit = submit;
        SetStatus(StatusTone.Busy, submit == ClientLoginFlow.Submit.Register ? FrostText.LoginRegistering : FrostText.LoginConnecting);
        return true;
    }

    /// <summary>認証・接続の結果を反映する。応答待ち以外では無視する。</summary>
    public void ReportResult(bool success, string error)
    {
        if (CurrentPhase != Phase.Submitting)
            return;

        if (success)
        {
            CurrentPhase = Phase.Succeeded;
            SetStatus(StatusTone.Success, FrostText.LoginConnected);
            return;
        }

        CurrentPhase = Phase.Editing;
        FocusField = ClientLoginFlow.Field.Password;
        SetStatus(StatusTone.Error, string.IsNullOrWhiteSpace(error) ? FrostText.LoginFailureFallback : error);
    }

    /// <summary>送信できない理由（クライアント未準備など）を表示する。段階は変えない。</summary>
    public void ReportBlocked(string message)
    {
        if (CurrentPhase == Phase.Editing)
            SetStatus(StatusTone.Error, message ?? string.Empty);
    }

    /// <summary>AuthServer の URL から左下に出すホスト名を作る。</summary>
    public static string FormatServerLabel(string address)
    {
        if (string.IsNullOrWhiteSpace(address))
            return FrostText.DefaultServerLabel;

        if (Uri.TryCreate(address.Trim(), UriKind.Absolute, out Uri uri) && !string.IsNullOrEmpty(uri.Host))
            return uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";

        return address.Trim();
    }

    /// <summary>左下の版と接続先の表示を作る。</summary>
    public static string FormatBuildInfo(string version, string serverLabel)
        => $"v{version}　{serverLabel}";

    private static bool IsUsernameValid(string username)
        => ClientLoginFlow.ValidateCredentials(username, new string('x', ClientLoginFlow.MinPasswordLength)) == null;

    private void SetStatus(StatusTone tone, string text)
    {
        Tone = tone;
        StatusText = text;
        Changed?.Invoke();
    }
}
