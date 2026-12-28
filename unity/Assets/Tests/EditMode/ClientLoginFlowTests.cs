using NUnit.Framework;
using System.Collections.Generic;

/// <summary>
/// スタート画面・ログイン画面の状態遷移と入力検証（docs/title-login-screen-spec.md 3・6 章）を固定するテスト。
///
/// ClientLoginFlow は MonoBehaviour ではないプレーンなクラスなので、描画（TitleScreenPresenter）と
/// 認証・接続（Client）には触れない。
/// </summary>
[TestFixture]
public class ClientLoginFlowTests
{
    private static ClientLoginFlow CreateLoginScreen(string username = "Player1", string password = "password123")
    {
        var flow = new ClientLoginFlow();
        flow.GoToLogin();
        Type(flow, ClientLoginFlow.Field.Username, username);
        Type(flow, ClientLoginFlow.Field.Password, password);
        return flow;
    }

    private static void Type(ClientLoginFlow flow, ClientLoginFlow.Field field, string text)
    {
        flow.FocusField(field);
        foreach (char c in text)
            flow.AppendCharacter(c);
    }

    [Test]
    public void NewFlow_StartsOnTitleScreen()
    {
        var flow = new ClientLoginFlow();

        Assert.AreEqual(ClientLoginFlow.Screen.Title, flow.State);
        Assert.IsFalse(flow.IsBusy);
    }

    [Test]
    public void GoToLogin_FocusesPasswordWhenUsernameIsPrefilled()
    {
        var flow = new ClientLoginFlow();
        flow.PrefillUsername("Player1");
        flow.GoToLogin();

        Assert.AreEqual(ClientLoginFlow.Screen.Login, flow.State);
        Assert.AreEqual("Player1", flow.Username);
        Assert.AreEqual(ClientLoginFlow.Field.Password, flow.FocusedField);
    }

    [Test]
    public void GoToLogin_FocusesUsernameWhenNothingIsPrefilled()
    {
        var flow = new ClientLoginFlow();
        flow.GoToLogin();

        Assert.AreEqual(ClientLoginFlow.Field.Username, flow.FocusedField);
    }

    [Test]
    public void AppendCharacter_WritesIntoFocusedFieldOnly()
    {
        var flow = CreateLoginScreen("abc", "password123");

        Assert.AreEqual("abc", flow.Username);
        Assert.AreEqual("password123", flow.Password);
    }

    [Test]
    public void AppendCharacter_DropsControlCharactersAndRespectsMaxLength()
    {
        var flow = new ClientLoginFlow();
        flow.GoToLogin();

        Type(flow, ClientLoginFlow.Field.Username, "a\n\tb");
        Assert.AreEqual("ab", flow.Username, "改行・タブなどの制御文字は積まない。");

        Type(flow, ClientLoginFlow.Field.Username, new string('x', ClientLoginFlow.MaxUsernameLength + 10));
        Assert.AreEqual(ClientLoginFlow.MaxUsernameLength, flow.Username.Length);

        Type(flow, ClientLoginFlow.Field.Password, new string('y', ClientLoginFlow.MaxPasswordLength + 10));
        Assert.AreEqual(ClientLoginFlow.MaxPasswordLength, flow.Password.Length);
    }

    [Test]
    public void Backspace_RemovesLastCharacterOfFocusedField()
    {
        var flow = CreateLoginScreen("abc", "password123");

        flow.FocusField(ClientLoginFlow.Field.Username);
        flow.Backspace();

        Assert.AreEqual("ab", flow.Username);
        Assert.AreEqual("password123", flow.Password);
    }

    [Test]
    public void Backspace_OnEmptyFieldDoesNothing()
    {
        var flow = new ClientLoginFlow();
        flow.GoToLogin();

        Assert.DoesNotThrow(() => flow.Backspace());
        Assert.AreEqual(string.Empty, flow.Username);
    }

    [Test]
    public void SelectAllAndPaste_ReplacesTheFocusedFieldAndFiltersClipboardText()
    {
        var flow = CreateLoginScreen("Player1", "password123");
        flow.FocusField(ClientLoginFlow.Field.Username);
        flow.SelectAll();
        flow.AppendText("Next\nPlayer");

        Assert.AreEqual("NextPlayer", flow.Username);
        Assert.IsFalse(flow.HasSelection);
    }

    [Test]
    public void CutSelection_OnlyRemovesTheSelectedText()
    {
        var flow = CreateLoginScreen("Player1", "password123");
        flow.FocusField(ClientLoginFlow.Field.Username);
        flow.SelectAll();
        Assert.AreEqual("Player1", flow.GetSelectedText());

        flow.CutSelection();

        Assert.AreEqual(string.Empty, flow.Username);
    }

    [Test]
    public void SelectionEditing_RemainsBlockedWhileConnecting()
    {
        var flow = CreateLoginScreen();
        flow.TrySubmit(ClientLoginFlow.Submit.SignIn);
        flow.SelectAll();
        flow.AppendText("Other");
        flow.CutSelection();

        Assert.AreEqual("Player1", flow.Username);
    }

    [Test]
    public void BackspaceRepeater_UsesInitialDelayThenFixedIntervals()
    {
        var repeater = new LoginBackspaceRepeater();

        Assert.AreEqual(1, repeater.Update(pressedThisFrame: true, isHeld: true, unscaledTime: 10f));
        Assert.AreEqual(0, repeater.Update(pressedThisFrame: false, isHeld: true,
            unscaledTime: 10f + LoginBackspaceRepeater.InitialDelaySeconds - 0.01f));
        Assert.AreEqual(1, repeater.Update(pressedThisFrame: false, isHeld: true,
            unscaledTime: 10f + LoginBackspaceRepeater.InitialDelaySeconds));
        Assert.AreEqual(2, repeater.Update(pressedThisFrame: false, isHeld: true,
            unscaledTime: 10f + LoginBackspaceRepeater.InitialDelaySeconds + LoginBackspaceRepeater.IntervalSeconds * 2.5f));
        Assert.AreEqual(0, repeater.Update(pressedThisFrame: false, isHeld: false, unscaledTime: 11f));
    }

    [Test]
    public void TrySubmit_RejectsShortUsername()
    {
        var flow = CreateLoginScreen("ab", "password123");

        Assert.IsFalse(flow.TrySubmit(ClientLoginFlow.Submit.SignIn));
        Assert.AreEqual(ClientLoginFlow.Screen.Login, flow.State);
        Assert.IsTrue(flow.StatusIsError);
        Assert.IsNotEmpty(flow.StatusMessage);
    }

    [Test]
    public void TrySubmit_RejectsUsernameWithDisallowedCharacters()
    {
        var flow = CreateLoginScreen("player!", "password123");

        Assert.IsFalse(flow.TrySubmit(ClientLoginFlow.Submit.SignIn));
        Assert.IsTrue(flow.StatusIsError);
    }

    [Test]
    public void TrySubmit_RejectsShortPassword()
    {
        var flow = CreateLoginScreen("Player1", "1234567");

        Assert.IsFalse(flow.TrySubmit(ClientLoginFlow.Submit.SignIn));
        Assert.IsTrue(flow.StatusIsError);
    }

    [Test]
    public void TrySubmit_AcceptsValidCredentialsAndBlocksInput()
    {
        var flow = CreateLoginScreen();

        Assert.IsTrue(flow.TrySubmit(ClientLoginFlow.Submit.SignIn));
        Assert.AreEqual(ClientLoginFlow.Screen.Connecting, flow.State);
        Assert.IsTrue(flow.IsBusy);
        Assert.IsFalse(flow.StatusIsError);

        // 応答待ちの間は入力も画面遷移も受け付けない。
        flow.AppendCharacter('z');
        flow.Backspace();
        flow.BackToTitle();
        Assert.AreEqual("password123", flow.Password);
        Assert.AreEqual(ClientLoginFlow.Screen.Connecting, flow.State);
        Assert.IsFalse(flow.TrySubmit(ClientLoginFlow.Submit.SignIn), "二重送信は弾く。");
    }

    [Test]
    public void ReportFailure_ReturnsToLoginWithErrorAndKeepsInput()
    {
        var flow = CreateLoginScreen();
        flow.TrySubmit(ClientLoginFlow.Submit.SignIn);

        flow.ReportFailure("Invalid username or password.");

        Assert.AreEqual(ClientLoginFlow.Screen.Login, flow.State);
        Assert.AreEqual(ClientLoginFlow.Field.Password, flow.FocusedField);
        Assert.AreEqual("Player1", flow.Username, "打ち直しを避けるためユーザー名は残す。");
        Assert.IsTrue(flow.StatusIsError);
        Assert.AreEqual("Invalid username or password.", flow.StatusMessage);
    }

    [Test]
    public void ReportFailure_ClearsThePreviousFieldSelection()
    {
        var flow = CreateLoginScreen();
        flow.FocusField(ClientLoginFlow.Field.Username);
        flow.SelectAll();
        flow.TrySubmit(ClientLoginFlow.Submit.SignIn);

        flow.ReportFailure("failed");

        Assert.IsFalse(flow.HasSelection);
        flow.AppendCharacter('x');
        Assert.AreEqual("password123x", flow.Password);
    }

    [Test]
    public void ReportSuccess_ClearsPassword()
    {
        var flow = CreateLoginScreen();
        flow.TrySubmit(ClientLoginFlow.Submit.SignIn);

        flow.ReportSuccess();

        Assert.AreEqual(ClientLoginFlow.Screen.Playing, flow.State);
        Assert.AreEqual(string.Empty, flow.Password);
        Assert.AreEqual(string.Empty, flow.StatusMessage);
    }

    [Test]
    public void BackToTitle_ClearsPasswordButKeepsUsername()
    {
        var flow = CreateLoginScreen();

        flow.BackToTitle();

        Assert.AreEqual(ClientLoginFlow.Screen.Title, flow.State);
        Assert.AreEqual("Player1", flow.Username);
        Assert.AreEqual(string.Empty, flow.Password);
    }

    [Test]
    public void FocusNextField_TogglesBetweenFields()
    {
        var flow = new ClientLoginFlow();
        flow.GoToLogin();

        Assert.AreEqual(ClientLoginFlow.Field.Username, flow.FocusedField);
        flow.FocusNextField();
        Assert.AreEqual(ClientLoginFlow.Field.Password, flow.FocusedField);
        flow.FocusNextField();
        Assert.AreEqual(ClientLoginFlow.Field.Username, flow.FocusedField);
    }

    [Test]
    public void ValidateCredentials_MatchesAuthServerRules()
    {
        Assert.IsNull(ClientLoginFlow.ValidateCredentials("a_b-1", "12345678"));
        Assert.IsNotNull(ClientLoginFlow.ValidateCredentials(null, "12345678"));
        Assert.IsNotNull(ClientLoginFlow.ValidateCredentials("Player1", null));
        Assert.IsNotNull(ClientLoginFlow.ValidateCredentials(
            new string('a', ClientLoginFlow.MaxUsernameLength + 1), "12345678"));
        Assert.IsNotNull(ClientLoginFlow.ValidateCredentials("プレイヤー", "12345678"),
            "全角のユーザー名はクライアント側で弾く（IME の状態で結果が変わらないようにするため）。");
    }

    [Test]
    public void BuildFieldDisplay_MasksPasswordAndShowsCaretOnFocusedField()
    {
        Assert.AreEqual("ユーザー名  Player1|",
            ClientLoginFlow.BuildFieldDisplay("ユーザー名", "Player1", masked: false, focused: true));
        Assert.AreEqual("パスワード  ●●●●",
            ClientLoginFlow.BuildFieldDisplay("パスワード", "abcd", masked: true, focused: false));
    }

    [Test]
    public void FrontendSceneFlow_SelectsFirstNonFrontendScene()
    {
        string gameplay = FrontendSceneFlow.SelectGameplaySceneName(new[]
        {
            FrontendSceneFlow.StartSceneName,
            FrontendSceneFlow.LoginSceneName,
            "TestScene",
            "AnotherZone",
        });

        Assert.AreEqual("TestScene", gameplay);
        Assert.AreEqual(string.Empty, FrontendSceneFlow.SelectGameplaySceneName(new List<string>
        {
            FrontendSceneFlow.StartSceneName,
            FrontendSceneFlow.LoginSceneName,
        }));
    }

    [Test]
    public void FrontendSceneFlow_AutoLoginArgumentIsCaseInsensitive()
    {
        Assert.IsTrue(FrontendSceneFlow.HasAutoLoginArgument(new[] { "game.exe", "-AUTOLOGIN" }));
        Assert.IsFalse(FrontendSceneFlow.HasAutoLoginArgument(new[] { "game.exe", "-username", "Player1" }));
    }
}
