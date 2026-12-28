using NUnit.Framework;
using UnityEngine;
using UnityEngine.UIElements;

[TestFixture]
public sealed class FrostFrontendTests
{
    private const string ValidUser = "player_1";
    private const string ValidPassword = "password123";

    [TearDown]
    public void TearDown()
    {
        HudInputGate.ResetForTests();
    }

    [Test]
    public void Prefill_SavedUsernameWinsAndFocusesPassword()
    {
        var login = new FrostLoginViewModel();

        Assert.That(login.Prefill("saved-user", "Player1"), Is.EqualTo("saved-user"));
        Assert.That(login.FocusField, Is.EqualTo(ClientLoginFlow.Field.Password));
    }

    [Test]
    public void Prefill_FallsBackToConfiguredAndEmptyFocusesUsername()
    {
        var login = new FrostLoginViewModel();

        Assert.That(login.Prefill("  ", "Player1"), Is.EqualTo("Player1"));
        Assert.That(login.Prefill(null, null), Is.Empty);
        Assert.That(login.FocusField, Is.EqualTo(ClientLoginFlow.Field.Username));
    }

    [Test]
    public void TryBeginSubmit_InvalidInputStaysEditingAndFocusesTheBadField()
    {
        var login = new FrostLoginViewModel();

        Assert.That(login.TryBeginSubmit("ab", ValidPassword, ClientLoginFlow.Submit.SignIn), Is.False);
        Assert.That(login.CurrentPhase, Is.EqualTo(FrostLoginViewModel.Phase.Editing));
        Assert.That(login.Tone, Is.EqualTo(FrostLoginViewModel.StatusTone.Error));
        Assert.That(login.StatusText, Is.EqualTo(ClientLoginFlow.ValidateCredentials("ab", ValidPassword)));
        Assert.That(login.FocusField, Is.EqualTo(ClientLoginFlow.Field.Username));

        Assert.That(login.TryBeginSubmit(ValidUser, "short", ClientLoginFlow.Submit.SignIn), Is.False);
        Assert.That(login.FocusField, Is.EqualTo(ClientLoginFlow.Field.Password));
    }

    [TestCase(ClientLoginFlow.Submit.SignIn, "認証サーバーに接続中…")]
    [TestCase(ClientLoginFlow.Submit.Register, "アカウントを作成しています…")]
    public void TryBeginSubmit_ValidInputMovesToSubmitting(ClientLoginFlow.Submit submit, string message)
    {
        var login = new FrostLoginViewModel();

        Assert.That(login.TryBeginSubmit(ValidUser, ValidPassword, submit), Is.True);
        Assert.That(login.CurrentPhase, Is.EqualTo(FrostLoginViewModel.Phase.Submitting));
        Assert.That(login.CanEdit, Is.False);
        Assert.That(login.PendingSubmit, Is.EqualTo(submit));
        Assert.That(login.Tone, Is.EqualTo(FrostLoginViewModel.StatusTone.Busy));
        Assert.That(login.StatusText, Is.EqualTo(message));
        Assert.That(login.TryBeginSubmit(ValidUser, ValidPassword, ClientLoginFlow.Submit.Register), Is.False, "応答待ち中は無視する");
        Assert.That(login.PendingSubmit, Is.EqualTo(submit));
    }

    [Test]
    public void ReportResult_SuccessAndFailure()
    {
        var login = new FrostLoginViewModel();
        login.TryBeginSubmit(ValidUser, ValidPassword, ClientLoginFlow.Submit.SignIn);
        login.ReportResult(true, null);
        Assert.That(login.CurrentPhase, Is.EqualTo(FrostLoginViewModel.Phase.Succeeded));
        Assert.That(login.Tone, Is.EqualTo(FrostLoginViewModel.StatusTone.Success));
        Assert.That(login.StatusText, Is.EqualTo(FrostText.LoginConnected));

        login = new FrostLoginViewModel();
        login.TryBeginSubmit(ValidUser, ValidPassword, ClientLoginFlow.Submit.SignIn);
        login.ReportResult(false, "パスワードが違います。");
        Assert.That(login.CurrentPhase, Is.EqualTo(FrostLoginViewModel.Phase.Editing));
        Assert.That(login.StatusText, Is.EqualTo("パスワードが違います。"));
        Assert.That(login.FocusField, Is.EqualTo(ClientLoginFlow.Field.Password));

        login.TryBeginSubmit(ValidUser, ValidPassword, ClientLoginFlow.Submit.SignIn);
        login.ReportResult(false, " ");
        Assert.That(login.StatusText, Is.EqualTo(FrostText.LoginFailureFallback));
    }

    [Test]
    public void ReportResult_IgnoredWhenNotSubmitting_AndBlockedOnlyWhileEditing()
    {
        var login = new FrostLoginViewModel();
        login.ReportResult(true, null);
        Assert.That(login.CurrentPhase, Is.EqualTo(FrostLoginViewModel.Phase.Editing));
        Assert.That(login.Tone, Is.EqualTo(FrostLoginViewModel.StatusTone.None));

        login.ReportBlocked("読み込み中");
        Assert.That(login.StatusText, Is.EqualTo("読み込み中"));
        login.TryBeginSubmit(ValidUser, ValidPassword, ClientLoginFlow.Submit.SignIn);
        login.ReportBlocked("無視される");
        Assert.That(login.StatusText, Is.EqualTo(FrostText.LoginConnecting));
    }

    [Test]
    public void Changed_IsRaisedOnEachTransition()
    {
        var login = new FrostLoginViewModel();
        int count = 0;
        login.Changed += () => count++;

        login.TryBeginSubmit(ValidUser, ValidPassword, ClientLoginFlow.Submit.SignIn);
        login.ReportResult(false, "x");

        Assert.That(count, Is.EqualTo(2));
    }

    [TestCase("https://auth.mmo.lan", "auth.mmo.lan")]
    [TestCase("http://localhost:7070", "localhost:7070")]
    [TestCase("", "既定の接続先")]
    [TestCase(null, "既定の接続先")]
    [TestCase("not a url", "not a url")]
    public void FormatServerLabel_ShowsHost(string address, string expected)
        => Assert.That(FrostLoginViewModel.FormatServerLabel(address), Is.EqualTo(expected));

    [Test]
    public void FormatBuildInfo_JoinsVersionAndServer()
        => Assert.That(FrostLoginViewModel.FormatBuildInfo("1.2", "auth.mmo.lan"), Is.EqualTo("v1.2　auth.mmo.lan"));

    [Test]
    public void FrontendLayout_HasEveryNamedElementAndFocusableControls()
    {
        var asset = Resources.Load<VisualTreeAsset>("FrostUI/Frontend/FrostFrontend");
        Assert.That(asset, Is.Not.Null);
        VisualElement tree = asset.Instantiate();
        foreach (string name in new[] { "frontend", "sky-host", "title", "subtitle", "menu", "start", "quit", "build-info", "panel", "username", "password", "status", "submit", "register", "back" })
            Assert.That(tree.Q(name), Is.Not.Null, name);

        foreach (string name in new[] { "start", "quit", "submit", "register", "back" })
            Assert.That(tree.Q<Button>(name).focusable, Is.True, name);
        Assert.That(tree.Q<TextField>("password").isPasswordField, Is.True);
    }

    [Test]
    public void FrontendBlocking_IsFalseWithoutAnyFrontend()
    {
        Assert.That(Object.FindFirstObjectByType<FrostFrontendPresenter>(), Is.Null);
        Assert.That(FrostFrontendPresenter.IsBlocking, Is.False);
        Assert.That(FrontendBlocking.IsBlocking, Is.False);
        Assert.DoesNotThrow(FrontendBlocking.DismissForOfflineDebug);
        Assert.DoesNotThrow(FrontendBlocking.DismissForAuthenticatedTradeProof);
    }
}
