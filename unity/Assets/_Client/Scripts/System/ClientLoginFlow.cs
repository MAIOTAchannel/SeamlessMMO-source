using System.Text;

/// <summary>スタート画面〜ログイン画面の状態・入力バッファ・入力検証を持つロジック。</summary>
/// <remarks>
/// Unity API に依存しないため EditMode テストでそのまま検証できる
/// （<see cref="ClientMenuSettings"/> と同じ方針）。描画とネットワークは
/// <see cref="TitleScreenPresenter"/> と <see cref="Client"/> が担当する。
///
/// ユーザー名・パスワードの形式規則は AuthServer の
/// <c>AuthGrpcService.ValidateCredentialsFormat</c> と同じ値にしてある。サーバーが
/// 最終判定を持つが、往復する前に画面側で理由を出せるよう二重に持つ。値を変える場合は
/// 両方を揃えること（docs/title-login-screen-spec.md 第 3 章）。
/// </remarks>
public sealed class ClientLoginFlow
{
    /// <summary>ユーザー名の最小文字数。AuthServer と同値。</summary>
    public const int MinUsernameLength = 3;

    /// <summary>ユーザー名の最大文字数。AuthServer と同値。</summary>
    public const int MaxUsernameLength = 32;

    /// <summary>パスワードの最小文字数。AuthServer と同値。</summary>
    public const int MinPasswordLength = 8;

    /// <summary>パスワード入力欄が受け付ける上限。サーバー側に上限は無く、暴走入力を止めるだけ。</summary>
    public const int MaxPasswordLength = 64;

    /// <summary>画面の状態。</summary>
    public enum Screen
    {
        /// <summary>スタート画面（「はじめる」「終了」）。</summary>
        Title,

        /// <summary>ログイン画面（入力欄と各ボタン）。</summary>
        Login,

        /// <summary>認証・接続の応答待ち。入力は受け付けない。</summary>
        Connecting,

        /// <summary>セッション確立済み。画面は閉じられている。</summary>
        Playing,
    }

    /// <summary>ログイン画面の入力欄。</summary>
    public enum Field
    {
        /// <summary>ユーザー名。</summary>
        Username,

        /// <summary>パスワード。伏せ字で表示する。</summary>
        Password,
    }

    /// <summary>ログイン画面の送信操作。</summary>
    public enum Submit
    {
        /// <summary>既存アカウントでログインする。</summary>
        SignIn,

        /// <summary>アカウントを作成してからログインする。</summary>
        Register,
    }

    private readonly StringBuilder _username = new();
    private readonly StringBuilder _password = new();
    private int _selectionStart;
    private int _selectionLength;

    /// <summary>現在の画面。</summary>
    public Screen State { get; private set; } = Screen.Title;

    /// <summary>文字入力を受け取る入力欄。</summary>
    public Field FocusedField { get; private set; } = Field.Username;

    /// <summary>入力中のユーザー名。</summary>
    public string Username => _username.ToString();

    /// <summary>入力中のパスワード。</summary>
    public string Password => _password.ToString();

    /// <summary>画面下部に出す案内・エラー文。無ければ空文字。</summary>
    public string StatusMessage { get; private set; } = string.Empty;

    /// <summary><see cref="StatusMessage"/> がエラーかどうか（表示色の切り替えに使う）。</summary>
    public bool StatusIsError { get; private set; }

    /// <summary>応答待ちで入力を受け付けない状態か。</summary>
    public bool IsBusy => State == Screen.Connecting;

    public bool HasSelection => _selectionLength > 0;

    /// <summary>
    /// 前回ログインしたユーザー名を初期値として入れる。空文字なら何もしない。
    /// </summary>
    /// <param name="username">復元するユーザー名。</param>
    public void PrefillUsername(string username)
    {
        if (string.IsNullOrEmpty(username))
            return;

        _username.Clear();
        AppendFiltered(_username, username, MaxUsernameLength);
        ClearSelection();
    }

    /// <summary>
    /// スタート画面からログイン画面へ進む。入力欄はユーザー名から始める。
    /// </summary>
    public void GoToLogin()
    {
        if (State != Screen.Title)
            return;

        State = Screen.Login;
        // 前回入力済みなら（記憶したユーザー名など）パスワードから入力できるようにする。
        FocusedField = _username.Length > 0 ? Field.Password : Field.Username;
        SetStatus(string.Empty, isError: false);
    }

    /// <summary>
    /// ログイン画面からスタート画面へ戻る。パスワードは画面に残さず捨てる。
    /// </summary>
    public void BackToTitle()
    {
        if (State != Screen.Login)
            return;

        State = Screen.Title;
        _password.Clear();
        ClearSelection();
        SetStatus(string.Empty, isError: false);
    }

    /// <summary>入力欄を選ぶ。</summary>
    /// <param name="field">選択する入力欄。</param>
    public void FocusField(Field field)
    {
        if (IsBusy)
            return;

        FocusedField = field;
        ClearSelection();
    }

    /// <summary>入力欄を次へ送る（Tab / Enter 用）。</summary>
    public void FocusNextField()
        => FocusField(FocusedField == Field.Username ? Field.Password : Field.Username);

    public void AppendCharacter(char character)
        => AppendText(character.ToString());

    /// <summary>
    /// モバイルの TouchScreenKeyboard の結果など、選択中の入力欄の全文を一括差し替えます。
    /// </summary>
    /// <param name="text">差し替える全文（長すぎる分は切り捨て）。</param>
    public void ReplaceFocusedFieldText(string text)
    {
        if (IsBusy || State != Screen.Login)
            return;

        StringBuilder target = GetFocusedTarget();
        target.Clear();
        ClearSelection();
        int maximum = FocusedField == Field.Username ? MaxUsernameLength : MaxPasswordLength;
        AppendFiltered(target, text ?? string.Empty, maximum);
    }

    public void AppendText(string text)
    {
        if (IsBusy || State != Screen.Login)
            return;

        StringBuilder target = GetFocusedTarget();
        int maximum = FocusedField == Field.Username ? MaxUsernameLength : MaxPasswordLength;
        RemoveSelection(target);
        AppendFiltered(target, text, maximum);
    }

    public void Backspace()
    {
        if (IsBusy || State != Screen.Login)
            return;

        StringBuilder target = GetFocusedTarget();
        if (RemoveSelection(target))
            return;

        if (target.Length > 0)
            target.Length--;
    }

    public void SelectAll()
    {
        if (IsBusy || State != Screen.Login)
            return;

        _selectionStart = 0;
        _selectionLength = GetFocusedTarget().Length;
    }

    public string GetSelectedText()
    {
        if (IsBusy || State != Screen.Login || _selectionLength == 0)
            return string.Empty;

        StringBuilder target = GetFocusedTarget();
        int start = Clamp(_selectionStart, 0, target.Length);
        int length = Clamp(_selectionLength, 0, target.Length - start);
        return target.ToString(start, length);
    }

    public void CutSelection()
    {
        if (IsBusy || State != Screen.Login)
            return;

        RemoveSelection(GetFocusedTarget());
    }

    /// <summary>
    /// 入力内容を検証し、問題が無ければ応答待ちへ移る。
    /// </summary>
    /// <param name="submit">ログインか新規登録か。</param>
    /// <returns>応答待ちへ移れたら <c>true</c>。検証で弾いた場合は <c>false</c>。</returns>
    public bool TrySubmit(Submit submit)
    {
        if (IsBusy || State != Screen.Login)
            return false;

        string error = ValidateCredentials(Username, Password);
        if (error != null)
        {
            SetStatus(error, isError: true);
            return false;
        }

        State = Screen.Connecting;
        SetStatus(submit == Submit.Register ? "アカウントを作成しています…" : "ログインしています…", isError: false);
        return true;
    }

    /// <summary>
    /// 認証・接続が失敗したことを受けてログイン画面へ戻す。
    /// </summary>
    /// <param name="error">画面に出す失敗理由。</param>
    public void ReportFailure(string error)
    {
        if (State != Screen.Connecting)
            return;

        State = Screen.Login;
        FocusedField = Field.Password;
        ClearSelection();
        SetStatus(string.IsNullOrEmpty(error) ? "ログインに失敗しました。" : error, isError: true);
    }

    /// <summary>
    /// セッション確立を受けて画面を閉じる状態へ移す。パスワードは保持しない。
    /// </summary>
    public void ReportSuccess()
    {
        State = Screen.Playing;
        _password.Clear();
        ClearSelection();
        SetStatus(string.Empty, isError: false);
    }

    /// <summary>
    /// ユーザー名とパスワードの形式を検証する。
    /// </summary>
    /// <param name="username">検証するユーザー名。</param>
    /// <param name="password">検証するパスワード。</param>
    /// <returns>問題があれば表示用のメッセージ、無ければ <c>null</c>。</returns>
    public static string ValidateCredentials(string username, string password)
    {
        username ??= string.Empty;
        password ??= string.Empty;

        if (username.Length < MinUsernameLength || username.Length > MaxUsernameLength)
            return $"ユーザー名は {MinUsernameLength}〜{MaxUsernameLength} 文字で入力してください。";

        foreach (char c in username)
        {
            // ここで弾けば往復せずに理由を出せる。
            if (!IsAsciiLetterOrDigit(c) && c != '_' && c != '-')
                return "ユーザー名に使えるのは半角英数字と '_' '-' だけです。";
        }

        if (password.Length < MinPasswordLength)
            return $"パスワードは {MinPasswordLength} 文字以上で入力してください。";

        return null;
    }

    /// <summary>
    /// 入力欄の表示文字列を組み立てる。パスワードは伏せ字にし、選択中の欄にだけカーソルを出す。
    /// </summary>
    /// <param name="label">欄の見出し。</param>
    /// <param name="value">入力済みの文字列。</param>
    /// <param name="masked">伏せ字にするか。</param>
    /// <param name="focused">選択中の欄か。</param>
    /// <returns>行へ流し込む文字列。</returns>
    public static string BuildFieldDisplay(string label, string value, bool masked, bool focused)
    {
        value ??= string.Empty;
        string shown = masked ? new string('●', value.Length) : value;
        string caret = focused ? "|" : string.Empty;
        return $"{label}  {shown}{caret}";
    }

    private void SetStatus(string message, bool isError)
    {
        StatusMessage = message ?? string.Empty;
        StatusIsError = isError;
    }

    private StringBuilder GetFocusedTarget()
        => FocusedField == Field.Username ? _username : _password;

    private bool RemoveSelection(StringBuilder target)
    {
        if (_selectionLength == 0)
            return false;

        int start = Clamp(_selectionStart, 0, target.Length);
        int length = Clamp(_selectionLength, 0, target.Length - start);
        if (length > 0)
            target.Remove(start, length);
        ClearSelection();
        return length > 0;
    }

    private void ClearSelection()
    {
        _selectionStart = 0;
        _selectionLength = 0;
    }

    private static int Clamp(int value, int minimum, int maximum)
        => System.Math.Max(minimum, System.Math.Min(maximum, value));

    /// <summary>
    /// 制御文字を捨てつつ上限まで詰める。IME を使わない前提のため、そのまま 1 文字ずつ積む。
    /// </summary>
    private static void AppendFiltered(StringBuilder target, string text, int maxLength)
    {
        if (string.IsNullOrEmpty(text))
            return;

        foreach (char c in text)
        {
            if (char.IsControl(c) || target.Length >= maxLength)
                continue;

            target.Append(c);
        }
    }

    /// <summary>
    /// 半角英数字かどうか。
    ///
    /// AuthServer は <c>char.IsLetterOrDigit</c> で判定しているため全角文字も通るが、
    /// クライアント側は IME の状態で結果が変わらないよう ASCII だけに絞る（サーバーより厳しい側）。
    /// </summary>
    private static bool IsAsciiLetterOrDigit(char c)
        => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9';
}

public sealed class LoginBackspaceRepeater
{
    public const float InitialDelaySeconds = 0.45f;
    public const float IntervalSeconds = 0.05f;

    private bool _wasHeld;
    private float _nextRepeatTime;

    public int Update(bool pressedThisFrame, bool isHeld, float unscaledTime)
    {
        if (pressedThisFrame)
        {
            _wasHeld = true;
            _nextRepeatTime = unscaledTime + InitialDelaySeconds;
            return 1;
        }

        if (!isHeld)
        {
            _wasHeld = false;
            return 0;
        }

        if (!_wasHeld || unscaledTime < _nextRepeatTime)
            return 0;

        int count = 1 + (int)System.Math.Floor((unscaledTime - _nextRepeatTime) / IntervalSeconds);
        _nextRepeatTime += count * IntervalSeconds;
        return count;
    }

    public void Reset()
    {
        _wasHeld = false;
        _nextRepeatTime = 0f;
    }
}
